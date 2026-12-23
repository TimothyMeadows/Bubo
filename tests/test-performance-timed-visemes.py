"""Exercise the standalone timed-viseme authoring tool without native models."""

import json
from pathlib import Path
import runpy
import subprocess
import sys
import unittest
from unittest.mock import patch


TOOL = Path(__file__).resolve().parents[1] / "resources/model-to-performance/authoring/timed_visemes.py"
COMPILER = runpy.run_path(str(TOOL))
compile_track = COMPILER["compile_track"]


def cue_sheet():
    return {
        "schemaVersion": "bubo-performance-timed-visemes/v1",
        "clock": {"rate": 24000, "length": "96000"},
        "neutral": {"lip-seal": 0.1, "jaw.open": -0.2},
        "visemes": {"closed": {"lip-seal": 0.92, "jaw.open": 0}, "rest": {}},
        "cues": [{"sample": "8000", "viseme": "closed"}, {"sample": "8050", "viseme": "closed"},
                 {"sample": "8350", "viseme": "rest"}],
    }


def run(data):
    return subprocess.run([sys.executable, "-I", "-B", str(TOOL)], input=data, capture_output=True, timeout=10)


class TimedVisemes(unittest.TestCase):
    def test_exact_holds_neutral_and_measured_zero(self):
        result = compile_track(cue_sheet())
        self.assertEqual(result["schemaVersion"], "bubo-face-track/v1")
        self.assertEqual(result["kind"], "speech")
        self.assertEqual(result["clock"], cue_sheet()["clock"])
        self.assertEqual(result["channels"], [
            {"id": "jaw.open", "neutral": -0.2, "keys": [
                {"tick": "0", "value": -0.2}, {"tick": "8000", "value": 0}, {"tick": "8050", "value": 0},
                {"tick": "8350", "value": -0.2}, {"tick": "96000", "value": -0.2},
            ]},
            {"id": "lip-seal", "neutral": 0.1, "keys": [
                {"tick": "0", "value": 0.1}, {"tick": "8000", "value": 0.92}, {"tick": "8050", "value": 0.92},
                {"tick": "8350", "value": 0.1}, {"tick": "96000", "value": 0.1},
            ]},
        ])

    def test_explicit_first_and_last_keys(self):
        document = cue_sheet()
        document["clock"] = {"rate": 1_000_000_000, "length": "3600000000000"}
        document["cues"] = [{"sample": sample, "viseme": "closed"} for sample in ["0", "3600000000000"]]
        self.assertEqual(compile_track(document)["channels"][1]["keys"], [
            {"tick": "0", "value": 0.92}, {"tick": "3600000000000", "value": 0.92},
        ])

    def test_semantic_errors(self):
        cases = [
            ("schemaVersion", "v2", "schema"),
            ("clock", {"rate": True, "length": "1"}, "Clock rate"),
            ("clock", {"rate": 1, "length": "3601"}, "Clock length"),
            ("clock", {"rate": 24000, "length": "0"}, "positive"),
            ("neutral", {"invalid\n": 0}, "semantic channel"),
            ("neutral", {"jaw.open": True}, "finite control"),
            ("visemes", {"long": {"eye": 0}}, "without a declared neutral"),
            ("visemes", {"bad": {"jaw.open": 1.01}}, "finite control"),
            ("cues", [{"sample": "0", "viseme": "missing"}], "unknown viseme"),
            ("cues", [{"sample": "-1", "viseme": "closed"}], "decimal sample"),
            ("cues", [{"sample": "00", "viseme": "closed"}], "decimal sample"),
            ("cues", [{"sample": "96001", "viseme": "closed"}], "within the clock"),
            ("cues", [{"sample": "4", "viseme": "closed"}] * 2, "strictly increasing"),
            ("cues", [{"sample": "2", "viseme": "closed"}, {"sample": "1", "viseme": "rest"}], "strictly increasing"),
        ]
        for field, value, message in cases:
            with self.subTest(field=field, value=value), self.assertRaisesRegex(ValueError, message):
                compile_track({**cue_sheet(), field: value})

    def test_expanded_key_budget_includes_implicit_endpoints(self):
        document = cue_sheet()
        with patch.dict(compile_track.__globals__, MAX_KEYS=8):
            with self.assertRaisesRegex(ValueError, "including neutral endpoints"):
                compile_track(document)

    def test_output_determinism_and_strict_input(self):
        document = cue_sheet()
        first = run(json.dumps(document).encode())
        second = run(json.dumps(document, sort_keys=True).encode())
        self.assertEqual((first.returncode, first.stderr), (0, b""))
        self.assertEqual(first.stdout, second.stdout)
        self.assertEqual(json.loads(first.stdout), compile_track(document))
        for raw, message in [
            (b'{"cues":[],"cues":[]}', b"duplicate JSON property"),
            (b"NaN", b"non-finite"),
            (b"9" * 500, b"out-of-range JSON integer"),
            (json.dumps(document).replace("0.1", "1e9999", 1).encode(), b"finite control"),
            (b" " * (4 * 1024 * 1024 + 1), b"4 MiB"),
        ]:
            with self.subTest(message=message):
                process = run(raw)
                self.assertEqual((process.returncode, process.stdout), (2, b""))
                self.assertIn(message, process.stderr)

    def test_exact_decimal_and_exponent_clock_spellings(self):
        raw = json.dumps(cue_sheet()).encode()
        baseline = run(raw)
        original = b'"rate": 24000'
        self.assertEqual(baseline.returncode, 0)
        for spelling in (b"24000.0", b"2.4e4", b"240000e-1"):
            with self.subTest(spelling=spelling):
                result = run(raw.replace(original, b'"rate": ' + spelling))
                self.assertEqual((result.returncode, result.stdout), (0, baseline.stdout))
        fractional = run(raw.replace(original, b'"rate": 24000.000000000000000000000000000001'))
        self.assertEqual((fractional.returncode, fractional.stdout), (2, b""))
        self.assertIn(b"Clock rate", fractional.stderr)

    def test_control_weights_keep_previous_float_conversion(self):
        raw = json.dumps(cue_sheet()).encode()
        original = b'"lip-seal": 0.1'
        expected = run(raw.replace(original, b'"lip-seal": 0.0'))
        tiny = run(raw.replace(original, b'"lip-seal": 1e-9999999999999999999'))
        self.assertEqual(expected.returncode, 0)
        self.assertEqual((tiny.returncode, tiny.stdout), (0, expected.stdout))


if __name__ == "__main__":
    unittest.main()
