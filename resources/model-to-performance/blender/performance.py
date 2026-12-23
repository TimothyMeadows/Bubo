"""Audited MODEL_TO_PERFORMANCE Blender job entry point."""

import argparse
from hashlib import sha256
from itertools import chain, pairwise
import json
import math
from pathlib import Path, PurePosixPath
import re
import struct
import sys
from tempfile import TemporaryDirectory
from types import ModuleType

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
RESOURCE_ROOT = HERE.parents[1]
SCRIPT_INVENTORY = json.loads((HERE / "scripts.json").read_bytes())["files"]


def audited_helper(relative, name):
    path = RESOURCE_ROOT / relative
    contents = path.read_bytes()
    if sha256(contents).hexdigest() != SCRIPT_INVENTORY.get("resources/" + relative):
        raise ValueError("Audited Blender helper changed: " + relative)
    module = ModuleType(name)
    module.__file__ = str(path)
    exec(compile(contents, str(path), "exec"), vars(module))
    return module


morph = audited_helper("model-to-animation/blender/morph.py", "_bubo_performance_morph")
glb = audited_helper("model-to-performance/blender/performance_glb.py", "_bubo_performance_glb")
contact_qa = audited_helper("model-to-performance/blender/contact_qa.py", "_bubo_performance_contact_qa")
rig_preparation = audited_helper("model-to-performance/blender/rig_preparation.py", "_bubo_performance_rig_preparation")
morph_geometry = audited_helper("model-to-performance/blender/morph_geometry.py", "_bubo_performance_morph_geometry")
scene_geometry = audited_helper("model-to-performance/blender/morph_scene_geometry.py", "_bubo_performance_morph_scene_geometry")
require = glb.require
CLIP = glb.CLIP

MAX_JSON = 16 * 1024 * 1024
MAX_LENGTH_SECONDS = 600
MAX_KEYS = 100_000
MAX_PACKED_WEIGHTS = 2_000_000
MAX_WEIGHT_VERIFICATION_ERROR = .001
MAX_ROTATION_VERIFICATION_ERROR = .25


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


def check_dependencies(*, rig_copy=False):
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
    if rig_copy:
        require(not any(getattr(owner, "animation_data", None) for owner in [*bpy.data.meshes, *bpy.data.armatures]),
                "Rig preparation cannot preserve mesh or armature datablock animation or drivers")
    require(not any(image.source == "FILE" and not image.packed_file for image in bpy.data.images),
            "Actor contains unpacked external images")


def inspect_scene(ignored_binding=None):
    from io_scene_gltf2.blender.com.data_path import get_sk_exported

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
            ignored = obj.vertex_groups.get(ignored_binding[1]) if ignored_binding and obj.name == ignored_binding[0] else None
            ignored_index = ignored.index if ignored is not None else -1
            vertices += len(mesh.vertices) * (len(owner.key_blocks) + 1 if owner else 1)
            corners += len(mesh.loops)
            require(vertices <= 1_000_000 and corners <= 1_000_000, "Actor exceeds rig inspection bounds")
            geometry = sha256()
            for vertex in mesh.vertices:
                geometry.update(struct.pack("<3f", *vertex.co))
                for weight in sorted(vertex.groups, key=lambda group: group.group):
                    if weight.group != ignored_index:
                        geometry.update(struct.pack("<If", weight.group, weight.weight))
                geometry.update(b"|")
            for polygon in mesh.polygons:
                geometry.update(struct.pack("<II", len(polygon.vertices), polygon.material_index))
                for vertex in polygon.vertices:
                    geometry.update(struct.pack("<I", vertex))
            entry.update(mesh=geometry.hexdigest(),
                         weightGroups=[group.name for group in obj.vertex_groups if group.index != ignored_index],
                         armatureLinks=[modifier.object.name if modifier.object else None
                                         for modifier in obj.modifiers if modifier.type == "ARMATURE"])
            if owner:
                inventory = []
                exported = {key.name for key in get_sk_exported(owner.key_blocks)}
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
                                        "shared": mesh.users != 1 or owner.users != 1, "relative": owner.use_relative,
                                        "exported": key.name in exported})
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
        glb.encoded_times(keys, rate)
        if target["kind"] == "boneRotation":
            glb.signed_spans(keys)
    return rate


def preflight_actor(path):
    block = struct.Struct("<4siQii")
    size = path.stat().st_size
    with path.open("rb") as source:
        header = source.read(12)
        require(re.fullmatch(rb"BLENDER-v[0-9]{3}", header) and 280 <= int(header[9:]) <= 405,
                "Performance needs an uncompressed little-endian 64-bit Blender 2.80â€“4.5 working copy")
        found_dna = False
        for _ in range(2_000_000):
            raw = source.read(block.size)
            require(len(raw) == block.size, "Incomplete Blender block inventory")
            kind, length, _, _, _ = block.unpack(raw)
            require(kind not in {b"LI\0\0", b"LIBR", b"ID\0\0"},
                    "Actor contains linked libraries or unpacked external dependencies")
            require(0 <= length <= size - source.tell(), "Invalid Blender block length")
            if kind == b"ENDB":
                require(found_dna and length == 0 and source.tell() == size, "Invalid Blender file terminator")
                return
            if kind == b"DNA1":
                require(not found_dna and length > 0, "Invalid Blender DNA inventory")
                found_dna = True
            source.seek(length, 1)
    raise ValueError("Blender block inventory exceeds the supported budget")


def copy_admitted(source, snapshot, expected, limit):
    digest = sha256()
    size = 0
    with source.open("rb") as incoming, snapshot.open("xb") as staged:
        for chunk in iter(lambda: incoming.read(128 * 1024), b""):
            size += len(chunk)
            require(size <= limit, "Actor snapshot exceeds the source byte budget")
            digest.update(chunk)
            staged.write(chunk)
    require(digest.hexdigest() == expected, "Actor bytes changed before dependency admission")


def load_actor(source, expected, output, *, rig_copy=False):
    import bpy
    require(source.suffix.lower() == ".blend", "Directed performance requires a verified editable Blender source")
    with TemporaryDirectory(prefix="admitted-actor-", dir=output) as temp:
        snapshot = Path(temp) / "actor.blend"
        copy_admitted(source, snapshot, expected, 512 * 1024 * 1024)
        preflight_actor(snapshot)
        require("FINISHED" in bpy.ops.wm.open_mainfile(filepath=str(snapshot), use_scripts=False, load_ui=False),
                "Blender failed to open the immutable actor source")
    check_dependencies(rig_copy=rig_copy)


def admitted_scene():
    import bpy
    objects = current_objects()
    names = [obj.name for obj in objects]
    names.extend(bone.name for obj in objects if obj.type == "ARMATURE" for bone in obj.data.bones)
    require(len(set(names)) == len(names), "Scene contains ambiguous object or bone names")
    return {"name": bpy.context.scene.name, "nodes": sorted(names)}


def run_export(path, clips, *, correspondence=False):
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
                                           export_frame_range=False, export_morph=True, export_attributes=correspondence)
    finally:
        scene.render.fps_base = fps_base
    require("FINISHED" in result and path.is_file(), "Blender failed to export the actual animation")


def shape_timelines(channels, clock, fps, targets):
    schedules = {}
    shape_counts = {}
    widths = {}
    for target in targets:
        if target["kind"] == "shapeKeyWeight" and target["exported"]:
            name = target["object"]
            widths[name] = widths.get(name, 0) + 1
    bone_keys = 0
    for channel in channels:
        target = channel["target"]
        if target["kind"] == "shapeKeyWeight":
            name = target["object"]
            schedules.setdefault(name, set()).update(int(key["tick"]) for key in channel["keys"])
            shape_counts[name] = shape_counts.get(name, 0) + 1
        else:
            bone_keys += len(channel["keys"])
    require(bone_keys + sum(len(ticks) * shape_counts[name] for name, ticks in schedules.items()) <= MAX_KEYS,
            "Common morph sampler times exceed the Blender performance key limit")
    require(all(name in widths for name in schedules), "Facial target references an uninspected shape owner")
    require(sum(len(ticks) * widths[name] for name, ticks in schedules.items()) <= MAX_PACKED_WEIGHTS,
            "Packed morph sampler weights exceed the Blender performance limit")
    result = {}
    for name, values in schedules.items():
        ticks = sorted(values)
        frames = [glb.float32(tick * fps / clock["rate"]) for tick in ticks]
        require(all(a < b for a, b in zip(frames, frames[1:])), "Distinct face keys collapse at Blender frame precision")
        result[name] = ticks, frames
    return result


def write_face_actions(curves, fps, body_targets, shapes):
    import bpy
    from mathutils import Quaternion
    action = bpy.data.actions.new(CLIP)
    require(action.name == CLIP, "Actor already contains a performance clip with this name")
    owners = {}
    mappings = []
    nodes = {obj.name: obj for obj in current_objects()}
    clock = curves["clock"]
    for channel in curves["channels"]:
        target = channel["target"]
        obj = nodes.get(target["object"])
        require(obj is not None, "Facial target references an absent scene object")
        kind = target["kind"]
        if kind == "shapeKeyWeight":
            owner, key, _ = morph.shape_target(obj, target["name"])
            require("weights" not in body_targets.get(obj.name, ()),
                    "The selected body action already owns a facial morph node")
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
            require(bone.name not in body_targets, "The selected facial bone already belongs to the selected body action")
            binding = {"object": obj.name, "name": bone.name, "axis": target["axis"],
                       "path": "rotation", "quaternionOrder": "xyzw"}
        if owner not in owners:
            prior = getattr(owner, "animation_data", None)
            require(not prior or all(track.mute for track in prior.nla_tracks),
                    "Existing NLA ownership needs an explicitly prepared actor before facial authoring")
            if prior and prior.action:
                require(prior.action_slot is not None and prior.action_blend_type == "REPLACE" and
                        prior.action_influence == 1 and not prior.use_tweak_mode,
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
            owners[owner] = morph.assign_typed_slot(owner, action, id_type)
        if kind == "shapeKeyWeight":
            ticks, frames = shapes[target["object"]]
            source_ticks = [int(sample["tick"]) for sample in channel["keys"]]
            source_values = [sample["value"] for sample in channel["keys"]]
            # glTF packs one weight vector per mesh sample. Match the scalar
            # time grids so the exporter can write the keys directly.
            exact = dict(zip(source_ticks, source_values, strict=True))
            weights = [exact[tick] if tick in exact else glb.scalar_at(source_ticks, source_values, tick) for tick in ticks]
            morph.write_scalar_curve(action, owners[owner], key, frames, weights)
        else:
            frames = [glb.float32(int(sample["tick"]) * fps / clock["rate"]) for sample in channel["keys"]]
            require(all(a < b for a, b in zip(frames, frames[1:])), "Distinct face keys collapse at Blender frame precision")
            for frame, sample in zip(frames, channel["keys"], strict=True):
                bone.rotation_mode = "QUATERNION"
                bone.rotation_quaternion = Quaternion(target["axis"], sample["value"])
                require(bone.keyframe_insert("rotation_quaternion", frame=frame), "Blender failed to key a facial bone")
        mappings.append({**binding, "id": channel["id"], "kind": kind, "neutral": channel["neutral"]})
    action.use_fake_user = True
    morph.linearize(action)
    bpy.context.scene.frame_set(0)
    return mappings


def bind_glb(document, mappings):
    face = glb.animation(document, CLIP)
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
            mesh = glb.indexed(document["meshes"], document["nodes"][index].get("mesh"), "facial mesh")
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


def check_packed_morph_budget(document, face):
    values = 0
    for channel in face["channels"]:
        if channel["target"]["path"] != "weights":
            continue
        sampler = glb.indexed(face["samplers"], channel["sampler"], "face sampler")
        count = glb.indexed(document["accessors"], sampler["output"], "weight accessor").get("count")
        require(type(count) is int and 0 < count <= MAX_PACKED_WEIGHTS - values,
                "Packed morph sampler weights exceed the Blender performance limit")
        values += count


def diagnostic_samplers(document, binary, face):
    check_packed_morph_budget(document, face)
    grids = {}
    for channel in face["channels"]:
        sampler = glb.indexed(face["samplers"], channel["sampler"], "face sampler")
        accessor = sampler["input"]
        if accessor not in grids:
            times = glb.track_times(document, binary, accessor)
            grids[accessor] = times, [0.] * (len(times) - 1)
        times, risks = grids[accessor]
        weights = channel["target"]["path"] == "weights"
        values = glb.accessor(document, binary, sampler["output"], "SCALAR" if weights else "VEC4")
        if weights:
            width, remainder = divmod(len(values), len(times))
            require(width and not remainder, "Invalid diagnostic morph sampler width")
            for index, begin in enumerate(range(0, len(values) - width, width)):
                change = max(abs(values[key + width][0] - values[key][0]) for key in range(begin, begin + width))
                risks[index] = max(risks[index], change / (MAX_WEIGHT_VERIFICATION_ERROR / 2))
        else:
            require(len(values) == len(times), "Invalid diagnostic quaternion sample count")
            for index, (left, right) in enumerate(zip(values, values[1:])):
                angle = glb.quaternion_angle(left, right)
                # The highest angular derivative of normalized linear interpolation
                # occurs at the midpoint of the shortest quaternion arc.
                change = math.degrees(4 * math.tan(angle / 4))
                risks[index] = max(risks[index], change / (MAX_ROTATION_VERIFICATION_ERROR / 2))
    return list(grids.values())


def diagnostic_rate(samplers, preferred, maximum_rate, maximum_frame):
    remaining_intervals = 5_000_000

    def representable(rate):
        nonlocal remaining_intervals
        for times, risks in samplers:
            if times[-1] * rate > maximum_frame:
                return False
            start = glb.float32(times[0] * rate)
            for (left, right), risk in zip(pairwise(times), risks, strict=True):
                remaining_intervals -= 1
                if remaining_intervals < 0:
                    raise ValueError("The Blender diagnostic timebase search exceeded its interval budget")
                end = glb.float32(right * rate)
                span = end - start
                midpoint = glb.float32((left + right) * rate / 2)
                # Moving intervals need a distinct midpoint. Its time rounding
                # can spend at most half the verification tolerance for the
                # actual delivered weight or rotation change on this grid.
                if span < .02 or risk and (not start < midpoint < end or abs(midpoint - (start + end) / 2) * risk > span):
                    return False
                start = end
        return True

    if representable(preferred):
        return preferred
    closest = min(right - left for times, _ in samplers for left, right in zip(times, times[1:]))
    minimum = max(1, math.ceil(.02 / closest))
    bound = min(maximum_rate, math.floor(maximum_frame / max(times[-1] for times, _ in samplers)))
    # Doubling a binary32 time moves its exponent without rounding the mantissa.
    # Try that first for closely spaced keys, followed by common delivery rates
    # and the rest of the bounded integer range when no usual rate fits.
    binary_rate = 1 << (minimum - 1).bit_length()
    usual = (minimum, binary_rate, 24, 25, 30, 48, 50, 60, 90, 100, 120, 144, 180, 200, 240, bound)
    attempted = {preferred}
    for rate in chain(usual, range(1, bound + 1)):
        if rate in attempted or not 1 <= rate <= bound:
            continue
        if representable(rate):
            return rate
        attempted.add(rate)
    raise ValueError("The face clip needs a Blender diagnostic timebase outside the supported frame range or key precision")


def import_actor(snapshot, document, binary):
    import bpy
    from io_scene_gltf2.blender.imp.blender_gltf import BlenderGlTF
    from io_scene_gltf2.io.imp.gltf2_io_gltf import glTFImporter

    require(not any("uri" in item for collection in ("buffers", "images") for item in document.get(collection, ())),
            "Performance GLB must embed its complete media closure")
    bpy.ops.wm.read_factory_settings(use_empty=True)
    face = glb.animation(document, CLIP)
    samples = diagnostic_samplers(document, binary, face)
    scene = bpy.context.scene
    fps = scene.render.fps / scene.render.fps_base
    # Blender's importer updates every FCurve using its frame-space editing
    # tolerance. Expand only this fresh diagnostic scene's frame coordinate
    # so the same GLB seconds remain distinct after stock import.
    verified_fps = diagnostic_rate(samples, fps, scene.render.bl_rna.properties["fps"].hard_max,
                                   scene.bl_rna.properties["frame_end"].hard_max)
    if verified_fps != fps:
        scene.render.fps = verified_fps
        scene.render.fps_base = 1
    properties = bpy.ops.import_scene.gltf.get_rna_type().properties
    keys = ("bone_shape_scale_factor", "disable_bone_shape", "export_import_convert_lighting_mode",
            "guess_original_bind_pose", "import_merge_material_slots", "import_pack_images",
            "import_scene_as_collection", "import_scene_extras", "import_select_created_objects",
            "import_shading", "import_unused_materials", "import_webp_texture", "loglevel", "merge_vertices")
    settings = {key: properties[key].default for key in keys}
    settings.update(bone_heuristic="BLENDER", import_user_extensions=[])
    importer = glTFImporter(str(snapshot), settings)
    importer.read()
    importer.checks()
    BlenderGlTF.create(importer)
    return importer


def imported_mesh_owner(importer, node_index, mesh_index):
    require(importer.data.nodes[node_index].mesh == mesh_index, "Fresh import changed the admitted mesh index")
    candidates = [node.blender_object for node in importer.vnodes.values()
                  if node.mesh_node_idx == node_index and node.blender_object is not None]
    require(len(candidates) == 1 and candidates[0].type == "MESH" and candidates[0].data.shape_keys,
            "Fresh Blender import lost the exact admitted mesh instance")
    return candidates[0].data.shape_keys


def check_reimport(curves, document, binary, bindings, importer):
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
    clip = glb.animation(document, CLIP)
    channels = {(item["target"]["node"], item["target"]["path"]): item for item in clip["channels"]}
    sample_times = {}
    rate = curves["clock"]["rate"]
    for channel in curves["channels"]:
        target = channel["target"]
        binding = next(item for item in bindings["channels"] if item["id"] == channel["id"])
        rotation = target["kind"] == "boneRotation"
        native = channels[binding["node"], "rotation" if rotation else "weights"]
        accessor = glb.indexed(clip["samplers"], native["sampler"], "face sampler")["input"]
        if accessor not in sample_times:
            sample_times[accessor] = glb.track_times(document, binary, accessor)
        times = sample_times[accessor]
        frames = [offset + glb.float32(time * fps) for time in times]
        expected = glb.delivered_samples(times, channel["keys"], rate)
        if target["kind"] == "shapeKeyWeight":
            mesh_index = document["nodes"][binding["node"]]["mesh"]
            owner = imported_mesh_owner(importer, binding["node"], mesh_index)
            key = owner.key_blocks.get(target["name"])
            require(key is not None and key == owner.key_blocks[binding["targetIndex"] + 1],
                    "Fresh Blender import changed the admitted shape target order")
            matched = imported_curves(owner, action, key.path_from_id("value"))
            require(len(matched) == 1, "Fresh Blender import lost a scalar face curve")
            mids = ((offset + glb.float32(time * fps), weight)
                    for time, weight in glb.midpoint_samples(times, channel["keys"], rate))
            weight_error = max(weight_error, max(abs(matched[0].evaluate(frame) - value)
                                                  for frame, value in chain(zip(frames, expected, strict=True), mids)))
        else:
            obj = nodes.get(target["object"])
            require(obj is not None and obj.type == "ARMATURE" and target["name"] in obj.pose.bones,
                    "Fresh Blender import lost the expected jaw bone")
            path = obj.pose.bones[target["name"]].path_from_id("rotation_quaternion")
            matched = imported_curves(obj, action, path)
            require([curve.array_index for curve in matched] == [0, 1, 2, 3],
                    "Fresh Blender import lost a facial quaternion curve")
            mids = ((offset + glb.float32(time * fps), angle)
                    for time, angle in glb.midpoint_samples(times, channel["keys"], rate))
            for frame, angle in chain(zip(frames, expected, strict=True), mids):
                w, x, y, z = [curve.evaluate(frame) for curve in matched]
                # The matching BLENDER import mode restores the original pose-local
                # axes, and the quaternion F-curves are stored in Blender's wxyz order.
                orientation = glb.axis_quaternion(target["axis"], angle)
                actual = glb.normalize_quaternion([x, y, z, w])
                rotation_error = max(rotation_error, math.degrees(glb.quaternion_angle(orientation, actual)))
        checked += 1
    require(weight_error <= MAX_WEIGHT_VERIFICATION_ERROR and rotation_error <= MAX_ROTATION_VERIFICATION_ERROR,
            "Fresh Blender import changed reviewed facial motion")
    return {"sampledTargets": checked, "maxWeightError": weight_error,
            "maxRotationTravelErrorDegrees": rotation_error}


def run_rig_copy(job, root, source, output):
    import bpy

    plan_ref, input_ref = job["rigPreparation"], job["input"]
    plan = rig_preparation.parse(document(file_ref(root, plan_ref)), input_ref)
    reinspection = job["operation"] == "verify-rig-copy"
    candidate = file_ref(root, job["candidate"]) if reinspection else output / "prepared-rig.blend"
    require(not candidate.is_relative_to(output) if reinspection else not candidate.exists(),
            "Rig copy and verification require distinct owned outputs")
    load_actor(source, input_ref["sha256"], output, rig_copy=True)
    original = inspect_scene()["rigFingerprint"]
    require(original == plan["rigFingerprint"], "The editable source differs from the rig preparation fingerprint")
    base = {"input": input_ref, "rigPreparation": plan_ref, "blenderVersion": bpy.app.version_string, "originalFingerprint": original}
    if not reinspection:
        rig_preparation.assign(plan)
        updated = inspect_scene()["rigFingerprint"]
        require(updated != original, "Rig preparation did not change the exact binding")
        require("FINISHED" in bpy.ops.wm.save_as_mainfile(filepath=str(candidate), copy=True, compress=False),
                "Failed to save the prepared editable rig copy")
        file_ref(root, input_ref)
        file_ref(root, plan_ref)
        new_json(output / "preparation.json", {**base, "schemaVersion": "bubo-performance-blender-rig-preparation/v1",
                 "candidate": relative_ref(root, candidate), "rigFingerprint": updated})
        return

    preserved = rig_preparation.scene_signature(original)
    original_rest, _ = rig_preparation.measure(plan, prepared=False)
    load_actor(candidate, job["candidate"]["sha256"], output, rig_copy=True)
    inspection = inspect_scene()
    ignored = (plan["mesh"], plan["bone"])
    filtered = inspect_scene(ignored)["rigFingerprint"]
    require(inspection["rigFingerprint"] != original and rig_preparation.scene_signature(filtered) == preserved,
            "Rig copy changed geometry, bind transforms, or action and marker inventory outside the declared weight group")
    candidate_rest, motion = rig_preparation.measure(plan, prepared=True)
    rest_error = rig_preparation.maximum_distance(original_rest, candidate_rest)
    require(rest_error <= 0.00001, "Rig copy changed the evaluated neutral shape")
    for reference in (input_ref, plan_ref, job["candidate"]):
        file_ref(root, reference)
    inspection_file = output / "inspection.json"
    new_json(inspection_file, {**inspection, "input": job["candidate"], "blenderVersion": bpy.app.version_string})
    new_json(output / "verification.json", {**base, "schemaVersion": "bubo-performance-blender-rig-preparation-verification/v1",
             "candidate": job["candidate"], "rigFingerprint": inspection["rigFingerprint"], "inspection": relative_ref(root, inspection_file),
             "freshImport": True, "vertices": plan["vertexCount"], "preservedSceneSha256": preserved, "maxRestError": rest_error, **motion})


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
        fields(job, (*base, "curves", "authored"), ("morphGeometry", "geometrySource"))
    elif mode == "contact-qa":
        fields(job, (*base, "curves", "authored", "probes"), ("morphGeometry",))
    elif mode == "prepare-rig-copy":
        fields(job, (*base, "rigPreparation"))
    elif mode == "verify-rig-copy":
        fields(job, (*base, "rigPreparation", "candidate"))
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
    if mode in ("prepare-rig-copy", "verify-rig-copy"):
        output.mkdir(parents=True, exist_ok=True)
        run_rig_copy(job, root, source, output)
        return
    input_refs = [job["input"]]
    if mode != "inspect":
        curves = document(file_ref(root, job["curves"]))
        validate_curves(curves)
        input_refs.append(job["curves"])
    output.mkdir(parents=True, exist_ok=True)
    if mode in ("verify", "contact-qa"):
        require(source.suffix.lower() == ".glb", "Fresh performance verification requires the actual GLB")
        packet = document(file_ref(root, job["authored"]))
        input_refs.append(job["authored"])
        require(packet.get("schemaVersion") == "bubo-performance-blender-bindings/v1",
                "Performance binding packet has the wrong schema")
        plan = None
        geometry = None
        source_geometry = None
        scene_source = None
        if mode == "verify" and any(channel["target"]["kind"] == "shapeKeyWeight" for channel in curves["channels"]):
            require("morphGeometry" in job and "geometrySource" in job,
                    "Fresh shape verification requires the exact editable source and private morph geometry evidence")
            geometry = document(file_ref(root, job["morphGeometry"]))
            geometry_source = job["geometrySource"]
            require(geometry.get("source") == geometry_source and geometry.get("rigFingerprint") == curves["rigFingerprint"],
                    "Morph geometry proof is for a different editable source or rig")
            require(isinstance(geometry.get("correspondence"), str) and geometry["correspondence"],
                    "Fresh morph verification requires the retained split-vertex correspondence")
            load_actor(file_ref(root, geometry_source), geometry_source["sha256"], output)
            require(inspect_scene()["rigFingerprint"] == curves["rigFingerprint"],
                    "Fresh morph verification source differs from the calibrated rig")
            objects = current_objects()
            tracked_meshes = []
            source_geometry = morph_geometry.capture_source(objects, curves, tracked_meshes)
            scene_source = scene_geometry.capture(objects, tracked_meshes, morph_geometry)
            input_refs.extend((job["morphGeometry"], geometry_source))
        elif mode == "verify":
            require("morphGeometry" not in job and "geometrySource" not in job, "Unexpected private morph geometry input")
        contact_geometry = None
        if mode == "contact-qa":
            spec = document(file_ref(root, job["probes"]))
            plan = contact_qa.parse(spec, job["input"], curves["clock"])
            input_refs.append(job["probes"])
            if "morphGeometry" in job:
                contact_geometry = document(file_ref(root, job["morphGeometry"]))
                require(contact_geometry.get("rigFingerprint") == curves["rigFingerprint"],
                        "Contact geometry proof is for a different calibrated rig")
                input_refs.append(job["morphGeometry"])
        with TemporaryDirectory(prefix="reimport-actor-", dir=output) as temp:
            snapshot = Path(temp) / "actor.glb"
            copy_admitted(source, snapshot, job["input"]["sha256"], glb.MAX_GLB)
            gltf, binary = glb.read_glb(snapshot)
            check_packed_morph_budget(gltf, glb.animation(gltf, CLIP))
            metrics = glb.verify(gltf, binary, curves, packet)
            if geometry is not None:
                morph_geometry.require_evidence(gltf, binary, packet, geometry)
                require(geometry.get("nodeRows") == contact_qa.node_row_counts(gltf, morph_geometry.MAX_ROWS),
                        "The fresh import row layout differs from the baked geometry")
                _, source_ids = scene_geometry.check_scene(gltf, binary, scene_source, morph_geometry, geometry["correspondence"])
                activity = morph_geometry.delivered_activity(gltf, binary, packet, curves, glb, scene_geometry)
                fresh_surfaces, source_error, fresh_motion = morph_geometry.check_surface(gltf, binary, packet, source_geometry,
                                                                                          activity=activity, correspondence=source_ids)
                require(fresh_surfaces == geometry["surfaces"] and fresh_motion == geometry["animatedTargets"],
                        "Fresh source comparison differs from the baked surface or delivered animation activity")
            importer = import_actor(snapshot, gltf, binary)
            if plan is None:
                metrics["reimport"] = check_reimport(curves, gltf, binary, packet, importer)
                if geometry is not None:
                    metrics["morphGeometry"] = {**scene_geometry.check_imported(gltf, binary, packet, curves, importer, geometry,
                                                                              morph_geometry, glb),
                                                "maxSourcePositionErrorMeters": source_error}
                    observed = scene_geometry.check_native_motion(gltf, activity, CLIP, morph_geometry, importer,
                                                                  geometry["sampledMotion"])
                    metrics["morphGeometry"].update(scene_geometry.compare_native_motion(geometry.get("sampledMotion"), observed))
            else:
                source_rows = None
                if contact_geometry is not None:
                    morph_geometry.require_evidence(gltf, binary, packet, contact_geometry)
                    source_rows = contact_qa.source_rows(gltf, contact_geometry["correspondence"], morph_geometry.MAX_ROWS,
                                                         contact_geometry["nodeRows"])
                metrics = contact_qa.evaluate(gltf, importer, plan, curves["clock"], source_rows, scene_geometry.face_playback)
        report = {"freshImport": True, "glb": job["input"], "bindings": job["authored"], "curves": job["curves"],
                  "metrics": metrics, "blenderVersion": bpy.app.version_string}
        if plan is None:
            report["schemaVersion"] = "bubo-performance-blender-verification/v1"
            if geometry is not None:
                report["morphGeometry"] = job["morphGeometry"]
                report["geometrySource"] = job["geometrySource"]
            result = output / "verification.json"
        else:
            report.update(schemaVersion="bubo-performance-contact-qa/v1", probes=job["probes"], clip=CLIP,
                          clock=curves["clock"], units="meters", bodyLayer="independent-face")
            result = output / "contact-qa.json"
    else:
        load_actor(source, job["input"]["sha256"], output)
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
            shapes = shape_timelines(curves["channels"], curves["clock"], fps, identity["targets"])
            scene_inventory = admitted_scene()
            prior = {}
            body_targets = {}
            clips = [CLIP]
            if "bodyClip" in job:
                require(isinstance(job["bodyClip"], str) and job["bodyClip"] not in ("", CLIP), "Invalid prior body clip name")
                baseline = output / "body-baseline.glb"
                run_export(baseline, [job["bodyClip"]])
                base, payload = glb.read_glb(baseline)
                glb.verify_scene_clips(base, scene_inventory, [job["bodyClip"]])
                prior = {"bodyClip": job["bodyClip"], "bodyClipSha256": glb.body_signature(base, payload, job["bodyClip"])}
                for entry in glb.animation(base, job["bodyClip"])["channels"]:
                    target = entry["target"]
                    body_targets.setdefault(base["nodes"][target["node"]]["name"], set()).add(target["path"])
                clips.append(job["bodyClip"])
                del base, payload
                load_actor(source, job["input"]["sha256"], output)
            tracked_meshes = []
            objects = current_objects()
            source_geometry = morph_geometry.capture_source(objects, curves, tracked_meshes)
            scene_source = scene_geometry.capture(objects, tracked_meshes, morph_geometry) if tracked_meshes else None
            mappings = write_face_actions(curves, fps, body_targets, shapes)
            editable = output / "performance.blend"
            require("FINISHED" in bpy.ops.wm.save_as_mainfile(filepath=str(editable), copy=True),
                    "Failed to write editable performance")
            morph_geometry.tag(tracked_meshes)
            with TemporaryDirectory(prefix="export-actor-", dir=output) as temp:
                exported = Path(temp) / "native-export.glb"
                run_export(exported, clips, correspondence=bool(tracked_meshes))
                gltf, binary = glb.read_glb(exported)
            check_packed_morph_budget(gltf, glb.animation(gltf, CLIP))
            packet = {"schemaVersion": "bubo-performance-blender-bindings/v1", "rigFingerprint": identity["rigFingerprint"],
                      "clip": CLIP, "clock": curves["clock"], "durationSeconds": int(curves["clock"]["length"]) / curves["clock"]["rate"],
                      "frameRate": frame_rate, "scene": scene_inventory, "channels": bind_glb(gltf, mappings), **prior}
            metrics = glb.verify(gltf, binary, curves, packet)
            geometry_ref = {}
            if tracked_meshes:
                correspondence, source_ids = scene_geometry.check_scene(gltf, binary, scene_source, morph_geometry)
                activity = morph_geometry.delivered_activity(gltf, binary, packet, curves, glb, scene_geometry)
                surfaces, error, animated = morph_geometry.check_surface(gltf, binary, packet, source_geometry,
                                                                         activity=activity, correspondence=source_ids)
                sampled = scene_geometry.check_native_motion(gltf, activity, CLIP, morph_geometry)
                evidence = {"schemaVersion": morph_geometry.SCHEMA, "rigFingerprint": identity["rigFingerprint"],
                            "source": job["input"], "surfaces": surfaces, "animatedTargets": animated,
                            "correspondence": correspondence, "maxPositionErrorMeters": error, "sampledMotion": sampled,
                            "nodeRows": contact_qa.node_row_counts(gltf, morph_geometry.MAX_ROWS)}
                binary = morph_geometry.strip_diagnostic_attributes(gltf, binary)
                morph_geometry.require_evidence(gltf, binary, packet, evidence)
                geometry_path = output / "morph-geometry.json"
                new_json(geometry_path, evidence)
                geometry_ref["morphGeometry"] = relative_ref(root, geometry_path)
            portable = output / "performance.glb"
            glb.write_glb(portable, gltf, binary)
            bindings = output / "bindings.json"
            new_json(bindings, packet)
            report = {"schemaVersion": "bubo-performance-blender-bake/v1", "input": job["input"],
                      "rigFingerprint": identity["rigFingerprint"], "metrics": metrics,
                      "blend": relative_ref(root, editable), "glb": relative_ref(root, portable),
                      "bindings": relative_ref(root, bindings), "blenderVersion": bpy.app.version_string, **geometry_ref}
            result = output / "report.json"
    for reference in input_refs:
        file_ref(root, reference)
    new_json(result, report)


if __name__ == "__main__":
    main()
