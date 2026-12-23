"""Bounded probe parser and Blender-evaluated portable contact fixtures."""

import argparse
import copy
import hashlib
import json
import math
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


def lip_tooth_spec(candidate, nodes, *, search=False, compare_seal=False):
    specification = probe_spec(candidate, nodes)
    seal, clearance, _ = specification["probes"]
    touch = dict(clearance, id="labiodental", kind="lip-tooth-contact", maximumGap=.001)
    selected = ["labiodental", "seal"] if compare_seal else ["labiodental"]
    specification["probes"] = [touch, seal] if compare_seal else [touch]
    if search:
        specification["windows"] = [
            {"id": "approach", "startTick": "23700", "endTick": "23800", "stepTicks": "40", "probes": selected},
            {"id": "release", "startTick": "24200", "endTick": "24300", "stepTicks": "30", "probes": selected},
        ]
    else:
        specification["windows"] = [
            {"id": "contact", "startTick": "23800", "endTick": "24200", "stepTicks": "150", "probes": selected},
        ]
    return specification


class ContactPlan(unittest.TestCase):
    def setUp(self):
        self.spec = probe_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2})

    def test_samples_are_absolute_and_include_the_fractional_window_end(self):
        probes, windows = parse(self.spec, CANDIDATE, CLOCK)
        self.assertEqual(set(probes), {"seal", "teeth", "open-at-rest"})
        self.assertEqual(list(windows), [0, 23800, 23950, 24100, 24200])

    def test_lip_tooth_band_admits_both_edges_and_exact_approach_and_release_samples(self):
        specification = lip_tooth_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2}, search=True)
        probe = specification["probes"][0]
        for low, high in [(-.01, 10), (0, 0)]:
            with self.subTest(low=low, high=high):
                probe.update(minimumClearance=low, maximumGap=high)
                probes, windows = parse(specification, CANDIDATE, CLOCK)
                self.assertEqual(probes, {"labiodental": probe})
                self.assertEqual(list(windows), [23700, 23740, 23780, 23800, 24200, 24230, 24260, 24290, 24300])
                self.assertEqual(windows[23800], [("approach", "labiodental")])
                self.assertEqual(windows[24200], [("release", "labiodental")])

    def test_lip_tooth_band_rejects_wrong_field_types_ranges_and_tooth_node(self):
        specification = lip_tooth_spec(CANDIDATE, {"UpperLip": 0, "LowerLip": 1, "UpperTooth": 2})
        for key, value, reason in [
            ("minimumClearance", .0001, "minimum"), ("minimumClearance", -.01001, "minimum"),
            ("minimumClearance", True, "minimum"), ("minimumClearance", float("nan"), "minimum"),
            ("maximumGap", -.0001, "maximum"), ("maximumGap", 10.001, "maximum"),
            ("maximumGap", False, "maximum"), ("maximumGap", float("inf"), "maximum"),
            ("teeth", {"node": 1, "name": "another-name"}, "separate"),
            ("second", specification["probes"][0]["first"], "fields"),
        ]:
            with self.subTest(field=key, value=value):
                changed = copy.deepcopy(specification)
                changed["probes"][0][key] = value
                with self.assertRaisesRegex(ValueError, reason):
                    parse(changed, CANDIDATE, CLOCK)
        del specification["probes"][0]["maximumGap"]
        with self.assertRaisesRegex(ValueError, "fields"):
            parse(specification, CANDIDATE, CLOCK)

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

    def curves(seal, intrude, fingerprint=rig, *, labiodental=None):
        channels = []
        selected = [("lip.seal", "Seal", seal), ("lip.intrude", "Intrude", intrude)]
        if labiodental is not None:
            selected.append(("lip.labiodental", "Labiodental", labiodental))
        for id_, name, peak in selected:
            channels.append({"id": id_, "target": {"kind": "shapeKeyWeight", "object": "LowerLip", "name": name}, "neutral": 0,
                             "keys": [{"tick": str(at), "value": value} for at, value in
                                      [(0, 0), (23700, 0), (23800, peak), (24200, peak), (24300, 0), (48000, 0)]]})
        return {"schemaVersion": "bubo-performance-curves/v1", "rigFingerprint": fingerprint, "clock": CLOCK, "channels": channels}

    def inspect_contact(name, portable, author, curve, specification_factory):
        binding = ref(portable.with_name("bindings.json"))
        exported = ref(portable)
        gltf, _ = read_glb(portable)
        nodes = {item["name"]: index for index, item in enumerate(gltf["nodes"])}
        spec = specification_factory(exported, nodes)
        specification = ref(new_json(name + "-probes.json", spec))
        run(script, name + "-contact", "--job", job("contact-qa", name + "-contact", exported, curves=curve,
                                                   authored=binding, probes=specification))
        report_file = root / (name + "-contact") / "contact-qa.json"
        report = json.loads(report_file.read_bytes())
        assert report["glb"] == exported and report["probes"] == specification and report["clock"] == CLOCK
        assert report["freshImport"] and report["bodyLayer"] == "independent-face"
        assert ref(root / author["path"]) == author and ref(portable) == exported
        results[name] = {"report": ref(report_file), "glb": exported, "probes": specification, "metrics": report["metrics"],
                         "blenderVersion": report["blenderVersion"]}

    for name, seal, intrude in [("closure", 1, 0), ("lost-contact", .2, 0), ("penetration", 1, 1)]:
        curve = ref(new_json(name + "-curves.json", curves(seal, intrude)))
        run(script, name + "-bake", "--job", job("bake", name + "-bake", original, curves=curve))
        portable = root / (name + "-bake") / "performance.glb"
        inspect_contact(name, portable, original, curve, probe_spec)

    success, lost, inside = (results[name]["metrics"] for name in ("closure", "lost-contact", "penetration"))
    assert success["passed"] and success["frames"] == 5 and success["failureCount"] == 0, success
    seal = next(row for row in success["observations"] if row["probe"] == "seal")
    assert abs(seal["value"]) < .0001, seal
    assert not lost["passed"] and lost["worst"]["probe"] == "seal" and lost["worst"]["value"] > .015, lost
    penetration = next(row for row in inside["observations"] if row["probe"] == "teeth" and not row["passed"])
    assert not inside["passed"] and penetration["value"] < -.005, inside
    lip_tooth_candidate = root / "labiodental.blend"
    run(RESOURCES / "fixtures/rigs/create_contact_actor.py", "create-labiodental", "--output", lip_tooth_candidate,
        "--labiodental")
    lip_tooth_original = ref(lip_tooth_candidate)
    run(script, "labiodental-inspect", "--job", job("inspect", "labiodental-inspect", lip_tooth_original))
    lip_tooth_rig = json.loads((root / "labiodental-inspect" / "inspection.json").read_bytes())["rigFingerprint"]
    assert lip_tooth_rig != rig
    lip_tooth_curve = ref(new_json("labiodental-curves.json", curves(0, 0, lip_tooth_rig, labiodental=1)))
    run(script, "labiodental-bake", "--job", job("bake", "labiodental-bake", lip_tooth_original, curves=lip_tooth_curve))
    lip_tooth_portable = root / "labiodental-bake" / "performance.glb"
    inspect_contact("labiodental-contact", lip_tooth_portable, lip_tooth_original, lip_tooth_curve, lip_tooth_spec)
    inspect_contact("labiodental-timing", lip_tooth_portable, lip_tooth_original, lip_tooth_curve,
                    lambda candidate, nodes: lip_tooth_spec(candidate, nodes, search=True, compare_seal=True))
    inspect_contact("labiodental-air-gap", root / "closure-bake" / "performance.glb", original,
                    ref(root / "closure-curves.json"),
                    lambda candidate, nodes: lip_tooth_spec(candidate, nodes, compare_seal=True))
    inspect_contact("labiodental-penetration", root / "penetration-bake" / "performance.glb", original,
                    ref(root / "penetration-curves.json"), lip_tooth_spec)

    def band_measurements(name):
        rows = [row for row in results[name]["metrics"]["observations"] if row["probe"] == "labiodental"]
        assert rows and all(row["kind"] == "lip-tooth-contact" and row["minimum"] == -.0001 and row["maximum"] == .001
                            for row in rows), rows
        return rows

    target = results["labiodental-contact"]["metrics"]
    assert target["passed"] and all(row["passed"] and row["error"] == 0 and abs(row["value"]) < .00001
                                    for row in band_measurements("labiodental-contact")), target
    air = results["labiodental-air-gap"]["metrics"]
    assert not air["passed"] and all(row["passed"] for row in air["observations"] if row["probe"] == "seal"), air
    for row in band_measurements("labiodental-air-gap"):
        assert not row["passed"] and .0049 < row["value"] < .0051 and math.isclose(row["error"], row["value"] - .001), row
    for row in band_measurements("labiodental-penetration"):
        assert not row["passed"] and row["value"] < -.005 and math.isclose(row["error"], -.0001 - row["value"]), row

    timed = band_measurements("labiodental-timing")
    assert [(row["window"], row["tick"], row["passed"]) for row in timed] == [
        ("approach", "23700", False), ("approach", "23740", False), ("approach", "23780", False),
        ("approach", "23800", True), ("release", "24200", True), ("release", "24230", False),
        ("release", "24260", False), ("release", "24290", False), ("release", "24300", False),
    ], timed
    assert math.isclose(timed[1]["value"], .018, abs_tol=.0001), timed[1]
    assert math.isclose(timed[5]["value"], .009, abs_tol=.0001), timed[5]
    timed_seal = [row for row in results["labiodental-timing"]["metrics"]["observations"]
                  if row["probe"] == "seal" and row["tick"] in ("23800", "24200")]
    assert len(timed_seal) == 2 and all(not row["passed"] and .0049 < row["value"] < .0051
                                       for row in timed_seal), timed_seal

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
        probes = ref(new_json(case + "-probes.json", lip_tooth_spec(ref(glb), nodes)))
        label = case + "-contact"
        run(script, label, "--job", job("contact-qa", label, ref(glb), curves=curve,
                                       authored=ref(glb.with_name("bindings.json")), probes=probes), success=False)
        log = root / (label + ".log")
        assert message in log.read_text(encoding="utf-8"), log.read_text(encoding="utf-8")
        assert not (root / label / "contact-qa.json").exists()
        rejected[case] = {"reason": message, "log": ref(log)}
    new_json("summary.json", {"fixture": "original synthetic contact actor", "blenderSha256": digest(blender),
                              "source": original, "labiodentalSource": lip_tooth_original,
                              "cases": results, "rejectedSurfaces": rejected})
    print(f"PASS: Blender lip seal, signed lip-to-tooth contact, air gap, penetration and search timing."
          f" Flat, crossing and coplanar surfaces rejected. Evidence {root / 'summary.json'}")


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
