"""Blender-only assertions for the synthetic cinematic integration fixture."""

from fractions import Fraction
import json
from pathlib import Path
import sys

import bpy


ROOT = Path(__file__).resolve().parents[1]
sys.dont_write_bytecode = True
sys.path.insert(0, str(ROOT / "resources/model-to-performance/blender"))
from performance import import_actor, imported_curves, imported_mesh_owner
from performance_glb import read_glb


def make_markers(source, bindings_path, output):
    bpy.ops.wm.open_mainfile(filepath=str(source), use_scripts=False, load_ui=False)
    bindings = json.loads(bindings_path.read_bytes())
    name, rate = bindings["bodyClip"], bindings["clock"]["rate"]
    action, scene = bpy.data.actions[name], bpy.context.scene
    frame_rate = bindings["frameRate"]
    fps = Fraction(frame_rate["numerator"], frame_rate["denominator"])
    assert abs(float(fps) - scene.render.fps / scene.render.fps_base) < 1e-5
    markers = [{"id": "hold-hammer", "name": marker.name, "tick": str(round(marker.frame * rate / fps))}
               for marker in action.pose_markers]
    assert [(marker.name, marker.frame) for marker in action.pose_markers] == [("HoldHammer", 60)]
    assert markers == [{"id": "hold-hammer", "name": "HoldHammer", "tick": "48048"}]
    value = {"schemaVersion": "bubo-performance-cinematic-markers/v1", "bodyClip": name,
             "bodyClipSha256": bindings["bodyClipSha256"], "rate": rate, "markers": markers}
    with output.open("x", encoding="utf-8") as stream:
        json.dump(value, stream)


def check_cinematic(glb, bindings_path, report_path):
    model, binary = read_glb(glb)
    imported = import_actor(glb, model, binary)
    bindings, report = [json.loads(file.read_bytes()) for file in (bindings_path, report_path)]
    expected_names = {bindings["clip"], bindings["bodyClip"], "PerformanceCinematic"}
    assert expected_names <= {action.name for action in bpy.data.actions}
    face, body, combined = [bpy.data.actions[name] for name in (bindings["clip"], bindings["bodyClip"], "PerformanceCinematic")]
    rig = bpy.data.objects["SmithRig"]
    assert bpy.data.objects["Hammer"].parent is rig
    jaw_path = rig.pose.bones["Jaw"].path_from_id("rotation_quaternion")
    hand_path = rig.pose.bones["HandR"].path_from_id("location")
    wink = next(channel for channel in bindings["channels"] if channel["id"] == "blink.left")
    mesh = imported_mesh_owner(imported, wink["node"], model["nodes"][wink["node"]]["mesh"])
    blink_path = mesh.key_blocks["BlinkLeft"].path_from_id("value")
    scene = bpy.context.scene
    rate = scene.render.fps / scene.render.fps_base
    assert abs(combined.frame_range[1] / rate - report["timing"]["bodyGlbEndSeconds"]) < 1 / rate
    assert report["markers"] == [{"id": "hold-hammer", "name": "HoldHammer", "tick": "48048"}]
    assert report["timing"]["bodyEndTick"] == "96096"

    def sample(owner, action, path, time):
        return [curve.evaluate(time * rate) for curve in imported_curves(owner, action, path)]

    for owner, original, path, count in [(mesh, face, blink_path, 1), (rig, face, jaw_path, 4), (rig, body, hand_path, 3)]:
        for seconds in (0.0, .5, 1.0, 2.0, 2.002, 3.0, 4.0):
            left, right = sample(owner, original, path, seconds), sample(owner, combined, path, seconds)
            assert len(left) == len(right) == count, (path, left, right)
            assert all(abs(a - b) < 1e-5 for a, b in zip(left, right, strict=True)), (path, seconds, left, right)
    assert abs(sample(mesh, combined, blink_path, 1.0)[0] - .82) < 1e-5
    assert abs(sample(mesh, combined, blink_path, 3.0)[0] - .075) < 1e-5
    assert any(abs(value) > .04 for value in sample(rig, combined, hand_path, 2.002))
    print("PASS: fresh Blender imported combined body, jaw and morph slots and preserved the authored body interval.")


if __name__ == "__main__":
    command, *args = sys.argv[sys.argv.index("--") + 1:]
    {"markers": make_markers, "verify": check_cinematic}[command](*map(Path, args))
