"""CPU GLB contract and explicit Blender 4.5 directed-performance fixture."""

import argparse
import copy
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
RESOURCES = ROOT / "resources/model-to-performance"
SCRIPTS = RESOURCES / "blender"
sys.dont_write_bytecode = True
sys.path.insert(0, str(SCRIPTS))

from performance_glb import (CLIP, axis_quaternion, compare_keyframes, encoded_times, quaternion_product, read_glb,
                             verify, write_glb)
from rig_preparation import maximum_distance


def fixture_curves(rig):
    channels = []
    targets = (
        ("blink.left", "SmithFace", "BlinkLeft", .075, [.075, .82, .075]),
        ("blink.right", "SmithFace", "BlinkRight", 0., [0., .16, 0.]),
        ("lip.seal", "SmithFace", "LipSeal", 0., [0., .8, 0.]),
        ("jaw.open", "SmithRig", "Jaw", 0., [0., .3, 0.]),
    )
    for identifier, obj, name, neutral, values in targets:
        kind = "boneRotation" if name == "Jaw" else "shapeKeyWeight"
        target = {"object": obj, "name": name, "kind": kind}
        if kind == "boneRotation":
            target["axis"] = [.8, .6, 0]
        channels.append({"id": identifier, "target": target, "neutral": neutral,
                         "keys": [{"tick": tick, "value": value} for tick, value in
                                  zip(("0", "24000", "48000"), values)]})
    return {"schemaVersion": "bubo-performance-curves/v1", "rigFingerprint": rig,
            "clock": {"rate": 24000, "length": "48000"}, "channels": channels}


class PortableVerification(unittest.TestCase):
    def test_rig_copy_rejects_nonfinite_vertices_and_distances_after_a_finite_pair(self):
        origin = [(0, 0, 0), (0, 0, 0)]
        for invalid in ([(1, 0, 0), (float("nan"), 0, 0)], [(1, 0, 0), (float("inf"), 0, 0)]):
            with self.assertRaisesRegex(ValueError, "nonfinite coordinates"):
                maximum_distance(origin, invalid)
            with self.assertRaisesRegex(ValueError, "nonfinite coordinates"):
                maximum_distance(invalid, origin)
        with self.assertRaisesRegex(ValueError, "nonfinite distance"):
            maximum_distance([(1, 0, 0), (1e308, 0, 0)], [(0, 0, 0), (-1e308, 0, 0)])

    def setUp(self):
        self.curves = fixture_curves("0" * 64)
        self.curves["channels"] = [self.curves["channels"][0]]
        self.document = {
            "scenes": [{"name": "Scene", "nodes": [0]}],
            "nodes": [{"name": "SmithFace", "mesh": 0}],
            "meshes": [{"primitives": [{"targets": [{}]}, {"targets": [{}]}],
                        "extras": {"targetNames": ["BlinkLeft"]}}],
            "bufferViews": [{"buffer": 0, "byteOffset": 0, "byteLength": 12},
                            {"buffer": 0, "byteOffset": 12, "byteLength": 12}],
            "accessors": [{"bufferView": 0, "componentType": 5126, "count": 3, "type": "SCALAR"},
                          {"bufferView": 1, "componentType": 5126, "count": 3, "type": "SCALAR"}],
            "animations": [{"name": CLIP, "samplers": [{"input": 0, "output": 1}],
                            "channels": [{"sampler": 0, "target": {"node": 0, "path": "weights"}}]}],
        }
        self.binary = struct.pack("<6f", 0., 1., 2., .075, .82, .075)
        self.bindings = {"rigFingerprint": "0" * 64, "clip": CLIP, "clock": self.curves["clock"],
                         "scene": {"name": "Scene", "nodes": ["SmithFace"]},
                         "channels": [{"id": "blink.left", "kind": "shapeKeyWeight",
                                       "node": 0, "primitive": primitive, "targetIndex": 0,
                                       "name": "BlinkLeft", "neutral": .075, "min": 0., "max": 1.}
                                      for primitive in (0, 1)]}

    def check_clip(self):
        return verify(self.document, self.binary, self.curves, self.bindings)

    def test_split_primitive_morph_and_nonzero_neutral(self):
        result = self.check_clip()
        self.assertLess(result["maxWeightError"], 1e-6)
        self.assertEqual(result["faceChannels"], 1)

    def test_constant_output_loses_wink(self):
        self.binary = struct.pack("<6f", 0., 1., 2., .075, .075, .075)
        with self.assertRaisesRegex(ValueError, "lost or changed"):
            self.check_clip()

    def test_morph_target_reordering(self):
        self.document["meshes"][0]["extras"]["targetNames"] = ["BlinkRight"]
        with self.assertRaisesRegex(ValueError, "target ordering"):
            self.check_clip()

    def test_omitted_lip_contact_sample(self):
        self.binary = struct.pack("<6f", 0., 1.1, 2., .075, .82, .075)
        with self.assertRaisesRegex(ValueError, "lost a declared key time"):
            self.check_clip()

    def test_out_of_bounds_output(self):
        self.document["accessors"][1]["count"] = 4
        with self.assertRaisesRegex(ValueError, "outside"):
            self.check_clip()

    def test_no_unowned_channel(self):
        self.document["animations"][0]["channels"][0]["target"]["path"] = "rotation"
        with self.assertRaisesRegex(ValueError, "unowned"):
            self.check_clip()

    def test_stale_rig_identity(self):
        self.bindings["rigFingerprint"] = "1" * 64
        with self.assertRaisesRegex(ValueError, "disagree"):
            self.check_clip()

    def test_extra_scene_node_and_action_are_rejected(self):
        original = copy.deepcopy(self.document)
        self.document["scenes"].append({"name": "Unreviewed", "nodes": []})
        with self.assertRaisesRegex(ValueError, "outside the admitted actor"):
            self.check_clip()
        self.document = copy.deepcopy(original)
        self.document["nodes"].append({"name": "Unreviewed"})
        with self.assertRaisesRegex(ValueError, "node outside the admitted actor"):
            self.check_clip()
        self.document = original
        self.document["animations"].append({"name": "Unreviewed"})
        with self.assertRaisesRegex(ValueError, "clip inventory"):
            self.check_clip()

    def test_signed_quaternion_compares_the_axis_and_direction(self):
        channel = fixture_curves("0" * 64)["channels"][-1]
        self.curves["channels"] = [channel]
        axis = channel["target"]["axis"]
        rest = axis_quaternion([0, 0, 1], .4)
        self.document["nodes"] = [{"name": "Jaw", "rotation": rest}]
        self.document["bufferViews"][1]["byteLength"] = 48
        self.document["accessors"][1]["type"] = "VEC4"
        self.document["animations"][0]["channels"][0]["target"]["path"] = "rotation"
        self.bindings["scene"]["nodes"] = ["Jaw"]
        self.bindings["channels"] = [{"id": channel["id"], "kind": "boneRotation", "name": "Jaw",
                                      "node": 0, "axis": axis, "neutralQuaternion": rest}]
        def payload(peak):
            return struct.pack("<15f", 0, 1, 2, *rest, *peak, *rest)
        self.binary = payload(quaternion_product(rest, axis_quaternion(axis, .3)))
        self.check_clip()
        for wrong in (axis_quaternion(axis, -.3), axis_quaternion([0, 0, 1], .3)):
            self.binary = payload(quaternion_product(rest, wrong))
            with self.assertRaisesRegex(ValueError, "signed orientation"):
                self.check_clip()
        self.document["bufferViews"][0]["byteLength"] = 16
        self.document["bufferViews"][1].update(byteOffset=16, byteLength=64)
        self.document["accessors"][0]["count"] = self.document["accessors"][1]["count"] = 4
        midpoint = quaternion_product(rest, axis_quaternion(axis, .15))
        peak = quaternion_product(rest, axis_quaternion(axis, .3))
        self.binary = struct.pack("<20f", 0, .5, 1, 2, *rest, *midpoint, *peak, *rest)
        self.check_clip()
        off_axis = quaternion_product(rest, axis_quaternion([0, 0, 1], 2.5))
        self.binary = struct.pack("<20f", 0, .5, 1, 2, *rest, *off_axis, *peak, *rest)
        with self.assertRaisesRegex(ValueError, "signed orientation"):
            self.check_clip()

        positive = quaternion_product(rest, axis_quaternion(axis, 3))
        negative = quaternion_product(rest, axis_quaternion(axis, -3))
        channel["keys"] = [{"tick": "0", "value": 3}, {"tick": "48000", "value": -3}]
        self.document["bufferViews"][0]["byteLength"] = 8
        self.document["bufferViews"][1].update(byteOffset=8, byteLength=32)
        self.document["accessors"][0]["count"] = self.document["accessors"][1]["count"] = 2
        self.binary = struct.pack("<10f", 0, 2, *positive, *negative)
        with self.assertRaisesRegex(ValueError, "insert an intermediate key"):
            self.check_clip()

        channel["keys"].insert(1, {"tick": "24000", "value": 0})
        self.document["bufferViews"][0]["byteLength"] = 12
        self.document["bufferViews"][1].update(byteOffset=12, byteLength=48)
        self.document["accessors"][0]["count"] = self.document["accessors"][1]["count"] = 3
        self.binary = struct.pack("<15f", 0, 1, 2, *positive, *rest, *negative)
        self.assertLess(self.check_clip()["maxRotationTravelErrorDegrees"], 1e-4)

    def test_float32_key_precision_and_collapsed_events(self):
        keys = [{"tick": "0", "value": 0}, {"tick": "24580800", "value": .75},
                {"tick": "28800000", "value": 0}]
        self.assertEqual(compare_keyframes([0, 512.0999755859375, 600], [0, .75, 0], keys, 48000, .001), 0)
        self.assertEqual(compare_keyframes([0, 512.0999755859375], [0, .75], keys[:2], 48000, .001), 0)
        collapsed = [{"tick": str(tick), "value": 0} for tick in (512100000000, 512100000001)]
        with self.assertRaisesRegex(ValueError, "collapse at float32 precision"):
            encoded_times(collapsed, 1_000_000_000)
        coarse = [{"tick": str(tick), "value": peak} for tick, peak in enumerate((0, 1, 0))]
        with self.assertRaisesRegex(ValueError, "lost a declared key time"):
            compare_keyframes([0, 1.5, 2], [0, 1, 0], coarse, 1, .001)

    def test_audited_helper_cannot_be_shadowed(self):
        evidence = ROOT / ".bubo/performance-blender-evidence"
        evidence.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="audited-helper-", dir=evidence) as directory:
            sandbox = Path(directory)
            inventory = SCRIPTS / "scripts.json"
            audited_files = json.loads(inventory.read_bytes())["files"]
            for name in [inventory.relative_to(ROOT).as_posix(), *audited_files]:
                destination = sandbox / name
                destination.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(ROOT / name, destination)
            scripts = sandbox / SCRIPTS.relative_to(ROOT)
            (scripts / "morph.py").write_text('raise AssertionError("unlisted helper ran")\n', encoding="utf-8")
            child = subprocess.run([sys.executable, "-c", "import runpy, sys; runpy.run_path(sys.argv[1])",
                                    str(scripts / "performance.py")],
                                   cwd=scripts, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=20)
            self.assertEqual(child.returncode, 0, child.stderr)


def executable(explicit):
    candidate = explicit or os.environ.get("BLENDER_EXE") or shutil.which("blender")
    if not candidate:
        return None
    binary = Path(candidate).resolve()
    if not binary.is_file():
        return None
    probe = subprocess.run([str(binary), "--version"], capture_output=True, text=True, timeout=20)
    match = re.search(r"Blender (\d+)\.(\d+)", probe.stdout)
    print("Blender discovery:", binary, match.group(0) if match else "unrecognized version", flush=True)
    return binary if probe.returncode == 0 and match and match.groups() == ("4", "5") else None


def native_fixture(blender):
    evidence = ROOT / ".bubo/performance-blender-evidence"
    evidence.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="rig-", dir=evidence))
    print("Blender evidence:", work, flush=True)

    def run(script, *args, label, error=None):
        invocation = [str(blender), "--background", "--factory-startup", "--disable-autoexec",
                      "--python-exit-code", "1", "--python", str(script), "--", *map(str, args)]
        completed = subprocess.run(invocation, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        (work / (label + ".log")).write_bytes(completed.stdout)
        if completed.returncode or error:
            detail = completed.stdout.decode(errors="replace")[-8000:]
            if not error or not completed.returncode or error not in detail:
                raise AssertionError(detail)

    def write(name, value):
        path = work / name
        path.write_text(json.dumps(value, indent=2), encoding="utf-8")
        return path

    def ref(path):
        return {"path": path.relative_to(work).as_posix(), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}

    def stage(operation, input_path, attempt=None, error=None, **options):
        attempt = attempt or operation
        job = {"schemaVersion": "bubo-performance-blender-job/v1", "operation": operation, "root": str(work),
               "input": ref(input_path), "outputDir": attempt, **options}
        run(SCRIPTS / "performance.py", "--job", write(attempt + ".json", job), label=attempt, error=error)

    source = work / "smith.blend"
    run(RESOURCES / "fixtures/rigs/create_actor.py", "--output", source, "--inactive-body", label="fixture")
    source_id = ref(source)
    stage("inspect", source)
    inspection = json.loads((work / "inspect/inspection.json").read_bytes())
    authored = fixture_curves(inspection["rigFingerprint"])
    curves = write("curves.json", authored)
    stage("bake", source, curves=ref(curves), bodyClip="ForgeIdle")
    baked = work / "bake"
    assert ref(source) == source_id, "The original editable actor changed"
    assert (baked / "performance.blend").stat().st_size > 0
    stage("verify", baked / "performance.glb", curves=ref(curves), authored=ref(baked / "bindings.json"))
    report = json.loads((work / "verify/verification.json").read_bytes())
    assert report["metrics"]["bodyPreserved"] and report["freshImport"]
    assert report["curves"] == ref(curves)
    doc, _ = read_glb(baked / "performance.glb")
    names = {animation["name"] for animation in doc["animations"]}
    assert {"ForgeIdle", CLIP} == names
    assert [scene["name"] for scene in doc["scenes"]] == ["Scene"]
    assert "UnselectedSceneObject" not in {item["name"] for item in doc["nodes"]}
    assert "Eyelash" in {item["name"] for item in doc["nodes"]}
    report = json.loads((baked / "bindings.json").read_bytes())
    assert {binding["primitive"] for binding in report["channels"] if binding["id"] == "blink.left"} == {0, 1}
    reported_frame_rate = report["frameRate"]
    if isinstance(reported_frame_rate, dict):
        reported_frame_rate = reported_frame_rate["numerator"] / reported_frame_rate["denominator"]
    assert abs(reported_frame_rate - 30000 / 1001) < 1e-5

    cinematic_fixture(work, baked, source_id, run, write, ref, report)

    conflicting = copy.deepcopy(authored["channels"][-1])
    conflicting["id"] = "hand.motion"
    conflicting["target"]["name"] = "HandR"
    authored["channels"].append(conflicting)
    stage("bake", source, attempt="conflicting-bone", error="already belongs to the selected body action",
          curves=ref(write("conflict.json", authored)), bodyClip="ForgeIdle")

    linked = work / "linked.blend"
    run(RESOURCES / "fixtures/rigs/create_actor.py", "--output", linked, "--material-library", source,
        label="linked-fixture")
    stage("inspect", linked, attempt="linked-material", error="linked libraries or unpacked external dependencies")
    assert b"Read blend:" not in (work / "linked-material.log").read_bytes()
    compressed = work / "compressed.blend"
    compressed.write_bytes(gzip.compress(source.read_bytes()))
    stage("inspect", compressed, attempt="compressed-source", error="uncompressed little-endian 64-bit")
    assert b"Read blend:" not in (work / "compressed-source.log").read_bytes()
    body_morph = work / "body-morph.blend"
    run(RESOURCES / "fixtures/rigs/create_actor.py", "--output", body_morph, "--body-morph", label="body-morph-fixture")
    stage("inspect", body_morph, attempt="inspect-body-morph")
    morph_rig = json.loads((work / "inspect-body-morph/inspection.json").read_bytes())["rigFingerprint"]
    stage("bake", body_morph, attempt="conflicting-morph", error="already owns a facial morph node",
          curves=ref(write("morph-conflict.json", fixture_curves(morph_rig))), bodyClip="ForgeIdle")
    print("PASS: actual Blender 4.5 independent directed pose round trip with two face primitives and prior body clip.", flush=True)


def cinematic_fixture(work, baked, source_id, run, write, ref, bindings):
    project = work / "cinematic-source"
    project.mkdir()
    for filename in ("performance.glb", "bindings.json"):
        shutil.copyfile(baked / filename, project / filename)
    package = {key: bindings[key] for key in ("clock", "rigFingerprint", "clip", "channels")}
    package["schemaVersion"] = "hephaera-performance-package/v1"
    for key, name in [("glb", "performance.glb"), ("bindings", "bindings.json")]:
        artifact = project / name
        package[key] = {"path": name, "sha256": ref(artifact)["sha256"], "bytes": artifact.stat().st_size}
    package_ref = ref(write("cinematic-source/package.json", package))
    editable = baked / "performance.blend"
    editable_ref = ref(editable)
    marker_output = work / "body-markers.json"
    checker = ROOT / "tests/performance-cinematic-blender.py"
    run(checker, "markers", editable, project / "bindings.json", marker_output, label="cinematic-markers")

    output = work / "cinematic"
    arguments = [sys.executable, str(RESOURCES / "engines/export-native-curves.py"), "--package", str(project),
                 "--package-sha256", package_ref["sha256"], "--body-markers", str(marker_output),
                 "--body-markers-sha256", ref(marker_output)["sha256"], "--output", str(output),
                 "--cinematic-policy", "hold-shorter"]
    receipt = subprocess.run(arguments, capture_output=True, text=True, check=True, timeout=60).stdout.strip()
    subprocess.run([*arguments, "--verify-cinematic-sha256", receipt], check=True, timeout=60)
    invalid_markers = json.loads(marker_output.read_bytes())
    invalid_markers["markers"][0]["tick"] = "96097"
    invalid_path = write("body-markers-after-end.json", invalid_markers)
    absent = work / "cinematic-after-end"
    rejected = arguments.copy()
    for flag, value in {"--body-markers": str(invalid_path), "--body-markers-sha256": ref(invalid_path)["sha256"],
                        "--output": str(absent)}.items():
        rejected[rejected.index(flag) + 1] = value
    result = subprocess.run(rejected, capture_output=True, text=True, timeout=60)
    assert result.returncode != 0 and "out-of-range body marker" in result.stderr and not absent.exists(), result
    run(checker, "verify", output / "cinematic.glb", project / "bindings.json", output / "cinematic.json",
        label="cinematic-reimport")
    assert ref(work / source_id["path"]) == source_id and ref(editable) == editable_ref
    print("PASS: actual Blender 4.5 combined independent face/body trajectories and preserved the original marker.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--blender")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--require-blender", action="store_true")
    mode.add_argument("--cpu-only", action="store_true")
    options = parser.parse_args()
    if options.cpu_only and options.blender:
        parser.error("--cpu-only cannot select a Blender executable.")
    result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(PortableVerification))
    if not result.wasSuccessful():
        raise SystemExit(1)
    if options.cpu_only:
        print("NOT RUN: actual native facial round trip is outside the selected CPU fixtures.", flush=True)
        raise SystemExit(0)
    blender = executable(options.blender)
    if blender:
        native_fixture(blender)
    else:
        print("NOT RUN: actual native facial round trip needs an existing Blender 4.5 LTS executable.", flush=True)
        if options.require_blender:
            raise SystemExit(1)
