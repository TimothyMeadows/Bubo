"""Validate versioned motion shapes, with an explicit optional Blender 4.5 run."""

import argparse
import copy
from hashlib import sha256
import importlib.util
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "resources/model-to-animation/blender"
sys.dont_write_bytecode = True
sys.path.insert(0, str(SCRIPTS))
from core import validate_recipe
import host_fixture


def fixture():
    morph = {"target": {"node": "Face", "key": "FaceKeys", "shapeKey": "WinkLeft"},
             "property": "shapeKeyWeight", "neutral": .125, "minimum": 0, "maximum": 1,
             "interpolation": "LINEAR", "keyframes": [[0, .125], [6, .8], [12, .125]]}
    transform = {"target": {"node": "Prop"}, "property": "location",
                 "keyframes": [[0, [1.5, 0, .4]], [6, [1.5, 0, .6]], [12, [1.5, 0, .4]]]}
    rotation = {"target": {"node": "Prop"}, "property": "rotation_quaternion",
                "keyframes": [[0, [0, 0, 0, 1]], [5, [0, 0, 0, 1]], [6, [0, .2588190451, 0, .9659258263]],
                              [7, [0, .5, 0, .8660254038]], [12, [0, 0, 0, 1]]]}
    scale = {"target": {"node": "Prop"}, "property": "scale",
             "keyframes": [[0, [1, 1, 1]], [6, [1.1, .9, 1.2]], [12, [1, 1, 1]]]}
    talk = {"id": "talk", "role": "speech", "loop": False, "rootMotion": "in-place",
            "startFrame": 0, "endFrame": 12, "channels": [morph, transform, rotation, scale], "markers": []}
    reaction = {**copy.deepcopy(talk), "id": "reaction", "role": "reaction", "startFrame": 13, "endFrame": 25}
    reaction["channels"] = [reaction["channels"][0]]
    reaction["channels"][0]["keyframes"] = [[13, .125], [19, .45], [25, .125]]
    return {"schemaVersion": 2, "profile": "rigid", "fps": 24, "requiredClips": ["talk", "reaction"],
            "rig": {"mode": "preserve", "rootNode": "MotionRoot"}, "parts": [], "anchors": [],
            "clips": [talk, reaction], "states": [{"id": clip["id"], "clip": clip["id"]} for clip in (talk, reaction)],
            "transitions": [{"from": "talk", "to": "reaction", "trigger": "next", "duration": .1}],
            "parameters": [], "effects": [], "budgets": {"maxTriangles": 1000, "maxBones": 0, "maxInfluences": 0,
            "maxMaterials": 10, "maxTextureBytes": 1000000, "maxRuntimeBytes": 1000000, "maxClips": 5,
            "maxClipSeconds": 10, "maxSamples": 100, "maxPreviewFrames": 24, "maxAttempts": 10,
            "timeoutSeconds": 30, "maxLogBytes": 1000000}, "review": {"renderer": "BLENDER_WORKBENCH",
            "fps": 2, "resolution": [64, 64], "cameras": ["front"]}}


class MotionMorphContract(unittest.TestCase):
    def test_v2_named_scalar_channel(self):
        self.assertEqual(validate_recipe(fixture(), "rigid")["schemaVersion"], 2)

    def test_v1_refuses_morphs_but_preserves_the_transform_recipe(self):
        recipe = fixture()
        recipe["schemaVersion"] = 1
        with self.assertRaisesRegex(ValueError, "Only version 2"):
            validate_recipe(recipe, "rigid")
        recipe["clips"] = recipe["clips"][:1]
        recipe["requiredClips"] = ["talk"]
        recipe["states"].pop()
        recipe["transitions"].clear()
        recipe["clips"][0]["channels"].pop(0)
        before = copy.deepcopy(recipe)
        validate_recipe(recipe, "rigid")
        self.assertEqual(recipe, before)

    def test_mixed_rejects_a_subframe_transform_displacement(self):
        recipe = fixture()
        recipe["clips"][0]["channels"][1]["keyframes"].insert(2, [6.5, [1.5, 0, 1.2]])
        with self.assertRaisesRegex(ValueError, "integer frames"):
            validate_recipe(recipe, "rigid")

    def test_rejects_missing_key_owner_basis_and_vector_weight(self):
        for replace in (lambda channel: channel["target"].pop("key"),
                        lambda channel: channel["target"].update(shapeKey="Basis"),
                        lambda channel: channel["keyframes"][1].__setitem__(1, [0, 1, 0])):
            recipe = fixture()
            replace(recipe["clips"][0]["channels"][0])
            with self.assertRaises(ValueError):
                validate_recipe(recipe, "rigid")


def native(blender, cli=None):
    if not blender.is_file():
        raise AssertionError("Select an existing Blender 4.5 executable")
    output = ROOT / ".bubo/motion-morph"
    output.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="m-", dir=output))
    prefix = ".art-staging/model-to-animation/fixture/v2/attempts/"
    bundle = work / "verified-scripts"
    bundle.mkdir()
    inventory = (SCRIPTS / "scripts.json").read_bytes()
    shared = ROOT / "resources/model-to-performance/blender/performance_glb.py"
    for name, digest in json.loads(inventory)["files"].items():
        data = (shared if name == shared.name else SCRIPTS / name).read_bytes()
        assert sha256(data).hexdigest() == digest
        (bundle / name).write_bytes(data)
    staged_inventory = bundle / "scripts.json"
    staged_inventory.write_bytes(inventory)

    def execute(script, arguments, name, error=None):
        command = [str(blender), "--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                   "--python-exit-code", "1", "--python", str(script), "--", *map(str, arguments)]
        run = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        (work / f"{name}.log").write_bytes(run.stdout)
        output = run.stdout.decode(errors="replace")
        if (error is None and run.returncode) or (error is not None and (not run.returncode or error not in output)):
            raise AssertionError(output[-8000:])

    def stage(operation, source, recipe, suffix="", error=None, **options):
        name = operation + suffix
        job = {"schemaVersion": 1, "root": str(work), "operation": operation, "input": source,
               "outputDir": prefix + name, "result": prefix + name + "/result.json", "asset": "fixture",
               "version": "v2", "profile": recipe["profile"], "recipe": recipe, **options}
        path = work / f"{name}.json"
        path.write_text(json.dumps(job), encoding="utf-8")
        execute(bundle / "motion.py", ["--job", path, "--scripts-sha256", sha256(inventory).hexdigest()], name, error=error)
        return json.loads((work / job["result"]).read_bytes()) if error is None else None

    initial = prefix + "initial/source.blend"
    source = work / initial
    source.parent.mkdir(parents=True)
    print("Native motion evidence:", work, flush=True)
    execute(ROOT / "tests/fixtures/model-animation/create_morph_asset.py", [source], "create")
    recipe = fixture()
    prepared = stage("prepare", initial, recipe)["artifacts"]["blend"]
    rigged = stage("rig", prepared, recipe)["artifacts"]["blend"]
    authored = stage("author", rigged, recipe)
    revised = copy.deepcopy(recipe)
    revised["clips"][1]["channels"][0]["keyframes"][1][1] = .7
    revision = stage("author", authored["artifacts"]["blend"], revised, "-revision", revisionClip="reaction")
    assert authored["clips"][0]["motionSha256"] == revision["clips"][0]["motionSha256"]
    assert authored["clips"][1]["motionSha256"] != revision["clips"][1]["motionSha256"]
    baked = stage("bake", revision["artifacts"]["blend"], revised)
    exported = stage("export", baked["artifacts"]["blend"], revised)
    rapid = copy.deepcopy(revised)
    rapid["clips"][0]["channels"][2]["keyframes"][2][1] = [0, math.sin(math.radians(60)), 0, .5]
    rapid_author = stage("author", rigged, rapid, "-rapid")
    rapid_bake = stage("bake", rapid_author["artifacts"]["blend"], rapid, "-rapid")
    stage("export", rapid_bake["artifacts"]["blend"], rapid, "-rapid",
          error="Export changed the sampled declared transform: Prop.rotation_quaternion")
    packet = json.loads((work / exported["artifacts"]["package"]).read_bytes())
    assert packet["schemaVersion"] == "hephaera-motion-package/v2"
    for clip in packet["clips"]:
        assert {binding["primitive"] for binding in clip["morphBindings"]} == {0, 1}
    qa = stage("review", exported["artifacts"]["glb"], revised)
    report = json.loads((work / qa["artifacts"]["reviewReport"]).read_bytes())
    assert report["independentReimport"]["morphBindings"]["talk"] == packet["clips"][0]["morphBindings"]
    assert report["independentReimport"]["verifiedTransformChannels"] == {"talk": 3, "reaction": 0}
    skinned = copy.deepcopy(revised)
    skinned["profile"] = "skinned"
    skinned["rig"]["rootBone"] = "Base"
    skinned["budgets"].update(maxBones=2, maxInfluences=1)
    for channel in skinned["clips"][0]["channels"][1:]:
        channel["target"] = {"bone": "Jaw"}
        if channel["property"] == "location":
            channel["keyframes"] = [[0, [0, 0, 0]], [6, [.01, .02, .015]], [12, [0, 0, 0]]]
    skin_source = prefix + "initial-skin/source.blend"
    (work / skin_source).parent.mkdir()
    execute(ROOT / "tests/fixtures/model-animation/create_morph_asset.py", [work / skin_source, "--skinned"], "create-skin")
    skin = skin_source
    for operation in ("prepare", "rig", "author", "bake", "export", "review"):
        result = stage(operation, skin, skinned, "-skin")
        if operation != "review":
            skin = result["artifacts"]["glb" if operation == "export" else "blend"]
    skin_qa = json.loads((work / result["artifacts"]["reviewReport"]).read_bytes())
    assert skin_qa["independentReimport"]["verifiedTransformChannels"] == {"talk": 3, "reaction": 0}
    reader_spec = importlib.util.spec_from_file_location("motion_test_glb", shared)
    reader = importlib.util.module_from_spec(reader_spec)
    reader_spec.loader.exec_module(reader)
    document, binary = reader.read_glb(work / exported["artifacts"]["glb"])
    animation = reader.animation(document, "talk")
    prop = next(index for index, node in enumerate(document["nodes"]) if node["name"] == "Prop")
    rotation = next(channel for channel in animation["channels"] if channel["target"] == {"node": prop, "path": "rotation"})
    rotation_times, rotation_values, _ = reader.track(document, binary, animation, rotation)
    fast_keys = [rotation_values[next(index for index, time in enumerate(rotation_times) if abs(time - frame / revised["fps"]) < 1e-6)]
                 for frame in (5, 6)]
    assert abs(math.degrees(reader.quaternion_angle(*fast_keys)) - 30) < .001
    rotation_output = document["accessors"][animation["samplers"][rotation["sampler"]]["output"]]
    rotation_view = document["bufferViews"][rotation_output["bufferView"]]
    offset = rotation_view.get("byteOffset", 0) + rotation_output.get("byteOffset", 0)
    wide_encoded = bytearray(binary)
    key_index = next(index for index, time in enumerate(rotation_times) if abs(time - 6 / revised["fps"]) < 1e-6)
    axis = fast_keys[1][:3]
    extent = math.hypot(*axis)
    extended = [component * math.sin(math.radians(60)) / extent for component in axis] + [.5]
    struct.pack_into("<4f", wide_encoded, offset + key_index * rotation_view.get("byteStride", 16), *extended)
    wide_rotation = "rapid-rotation-key.glb"
    reader.write_glb(work / wide_rotation, document, wide_encoded)
    stage("review", wide_rotation, revised, "-rapid-rotation-key",
          error="Fresh import changed the sampled declared transform: Prop.rotation_quaternion")
    scaled_key = bytearray(binary)
    quaternion = struct.unpack_from("<4f", scaled_key, offset)
    struct.pack_into("<4f", scaled_key, offset, *(component * .98 for component in quaternion))
    invalid_rotation = "invalid-rotation-key.glb"
    reader.write_glb(work / invalid_rotation, document, scaled_key)
    stage("review", invalid_rotation, revised, "-invalid-rotation-key", error="Exported transform quaternion key must be normalized")
    removed = next(channel for channel in animation["channels"] if channel["target"] == {"node": prop, "path": "translation"})
    animation["channels"].remove(removed)
    assert any(channel["target"]["path"] == "weights" for channel in animation["channels"])
    dropped = "lost-prop-location.glb"
    reader.write_glb(work / dropped, document, binary)
    stage("review", dropped, revised, "-missing-transform", error="Export lost the exact declared transform track: Prop.location")
    staged_inventory.unlink()
    try:
        stage("review", exported["artifacts"]["glb"], revised, "-missing-inventory",
              error="requires the staged audited GLB reader and script inventory")
    finally:
        staged_inventory.write_bytes(inventory)
    staged_reader = bundle / shared.name
    staged_reader.write_bytes(staged_reader.read_bytes() + b"\nraise RuntimeError('untrusted reader executed')\n")
    stage("review", exported["artifacts"]["glb"], revised, "-changed-reader", error="Shared audited GLB reader changed")
    changed_inventory = json.loads(inventory)
    changed_inventory["files"][shared.name] = sha256(staged_reader.read_bytes()).hexdigest()
    staged_inventory.write_text(json.dumps(changed_inventory), encoding="utf-8")
    stage("review", exported["artifacts"]["glb"], revised, "-changed-inventory",
          error="Staged motion script inventory differs from the protected digest")
    legacy = work / "legacy-action-guard.py"
    legacy.write_text("from pathlib import Path\nimport sys\n"
                      "scripts, glb = sys.argv[sys.argv.index('--')+1:]\n"
                      "sys.path.insert(0, scripts)\nfrom core import load_scene\n"
                      "load_scene(Path(glb), 24)\n", encoding="utf-8")
    execute(legacy, [ROOT / "resources/model-to-action/blender", work / exported["artifacts"]["glb"]],
            "legacy-action-rejection", error="Animated shape keys require an explicitly implemented action authoring path")
    print("PASS: Blender 4.5 mixed and face-only motion authoring, revision, bake, GLB and fresh import.")
    if cli:
        protected_cli(work / "cli", blender, cli, execute)


def protected_cli(project, blender, cli, execute):
    project.mkdir()
    host_fixture.initialize(project)
    execute(ROOT / "tests/fixtures/model-animation/create_morph_asset.py",
            [project / "source.blend", project / "source.glb"], "protected-source")
    recipe = fixture()
    for clip in recipe["clips"]:
        clip["channels"][0]["target"]["key"] = "FaceSurface"

    def write(name, value):
        path = project / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(value), encoding="utf-8")
        return name

    manifest = ".hephaera/.cache/tasks/fixture/model-to-animation/mixed/v2/manifest.json"

    def command(operation, *options, expected=True):
        args = ["dotnet", str(cli), operation, "--root", str(project), "--baseline-root", str(ROOT)]
        if operation != "init":
            args += ["--manifest", manifest]
        with patch.dict("os.environ", {"BLENDER_EXE": str(blender)}):
            args, is_bubo = host_fixture.prepare([*args, *options], project, "model-to-animation")
        run = subprocess.run(args, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120)
        (project / ("trace-" + operation + ".log")).write_bytes(run.stdout + b"\n" + run.stderr)
        if is_bubo:
            host_fixture.unwrap(run)
        if (run.returncode == 0) != expected:
            raise AssertionError((run.stdout + run.stderr).decode(errors="replace")[-7000:])
        return run.stdout

    rights = write("rights.json", {"authorized": True, "provider": "owned", "license": "Original controlled fixture"})
    command("init", "--task", "fixture", "--asset", "mixed", "--version", "v2", "--actor", "fixture-builder",
            "--model", "source.glb", "--rights", rights, "--recipe", write("recipe.json", recipe), "--blender", str(blender))
    for step in ("inspect", "prepare", "rig"):
        command(step)
    status = json.loads(command("status"))
    receipt = write(".hephaera/.cache/tasks/fixture/reviews/rig.json", {"kind": "rig", "reviewer": "synthetic-fixture",
                    "decision": "approved", "reason": "Synthetic controlled fixture assertion", "human": True,
                    "fingerprint": status["approvalFingerprints"]["rig"]})
    command("record", "--kind", "rig", "--reviewer", "synthetic-fixture", "--evidence", receipt)
    for step in ("author", "bake", "export", "review", "validate"):
        command(step)
    state = json.loads((project / manifest).read_bytes())
    package = json.loads((project / state["stages"]["export"]["artifacts"]["package"]).read_bytes())
    assert package["schemaVersion"] == "hephaera-motion-package/v2"
    assert package["clips"][0]["morphBindings"]
    print("PASS: protected Bubo CLI admitted and verified an actual version 2 motion package.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--blender", type=Path)
    parser.add_argument("--cli", type=Path)
    args = parser.parse_args()
    if args.cli and not args.blender:
        parser.error("--cli requires the explicitly selected Blender executable")
    result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(MotionMorphContract))
    if not result.wasSuccessful():
        raise SystemExit(1)
    if args.blender:
        native(args.blender.resolve(), args.cli.resolve() if args.cli else None)
