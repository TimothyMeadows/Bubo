"""Audited MODEL_TO_PERFORMANCE Blender job entry point."""

import argparse
from hashlib import sha256
import json
import math
from pathlib import Path, PurePosixPath
import re
import struct
import sys

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent / "model-to-animation" / "blender"))
sys.path.insert(0, str(HERE))

from morph import assign_typed_slot, key_scalar, linearize, shape_target
from performance_glb import (CLIP, animation, axis_quaternion, body_signature, indexed, quaternion_angle,
                             read_glb, require, verify, verify_scene_clips, write_glb)

MAX_JSON = 16 * 1024 * 1024
MAX_LENGTH_SECONDS = 600
MAX_KEYS = 100_000


def digest(path):
    value = sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(128 * 1024), b""):
            value.update(block)
    return value.hexdigest()


def distinct_fields(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate JSON property")
        result[key] = value
    return result


def scalar(value, label):
    require(type(value) in (int, float) and math.isfinite(value), "Invalid " + label)
    return value


def document(path):
    require(path.is_file() and 0 < path.stat().st_size <= MAX_JSON, "Invalid job or artifact size")
    with path.open("rb") as source:
        payload = source.read(MAX_JSON + 1)
    require(len(payload) <= MAX_JSON, "Oversized job or artifact")
    return json.loads(payload.decode("utf-8"), object_pairs_hook=distinct_fields,
                      parse_constant=lambda value: scalar(value, "JSON constant"))


def new_json(path, value):
    with path.open("x", encoding="utf-8", newline="\n") as output:
        json.dump(value, output, sort_keys=True, allow_nan=False, separators=(",", ":"))
        output.write("\n")


def fields(value, required, optional=()):
    require(isinstance(value, dict) and set(required) <= set(value) <= set(required) | set(optional),
            "Unknown or missing performance fields")


def confined(root, value):
    require(isinstance(value, str) and value and "\\" not in value and ":" not in value, "Invalid relative path")
    path = PurePosixPath(value)
    require(not path.is_absolute() and path.parts and path.as_posix() == value and
            all(part not in (".", "..", ".git") and not part.endswith((" ", ".")) for part in path.parts),
            "Performance path is not canonical or confined")
    result = root
    for part in path.parts:
        result /= part
        if result.exists() or result.is_symlink():
            stat = result.lstat()
            require(not result.is_symlink() and not getattr(stat, "st_file_attributes", 0) & 0x400,
                    "Linked performance paths are forbidden")
    return result


def file_ref(root, reference):
    fields(reference, ("path", "sha256"))
    path = confined(root, reference["path"])
    require(path.is_file() and 0 < path.stat().st_size <= 512 * 1024 * 1024, "Invalid referenced file size")
    require(digest(path) == reference["sha256"], "Performance input hash changed")
    return path


def relative_ref(root, path):
    return {"path": path.relative_to(root).as_posix(), "sha256": digest(path)}


def current_objects():
    import bpy
    return sorted(bpy.context.scene.objects, key=lambda obj: obj.name)


def check_dependencies():
    import bpy
    objects = current_objects()
    require(0 < len(objects) <= 256 and all(obj.name not in ("", CLIP) for obj in objects),
            "Unsupported actor inventory")
    require(all(obj.library is None and not obj.is_instancer and (obj.data is not None or obj.type == "EMPTY")
                for obj in objects),
            "Linked, instanced or invalid actor objects need an explicitly realized working copy")
    require(all(getattr(obj.data, "library", None) is None and obj.override_library is None for obj in objects),
            "Linked or overridden actor data requires an explicitly realized working copy")
    require(not bpy.data.libraries and not bpy.utils.blend_paths(packed=True),
            "Actor contains linked libraries or unpacked external dependencies")
    require(not any(getattr(owner, "animation_data", None) is not None and owner.animation_data.drivers
                    for owner in [*objects, *bpy.data.shape_keys]), "Actor contains drivers")
    require(not any(image.source == "FILE" and not image.packed_file for image in bpy.data.images),
            "Actor contains unpacked external images")


def inspect_scene():
    targets = []
    identity = []
    vertices = 0
    corners = 0
    for obj in current_objects():
        entry = {"name": obj.name, "type": obj.type, "parent": obj.parent.name if obj.parent else None,
                 "parentType": obj.parent_type, "parentBone": obj.parent_bone, "local": [list(r) for r in obj.matrix_local]}
        if obj.type == "MESH":
            mesh = obj.data
            owner = mesh.shape_keys
            vertices += len(mesh.vertices) * (len(owner.key_blocks) + 1 if owner else 1)
            corners += len(mesh.loops)
            require(vertices <= 1_000_000 and corners <= 1_000_000, "Actor exceeds rig inspection bounds")
            geometry = sha256()
            for vertex in mesh.vertices:
                geometry.update(struct.pack("<3f", *vertex.co))
                for weight in sorted(vertex.groups, key=lambda group: group.group):
                    geometry.update(struct.pack("<If", weight.group, weight.weight))
                geometry.update(b"|")
            for polygon in mesh.polygons:
                geometry.update(struct.pack("<II", len(polygon.vertices), polygon.material_index))
                for vertex in polygon.vertices:
                    geometry.update(struct.pack("<I", vertex))
            entry.update(mesh=geometry.hexdigest(),
                         weightGroups=[group.name for group in obj.vertex_groups],
                         armatureLinks=[modifier.object.name if modifier.object else None
                                         for modifier in obj.modifiers if modifier.type == "ARMATURE"])
            if owner:
                inventory = []
                for key in owner.key_blocks:
                    shape = sha256()
                    for point in key.data:
                        shape.update(struct.pack("<3f", *point.co))
                    item = {"name": key.name, "basis": key == owner.reference_key,
                            "relative": key.relative_key.name if key.relative_key else None,
                            "neutral": key.value, "min": key.slider_min, "max": key.slider_max,
                            "geometry": shape.hexdigest()}
                    inventory.append(item)
                    if not item["basis"]:
                        targets.append({"kind": "shapeKeyWeight", "object": obj.name, "name": key.name,
                                        "neutral": key.value, "min": key.slider_min, "max": key.slider_max,
                                        "shared": mesh.users != 1 or owner.users != 1, "relative": owner.use_relative})
                entry["keys"] = inventory
        if obj.type == "ARMATURE":
            entry["bones"] = [{"name": bone.name, "parent": bone.parent.name if bone.parent else None,
                               "bind": [list(row) for row in bone.matrix_local], "deform": bone.use_deform}
                              for bone in sorted(obj.data.bones, key=lambda bone: bone.name)]
            targets.extend({"kind": "boneRotation", "object": obj.name, "name": bone["name"]} for bone in entry["bones"])
        identity.append(entry)
    raw = json.dumps(identity, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()
    return {"schemaVersion": "bubo-performance-blender-inspection/v1",
            "rigFingerprint": sha256(raw).hexdigest(), "targets": targets, "objects": len(identity)}


def validate_curves(curves):
    fields(curves, ("schemaVersion", "rigFingerprint", "clock", "channels"))
    require(curves["schemaVersion"] == "bubo-performance-curves/v1", "Unsupported facial curve schema")
    require(isinstance(curves["rigFingerprint"], str) and re.fullmatch("[a-f0-9]{64}", curves["rigFingerprint"]),
            "Invalid rig fingerprint")
    clock = curves["clock"]
    fields(clock, ("rate", "length"))
    rate = clock["rate"]
    require(type(rate) is int and 1 <= rate <= 1_000_000_000, "Invalid curve clock rate")

    def tick(value):
        require(isinstance(value, str) and re.fullmatch("0|[1-9][0-9]{0,11}", value), "Invalid sample tick")
        return int(value)

    length = tick(clock["length"])
    require(0 < length <= rate * MAX_LENGTH_SECONDS, "Performance length exceeds job bound")
    require(isinstance(curves["channels"], list) and 0 < len(curves["channels"]) <= 256, "Invalid number of facial channels")
    identities, targets = set(), set()
    total = 0
    for channel in curves["channels"]:
        fields(channel, ("id", "target", "neutral", "keys"))
        identifier = channel["id"]
        require(isinstance(identifier, str) and identifier and identifier not in identities, "Duplicate or invalid semantic channel")
        identities.add(identifier)
        target = channel["target"]
        fields(target, ("kind", "object", "name"), ("axis",))
        identity = target["kind"], target["object"], target["name"]
        require(all(isinstance(key, str) and 0 < len(key) <= 128 for key in identity) and identity not in targets,
                "Duplicate or invalid object channel ownership")
        require(target["kind"] in {"shapeKeyWeight", "boneRotation"}, "Unknown facial channel target kind")
        targets.add(identity)
        neutral = scalar(channel["neutral"], "neutral")
        if target["kind"] == "boneRotation":
            axis = target.get("axis")
            require(isinstance(axis, list) and len(axis) == 3 and abs(sum(scalar(x, "axis") ** 2 for x in axis) - 1) <= 1e-6,
                    "Jaw axis must be unit length and authored in bone-local coordinates")
            require(abs(neutral) <= 1e-6, "Jaw neutral must be its local rest rotation")
        else:
            require("axis" not in target, "Scalar shape weights cannot have an axis")
        keys = channel["keys"]
        require(isinstance(keys, list) and len(keys) >= 2, "A curve requires explicit start and end keys")
        total += len(keys)
        require(total <= MAX_KEYS, "Performance key limit exceeded")
        previous = -1
        for key in keys:
            fields(key, ("tick", "value"))
            sample = tick(key["tick"])
            require(previous < sample <= length, "Facial sample keys must increase within their clock")
            previous = sample
            value = scalar(key["value"], "weight or angle")
            if target["kind"] == "boneRotation":
                require(-math.pi <= value <= math.pi, "Jaw rotation exceeds the supported angular range")
        require(keys[0]["tick"] == "0" and previous == length, "Curve does not span the complete clock")
    return rate


def load_actor(source):
    import bpy
    require(source.suffix.lower() == ".blend", "Directed performance requires a verified editable Blender source")
    require("FINISHED" in bpy.ops.wm.open_mainfile(filepath=str(source), use_scripts=False, load_ui=False),
            "Blender failed to open the immutable actor source")
    check_dependencies()


def admitted_scene():
    import bpy
    objects = current_objects()
    names = [obj.name for obj in objects]
    names.extend(bone.name for obj in objects if obj.type == "ARMATURE" for bone in obj.data.bones)
    require(len(set(names)) == len(names), "Scene contains ambiguous object or bone names")
    return {"name": bpy.context.scene.name, "nodes": sorted(names)}


def run_export(path, clips):
    import bpy
    require(not path.exists(), "Export cannot replace an existing output")
    for action in list(bpy.data.actions):
        if action.name not in clips:
            bpy.data.actions.remove(action, do_unlink=True)
    scene = bpy.context.scene
    fps_base = scene.render.fps_base
    try:
        # Blender 4.5's glTF worker multiplies by fps_base when converting frames
        # to seconds. Invert it for export to match the editable scene's clock.
        scene.render.fps_base = 1 / fps_base
        result = bpy.ops.export_scene.gltf(filepath=str(path), export_format="GLB", export_yup=True,
                                           use_active_scene=True, export_animations=True, export_animation_mode="ACTIONS",
                                           export_anim_single_armature=False, export_force_sampling=False,
                                           export_frame_range=False, export_morph=True)
    finally:
        scene.render.fps_base = fps_base
    require("FINISHED" in result and path.is_file(), "Blender failed to export the actual animation")


def write_face_actions(curves, fps):
    import bpy
    from mathutils import Quaternion
    action = bpy.data.actions.new(CLIP)
    require(action.name == CLIP, "Actor already contains a performance clip with this name")
    owners = set()
    mappings = []
    nodes = {obj.name: obj for obj in current_objects()}
    original_bone_channels = {}
    for owner in nodes.values():
        state = owner.animation_data
        if owner.type == "ARMATURE" and state and state.action:
            original_bone_channels[owner] = tuple(
                curve.data_path for layer in state.action.layers for strip in layer.strips
                for bag in strip.channelbags if bag.slot_handle == state.action_slot_handle for curve in bag.fcurves)
    clock = curves["clock"]
    for channel in curves["channels"]:
        target = channel["target"]
        obj = nodes.get(target["object"])
        require(obj is not None, "Facial target references an absent scene object")
        kind = target["kind"]
        if kind == "shapeKeyWeight":
            owner, key, _ = shape_target(obj, target["name"])
            require(abs(key.value - channel["neutral"]) <= 0.00001, "Shape neutral differs from the rig")
            id_type = "KEY"
            binding = {"object": obj.name, "name": key.name, "min": key.slider_min, "max": key.slider_max}
        else:
            require(obj.type == "ARMATURE" and target["name"] in obj.pose.bones, "Missing declared jaw or facial bone")
            owner, bone = obj, obj.pose.bones[target["name"]]
            id_type = "OBJECT"
            require(not bone.constraints, "Constrained facial bones require an explicitly baked owner")
            require(abs(bone.matrix_basis.to_quaternion().w) >= 1 - 1e-6,
                    "Facial bone has a non-rest rotation and needs an explicitly calibrated neutral")
            stem = bone.path_from_id() + "."
            require(not any(path.startswith(stem) for path in original_bone_channels.get(owner, ())),
                    "The selected facial bone already belongs to the prior body action")
            binding = {"object": obj.name, "name": bone.name, "axis": target["axis"],
                       "path": "rotation", "quaternionOrder": "xyzw"}
        if owner not in owners:
            prior = getattr(owner, "animation_data", None)
            require(not prior or not prior.nla_tracks,
                    "Existing NLA ownership needs an explicitly prepared actor before facial authoring")
            if prior and prior.action:
                require(prior.action_slot is not None and prior.action_blend_type == "REPLACE" and
                        prior.action_influence == 1 and not prior.use_tweak_mode and not prior.nla_tracks,
                        "Prior active action needs an independently reviewed nonambiguous NLA ownership")
                require(id_type == "OBJECT", "Previously animated shape keys need a reviewed separate owner")
                previous = prior.action
                track = prior.nla_tracks.new()
                track.name = previous.name
                start, _ = previous.frame_range
                require(start == int(start), "Fractional prior action placement needs an explicit reviewed policy")
                strip = track.strips.new(previous.name, int(start), previous)
                strip.action_slot = prior.action_slot
                track.mute = True
            assign_typed_slot(owner, action, id_type)
            owners.add(owner)
        for sample in channel["keys"]:
            frame = int(sample["tick"]) * fps / clock["rate"]
            if kind == "shapeKeyWeight":
                key.value = sample["value"]
                key_scalar(owner, key, frame, sample["value"])
            else:
                bone.rotation_mode = "QUATERNION"
                bone.rotation_quaternion = Quaternion(target["axis"], sample["value"])
                require(bone.keyframe_insert("rotation_quaternion", frame=frame), "Blender failed to key a facial bone")
        mappings.append({**binding, "id": channel["id"], "kind": kind, "neutral": channel["neutral"]})
    action.use_fake_user = True
    linearize(action)
    bpy.context.scene.frame_set(0)
    return mappings


def bind_glb(document, mappings):
    face = animation(document, CLIP)
    nodes = {}
    for index, node in enumerate(document.get("nodes", [])):
        name = node.get("name")
        require(name is None or name not in nodes, "GLB contains ambiguous named nodes")
        if name is not None:
            nodes[name] = index
    bindings = []
    allowed = set()
    for source in mappings:
        entry = {key: value for key, value in source.items() if key != "object"}
        if source["kind"] == "shapeKeyWeight":
            require(source["object"] in nodes, "Exporter lost the mesh bound to facial weights")
            index = nodes[source["object"]]
            mesh = indexed(document["meshes"], document["nodes"][index].get("mesh"), "facial mesh")
            names = mesh.get("extras", {}).get("targetNames", [])
            require(names.count(source["name"]) == 1, "Exporter lost the named shape target")
            require(mesh.get("primitives"), "Exporter lost the shape primitive")
            for primitive, _ in enumerate(mesh["primitives"]):
                bindings.append({**entry, "node": index, "primitive": primitive,
                                 "targetIndex": names.index(source["name"])})
            allowed.add((index, "weights"))
        else:
            require(source["name"] in nodes, "Exporter lost the named facial bone")
            index = nodes[source["name"]]
            node = document["nodes"][index]
            require("matrix" not in node, "Animated bone must expose standard TRS")
            bindings.append({**entry, "node": index, "neutralQuaternion": node.get("rotation", [0, 0, 0, 1])})
            allowed.add((index, "rotation"))
    face["channels"] = [value for value in face["channels"]
                        if (value["target"]["node"], value["target"]["path"]) in allowed]
    require(len(bindings) <= 512, "Portable binding row budget exceeded")
    return bindings


def imported_curves(owner, action, path):
    state = owner.animation_data
    require(state is not None, "Fresh Blender import lost an animation owner")
    slots = {strip.action_slot for track in state.nla_tracks for strip in track.strips
             if strip.action == action and strip.action_slot is not None}
    if state.action == action and state.action_slot is not None:
        slots.add(state.action_slot)
    require(len(slots) == 1, "Fresh Blender import lost the exact action slot binding")
    handle = next(iter(slots)).handle
    return sorted((curve for layer in action.layers
                   for strip in layer.strips if strip.type == "KEYFRAME"
                   for bag in strip.channelbags if bag.slot_handle == handle
                   for curve in bag.fcurves if curve.data_path == path), key=lambda curve: curve.array_index)


def check_reimport(curves, document, bindings):
    import bpy
    nodes = {obj.name: obj for obj in current_objects()}
    action = bpy.data.actions.get(CLIP)
    require(action is not None, "Fresh Blender import lost the facial action")
    scene = bpy.context.scene
    fps = scene.render.fps / scene.render.fps_base
    offset = action.frame_range[0]
    require(math.isfinite(fps) and fps > 0 and
            abs((action.frame_range[1] - offset) / fps -
                int(curves["clock"]["length"]) / curves["clock"]["rate"]) <= 1 / fps,
            "Fresh Blender facial action differs in playable length")
    weight_error = 0.0
    rotation_error = 0.0
    checked = 0
    for channel in curves["channels"]:
        target = channel["target"]
        obj = nodes.get(target["object"])
        require(obj is not None, "Fresh Blender import lost a named facial object")
        keys = channel["keys"]
        frames = [offset + int(key["tick"]) * fps / curves["clock"]["rate"] for key in keys]
        if target["kind"] == "shapeKeyWeight":
            owners = [candidate.data.shape_keys for candidate in (obj, *obj.children_recursive)
                      if candidate.type == "MESH" and candidate.data.shape_keys and
                      candidate.data.shape_keys.key_blocks.get(target["name"])]
            if not owners:
                # Blender can reparent an imported skinned primitive to its armature
                # while retaining the original exported mesh node as an empty.
                binding = next(item for item in bindings["channels"] if item["id"] == channel["id"])
                mesh = document["meshes"][document["nodes"][binding["node"]]["mesh"]]
                mesh_name = mesh.get("name")
                candidates = [candidate for candidate in nodes.values()
                              if candidate.type == "MESH" and candidate.data.name == mesh_name and
                              candidate.data.shape_keys and candidate.data.shape_keys.key_blocks.get(target["name"])]
                require(isinstance(mesh_name, str) and len(candidates) == 1,
                        "Fresh Blender import has ambiguous reparented morph ownership")
                owners = [candidates[0].data.shape_keys]
            require(owners, "Fresh Blender import lost a named shape")
            for owner in owners:
                binding = owner.key_blocks[target["name"]].path_from_id("value")
                matched = imported_curves(owner, action, binding)
                require(len(matched) == 1, "Fresh Blender import lost a scalar face curve")
                curve = matched[0]
                weight_error = max(weight_error, *(abs(curve.evaluate(frame) - key["value"])
                                                   for frame, key in zip(frames, keys)))
                checked += 1
        else:
            require(obj.type == "ARMATURE" and target["name"] in obj.pose.bones,
                    "Fresh Blender import lost the expected jaw bone")
            path = obj.pose.bones[target["name"]].path_from_id("rotation_quaternion")
            matched = imported_curves(obj, action, path)
            require([curve.array_index for curve in matched] == [0, 1, 2, 3],
                    "Fresh Blender import lost a facial quaternion curve")
            for frame, key in zip(frames, keys):
                w, x, y, z = [curve.evaluate(frame) for curve in matched]
                # The matching BLENDER import mode restores the original pose-local
                # axes, and the quaternion F-curves are stored in Blender's wxyz order.
                expected = axis_quaternion(target["axis"], key["value"])
                rotation_error = max(rotation_error, math.degrees(quaternion_angle(expected, [x, y, z, w])))
            checked += 1
    require(weight_error <= .001 and rotation_error <= .25,
            "Fresh Blender import changed reviewed facial motion")
    return {"sampledTargets": checked, "maxWeightError": weight_error,
            "maxRotationTravelErrorDegrees": rotation_error}


def main():
    import bpy
    parser = argparse.ArgumentParser()
    parser.add_argument("--job", required=True)
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    require(bpy.app.version[:2] == (4, 5), "Performance authoring requires an exact Blender 4.5 LTS executable")
    job_path = Path(args.job).resolve(strict=True)
    job = document(job_path)
    mode = job.get("operation")
    base = ("schemaVersion", "operation", "root", "input", "outputDir")
    if mode == "bake":
        fields(job, (*base, "curves"), ("bodyClip",))
    elif mode == "verify":
        fields(job, (*base, "curves", "authored"))
    else:
        require(mode == "inspect", "Unknown performance Blender operation")
        fields(job, base)
    require(job["schemaVersion"] == "bubo-performance-blender-job/v1", "Unsupported performance Blender job")
    root = Path(job["root"])
    require(root.is_absolute(), "Blender job root must be actual and absolute")
    root = root.resolve(strict=True)
    require(job_path.is_relative_to(root), "Blender job file is outside the protected project")
    source = file_ref(root, job["input"])
    output = confined(root, job["outputDir"])
    require(not source.is_relative_to(output) and (output.is_dir() and not any(output.iterdir()) or not output.exists()),
            "Performance output must be a fresh owned directory")
    input_refs = [job["input"]]
    if mode != "inspect":
        curves = document(file_ref(root, job["curves"]))
        validate_curves(curves)
        input_refs.append(job["curves"])
    output.mkdir(parents=True, exist_ok=True)
    if mode == "verify":
        require(source.suffix.lower() == ".glb", "Fresh performance verification requires the actual GLB")
        packet = document(file_ref(root, job["authored"]))
        input_refs.append(job["authored"])
        require(packet.get("schemaVersion") == "bubo-performance-blender-bindings/v1",
                "Performance binding packet has the wrong schema")
        gltf, binary = read_glb(source)
        metrics = verify(gltf, binary, curves, packet)
        bpy.ops.wm.read_factory_settings(use_empty=True)
        require("FINISHED" in bpy.ops.import_scene.gltf(filepath=str(source), bone_heuristic="BLENDER"),
                "Fresh Blender process failed to re-import GLB")
        metrics["reimport"] = check_reimport(curves, gltf, packet)
        report = {"schemaVersion": "bubo-performance-blender-verification/v1", "freshImport": True,
                  "glb": job["input"], "bindings": job["authored"], "curves": job["curves"], "metrics": metrics,
                  "blenderVersion": bpy.app.version_string}
        result = output / "verification.json"
    else:
        load_actor(source)
        identity = inspect_scene()
        if mode == "inspect":
            report, result = {**identity, "input": job["input"], "blenderVersion": bpy.app.version_string}, output / "inspection.json"
        else:
            scene = bpy.context.scene
            fps = scene.render.fps / scene.render.fps_base
            require(math.isfinite(fps) and 1 <= fps <= 240, "Actor FPS is outside the supported authoring bounds")
            frame_rate = fps
            if math.isclose(scene.render.fps_base, 1.001, rel_tol=1e-7):
                frame_rate = {"numerator": scene.render.fps * 1000, "denominator": 1001}
            require(curves["rigFingerprint"] == identity["rigFingerprint"], "Facial curves were calibrated for a different rig")
            scene_inventory = admitted_scene()
            prior = {}
            clips = [CLIP]
            if "bodyClip" in job:
                require(isinstance(job["bodyClip"], str) and job["bodyClip"] not in ("", CLIP), "Invalid prior body clip name")
                baseline = output / "body-baseline.glb"
                run_export(baseline, [job["bodyClip"]])
                base, payload = read_glb(baseline)
                verify_scene_clips(base, scene_inventory, [job["bodyClip"]])
                prior = {"bodyClip": job["bodyClip"], "bodyClipSha256": body_signature(base, payload, job["bodyClip"])}
                clips.append(job["bodyClip"])
                del base, payload
                load_actor(source)
            mappings = write_face_actions(curves, fps)
            editable = output / "performance.blend"
            require("FINISHED" in bpy.ops.wm.save_as_mainfile(filepath=str(editable), copy=True),
                    "Failed to write editable performance")
            exported = output / "native-export.glb"
            run_export(exported, clips)
            gltf, binary = read_glb(exported)
            packet = {"schemaVersion": "bubo-performance-blender-bindings/v1", "rigFingerprint": identity["rigFingerprint"],
                      "clip": CLIP, "clock": curves["clock"], "durationSeconds": int(curves["clock"]["length"]) / curves["clock"]["rate"],
                      "frameRate": frame_rate, "scene": scene_inventory, "channels": bind_glb(gltf, mappings), **prior}
            metrics = verify(gltf, binary, curves, packet)
            portable = output / "performance.glb"
            write_glb(portable, gltf, binary)
            bindings = output / "bindings.json"
            new_json(bindings, packet)
            report = {"schemaVersion": "bubo-performance-blender-bake/v1", "input": job["input"],
                      "rigFingerprint": identity["rigFingerprint"], "metrics": metrics,
                      "blend": relative_ref(root, editable), "glb": relative_ref(root, portable),
                      "bindings": relative_ref(root, bindings), "blenderVersion": bpy.app.version_string}
            result = output / "report.json"
    for reference in input_refs:
        file_ref(root, reference)
    new_json(result, report)


if __name__ == "__main__":
    main()
