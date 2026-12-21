"""Bounded probe parser and Blender-evaluated portable contact fixtures."""

import argparse
import copy
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
RESOURCES = ROOT / "resources/model-to-performance"
BLENDER_SCRIPTS = RESOURCES / "blender"
sys.dont_write_bytecode = True
sys.path.insert(0, str(BLENDER_SCRIPTS))

from contact_qa import parse
from performance_glb import read_glb


CLOCK = {"rate": 24000, "length": "48000"}
CANDIDATE = {"path": "reference.glb", "sha256": "5" * 64}


def probe_spec(candidate, nodes):
    def mesh(name):
        return {"node": nodes[name], "name": name}

    def point(name):
        return {"mesh": mesh(name), "triangle": 0, "vertices": [0, 1, 2], "weights": [1 / 3, 1 / 3, 1 / 3]}

    upper, lower = point("UpperLip"), point("LowerLip")
    return {"schemaVersion": "bubo-performance-contact-probes/v1", "glb": candidate, "clip": "PerformanceFace",
            "clock": CLOCK, "units": "meters", "probes": [
                {"id": "seal", "kind": "lip-contact", "first": upper, "second": lower, "maximumGap": .001},
                {"id": "teeth", "kind": "tooth-clearance", "first": lower, "teeth": mesh("UpperTooth"), "minimumClearance": -.0001},
                {"id": "open-at-rest", "kind": "deformation", "first": upper, "second": lower,
                 "minimumDistance": .024, "maximumDistance": .026},
            ], "windows": [
                {"id": "rest", "startTick": "0", "endTick": "0", "stepTicks": "1", "probes": ["open-at-rest"]},
                {"id": "closure", "startTick": "23800", "endTick": "24200", "stepTicks": "150", "probes": ["seal", "teeth"]},
            ]}


class ContactPlan(unittest.TestCase):
    def setUp(self):
        self.spec = probe_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2})

    def test_samples_are_absolute_and_include_the_fractional_window_end(self):
        probes, windows = parse(self.spec, CANDIDATE, CLOCK)
        self.assertEqual(set(probes), {"seal", "teeth", "open-at-rest"})
        self.assertEqual(list(windows), [0, 23800, 23950, 24100, 24200])

    def test_stale_portable_bytes_and_noncalibrated_geometry_stop(self):
        with self.assertRaisesRegex(ValueError, "exact GLB"):
            parse(self.spec, {**CANDIDATE, "sha256": "7" * 64}, CLOCK)
        changed = copy.deepcopy(self.spec)
        changed["probes"][0]["first"]["weights"] = [1, 1, 1]
        with self.assertRaisesRegex(ValueError, "barycentric"):
            parse(changed, CANDIDATE, CLOCK)

    def test_dense_or_unbound_windows_stop_before_a_worker_runs(self):
        changed = copy.deepcopy(self.spec)
        changed["windows"][1]["stepTicks"] = "1"
        with self.assertRaisesRegex(ValueError, "ordered sample budget"):
            parse(changed, CANDIDATE, CLOCK)
        changed["windows"][1] = {**self.spec["windows"][1], "probes": ["seal", "unbound"]}
        with self.assertRaisesRegex(ValueError, "probe selection"):
            parse(changed, CANDIDATE, CLOCK)


def digest(path):
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def native(blender, evidence_parent):
    root = Path(tempfile.mkdtemp(prefix="contact-", dir=evidence_parent)).resolve()

    def run(script, label, *args, success=True):
        result = subprocess.run([str(blender), "--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                                 "--python-exit-code", "1", "--python", str(script), "--", *map(str, args)], cwd=root,
                                capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=120)
        (root / (label + ".log")).write_text(result.stdout + result.stderr, encoding="utf-8")
        assert (result.returncode == 0) is success, (label, result.stdout[-4000:], result.stderr[-4000:])

    def ref(file):
        return {"path": file.relative_to(root).as_posix(), "sha256": digest(file)}

    def new_json(name, value):
        file = root / name
        file.write_text(json.dumps(value, allow_nan=False) + "\n", encoding="utf-8")
        return file

    def job(operation, directory, source, **options):
        return new_json(directory + "-job.json", {"schemaVersion": "bubo-performance-blender-job/v1", "operation": operation,
            "root": str(root), "input": source, "outputDir": directory, **options})

    candidate = root / "actor.blend"
    run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create", "--output", candidate)
    original = ref(candidate)
    script = BLENDER_SCRIPTS / "performance.py"
    run(script, "inspect", "--job", job("inspect", "inspect", original))
    rig = json.loads((root / "inspect/inspection.json").read_bytes())["rigFingerprint"]
    results = {}

    def curves(seal, intrude, fingerprint=rig):
        channels = []
        for id_, name, peak in [("lip.seal", "Seal", seal), ("lip.intrude", "Intrude", intrude)]:
            channels.append({"id": id_, "target": {"kind": "shapeKeyWeight", "object": "LowerLip", "name": name}, "neutral": 0,
                             "keys": [{"tick": str(at), "value": value} for at, value in
                                      [(0, 0), (23700, 0), (23800, peak), (24200, peak), (24300, 0), (48000, 0)]]})
        return {"schemaVersion": "bubo-performance-curves/v1", "rigFingerprint": fingerprint, "clock": CLOCK, "channels": channels}

    for name, seal, intrude in [("closure", 1, 0), ("lost-contact", .2, 0), ("penetration", 1, 1)]:
        curve = ref(new_json(name + "-curves.json", curves(seal, intrude)))
        run(script, name + "-bake", "--job", job("bake", name + "-bake", original, curves=curve))
        portable = root / (name + "-bake") / "performance.glb"
        binding = ref(portable.with_name("bindings.json"))
        exported = ref(portable)
        gltf, _ = read_glb(portable)
        nodes = {item["name"]: index for index, item in enumerate(gltf["nodes"])}
        spec = probe_spec(exported, nodes)
        specification = ref(new_json(name + "-probes.json", spec))
        run(script, name + "-contact", "--job", job("contact-qa", name + "-contact", exported, curves=curve,
                                                   authored=binding, probes=specification))
        report_file = root / (name + "-contact") / "contact-qa.json"
        report = json.loads(report_file.read_bytes())
        assert report["glb"] == exported and report["probes"] == specification and report["clock"] == CLOCK
        assert report["freshImport"] and report["bodyLayer"] == "independent-face" and ref(candidate) == original and ref(portable) == exported
        results[name] = {"report": ref(report_file), "glb": exported, "probes": specification, "metrics": report["metrics"],
                         "blenderVersion": report["blenderVersion"]}

    success, lost, inside = (results[name]["metrics"] for name in ("closure", "lost-contact", "penetration"))
    assert success["passed"] and success["frames"] == 5 and success["failureCount"] == 0, success
    seal = next(row for row in success["observations"] if row["probe"] == "seal")
    assert abs(seal["value"]) < .0001, seal
    assert not lost["passed"] and lost["worst"]["probe"] == "seal" and lost["worst"]["value"] > .015, lost
    penetration = next(row for row in inside["observations"] if row["probe"] == "teeth" and not row["passed"])
    assert not inside["passed"] and penetration["value"] < -.005, inside
    rejected = {}
    for case, message in [("flat", "Tooth surface must enclose a nonzero volume"),
                          ("crossing", "Tooth surface contains intersecting faces"),
                          ("coplanar", "Tooth surface contains overlapping coplanar faces")]:
        blend = root / (case + "-tooth.blend")
        run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create-" + case, "--output", blend, "--tooth-case", case)
        inspect = case + "-inspect"
        run(script, inspect, "--job", job("inspect", inspect, ref(blend)))
        fingerprint = json.loads((root / inspect / "inspection.json").read_bytes())["rigFingerprint"]
        curve = ref(new_json(case + "-curves.json", curves(1, 0, fingerprint)))
        bake = case + "-bake"
        run(script, bake, "--job", job("bake", bake, ref(blend), curves=curve))
        glb = root / bake / "performance.glb"
        document, _ = read_glb(glb)
        nodes = {node["name"]: index for index, node in enumerate(document["nodes"])}
        probes = ref(new_json(case + "-probes.json", probe_spec(ref(glb), nodes)))
        label = case + "-contact"
        run(script, label, "--job", job("contact-qa", label, ref(glb), curves=curve,
                                       authored=ref(glb.with_name("bindings.json")), probes=probes), success=False)
        log = root / (label + ".log")
        assert message in log.read_text(encoding="utf-8"), log.read_text(encoding="utf-8")
        assert not (root / label / "contact-qa.json").exists()
        rejected[case] = {"reason": message, "log": ref(log)}
    new_json("summary.json", {"fixture": "original synthetic contact actor", "blenderSha256": digest(blender),
                              "source": original, "cases": results, "rejectedSurfaces": rejected})
    print(f"PASS: Blender contact, lost closure and tooth penetration, plus flat, crossing and coplanar surface rejection. Evidence {root / 'summary.json'}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--blender", type=Path)
    parser.add_argument("--require-blender", action="store_true")
    args = parser.parse_args()
    tests = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(ContactPlan))
    if not tests.wasSuccessful():
        raise SystemExit(1)
    if args.blender is None:
        if args.require_blender:
            parser.error("An exact --blender path is required for native contact evidence.")
        print("NOT RUN: native contact geometry needs Blender 4.5 LTS.")
    else:
        blender = args.blender.resolve(strict=True)
        evidence = ROOT / ".bubo/performance-contact-qa"
        evidence.mkdir(parents=True, exist_ok=True)
        native(blender, evidence)
