"""Version 2 morph channels for the audited motion stages."""

from bisect import bisect_right
from hashlib import sha256
import json
import math
from pathlib import Path
from types import ModuleType

from core import finite, read_glb, text
from morph import assign_typed_slot, shape_target

SLOTS = "hephaera_typed_slots"
REST = "hephaera_morph_rest"
PROPERTY = "shapeKeyWeight"
TRANSFORM_PATHS = {"location": "translation", "rotation_quaternion": "rotation", "scale": "scale"}


def mixed(recipe):
    return recipe.get("schemaVersion", 1) == 2


def morph_channels(clip):
    return [channel for channel in clip["channels"] if channel.get("property") == PROPERTY]


def validate_channels(recipe, clip):
    seen = set()
    for channel in clip["channels"]:
        target = channel.get("target")
        if channel.get("property") != PROPERTY:
            if isinstance(target, dict) and ("shapeKey" in target or "key" in target):
                raise ValueError("Morph identities require a version 2 shapeKeyWeight channel")
            if mixed(recipe):
                validate_transform_frames(channel.get("keyframes"), clip["startFrame"], clip["endFrame"])
            continue
        if not mixed(recipe):
            raise ValueError("Only version 2 motion recipes admit morph channels")
        if (set(channel) != {"target", "property", "keyframes", "neutral", "minimum", "maximum", "interpolation"}
                or not isinstance(target, dict) or set(target) != {"node", "key", "shapeKey"}):
            raise ValueError("Morph channels require exact mesh, Key and shape identities")
        signature = tuple(text(target[field], field) for field in ("node", "key", "shapeKey"))
        if (any(len(name) > 128 or any(ord(character) < 32 for character in name) for name in signature)
                or signature in seen or channel["interpolation"] != "LINEAR" or target["shapeKey"] == "Basis"):
            raise ValueError("Invalid, duplicate or unsupported morph binding")
        seen.add(signature)
        minimum = finite(channel["minimum"], "Morph minimum", -10, 10)
        maximum = finite(channel["maximum"], "Morph maximum", minimum, 10)
        finite(channel["neutral"], "Morph neutral", minimum, maximum)
        keys = channel["keyframes"]
        if minimum >= maximum or not isinstance(keys, list) or not 2 <= len(keys) <= 10_000:
            raise ValueError("Invalid morph range or key count")
        previous = -1
        for key in keys:
            if not isinstance(key, list) or len(key) != 2:
                raise ValueError("Morph key needs a frame and scalar weight")
            frame = finite(key[0], "Morph frame", clip["startFrame"], clip["endFrame"], True)
            if frame <= previous:
                raise ValueError("Morph frame positions must increase")
            previous = frame
            finite(key[1], "Morph weight", minimum, maximum)
        if keys[0][0] != clip["startFrame"] or keys[-1][0] != clip["endFrame"]:
            raise ValueError("Morph keys must cover both declared endpoints")


def validate_transform_frames(keys, first, last):
    if not isinstance(keys, list) or len(keys) < 2:
        raise ValueError("Version 2 transform channels require two or more keys")
    previous = first - 1
    for key in keys:
        if (not isinstance(key, list) or len(key) != 2 or type(key[0]) is not int
                or not previous < key[0] <= last):
            raise ValueError("Version 2 transform keys require strictly increasing, in-range integer frames")
        previous = key[0]
    if keys[0][0] != first or previous != last:
        raise ValueError("Version 2 transform keys must cover both declared endpoints")


def target_on(obj, channel, imported=False):
    binding = channel["target"]
    owner, target, path = shape_target(obj, binding["shapeKey"])
    if ((not imported and owner.name != binding["key"]) or target.relative_key != owner.reference_key
            or (not imported and (target.slider_min > channel["minimum"] or target.slider_max < channel["maximum"]))):
        raise ValueError("Morph channel differs from the exact admitted Key owner, basis or range")
    return owner, target, path


def register_rest(obj, channel, imported=False):
    owner, target, _ = target_on(obj, channel, imported)
    saved = json.loads(owner.get(REST, "{}"))
    current = saved.get(target.name, target.value)
    if abs(current - channel["neutral"]) > 1e-5:
        raise ValueError("Morph neutral differs from the inspected mesh rest value")
    saved[target.name] = current
    owner[REST] = json.dumps(saved, sort_keys=True)


def rest_values(owner):
    return json.loads(owner.get(REST, "{}"))


def set_slot(owner, action, handle):
    slot = next((item for item in action.slots if item.handle == handle), None)
    expected = "KEY" if owner.bl_rna.identifier == "Key" else "OBJECT"
    if slot is None or slot.target_id_type != expected:
        raise ValueError("Motion action lost its typed owner slot")
    state = owner.animation_data_create()
    state.use_nla = False
    state.action = action
    state.action_slot = slot
    return slot


def add_slot(owner, obj, action, kind):
    bindings = json.loads(action.get(SLOTS, "[]"))
    identity = {"node": obj.name, "key": owner.name if kind == "KEY" else None}
    for binding in bindings:
        if all(binding[field] == value for field, value in identity.items()):
            return set_slot(owner, action, binding["slot"])
    slot = assign_typed_slot(owner, action, kind)
    owner.animation_data.use_nla = False
    action[SLOTS] = json.dumps([*bindings, {**identity, "slot": slot.handle}])
    return slot


def slot_owners(action, resolve):
    for binding in json.loads(action[SLOTS]):
        obj = resolve(binding["node"])
        if binding["key"] is None:
            yield obj, binding["slot"]
        else:
            owner = obj.data.shape_keys if obj.type == "MESH" else None
            if owner is None or owner.name != binding["key"]:
                raise ValueError("Motion action has a stale Key datablock binding")
            yield owner, binding["slot"]


def owner_handle(owner, action):
    state = owner.animation_data
    if not state:
        return None
    slots = {strip.action_slot.handle for track in state.nla_tracks for strip in track.strips
             if strip.action == action and strip.action_slot is not None}
    if state.action == action and state.action_slot is not None:
        slots.add(state.action_slot.handle)
    if len(slots) > 1:
        raise ValueError("Imported motion has multiple slots for one owner")
    return next(iter(slots), None)


def portable_reader(inventory_digest):
    root = Path(__file__).resolve().parent
    path = root / "performance_glb.py"
    inventory = root / "scripts.json"
    if not inventory.is_file() or inventory.is_symlink() or not path.is_file() or path.is_symlink():
        raise ValueError("Motion verification requires the staged audited GLB reader and script inventory")
    inventory_bytes = inventory.read_bytes()
    if sha256(inventory_bytes).hexdigest() != inventory_digest:
        raise ValueError("Staged motion script inventory differs from the protected digest")
    spec = json.loads(inventory_bytes)
    source = path.read_bytes()
    if spec.get("schemaVersion") != 1 or sha256(source).hexdigest() != spec.get("files", {}).get(path.name):
        raise ValueError("Shared audited GLB reader changed")
    module = ModuleType("_bubo_motion_glb")
    exec(compile(source, str(path), "exec"), vars(module))
    return module


def import_mesh_bindings(source):
    import bpy
    from io_scene_gltf2.blender.imp.blender_gltf import BlenderGlTF
    from io_scene_gltf2.io.imp.gltf2_io_gltf import glTFImporter

    read_glb(source)

    class StaticRest:
        def gather_import_animations(self, animations, options, importer):
            options.restore_first_anim = False

    properties = bpy.ops.import_scene.gltf.get_rna_type().properties
    keys = ("bone_shape_scale_factor", "disable_bone_shape", "export_import_convert_lighting_mode",
            "guess_original_bind_pose", "import_merge_material_slots", "import_pack_images",
            "import_scene_as_collection", "import_scene_extras", "import_select_created_objects",
            "import_shading", "import_unused_materials", "import_webp_texture", "loglevel", "merge_vertices")
    settings = {key: properties[key].default for key in keys}
    settings.update(bone_heuristic="BLENDER", disable_bone_shape=True, import_user_extensions=[StaticRest()])
    importer = glTFImporter(str(source), settings)
    importer.read()
    importer.checks()
    BlenderGlTF.create(importer)
    owners = {}
    for node in importer.vnodes.values():
        index = node.mesh_node_idx
        if index is not None and node.blender_object is not None:
            if index in owners or node.blender_object.type != "MESH":
                raise ValueError("Fresh GLB import has ambiguous node/mesh ownership")
            owners[index] = node.blender_object
    return importer, owners


def transform_tracks(reader, document, binary, action, clip, names, fps):
    joints = {index for skin in document.get("skins", []) for index in skin["joints"]}
    slots = {}
    for item in action["channels"]:
        binding = item["target"]
        signature = (binding["node"], binding["path"])
        if signature in slots:
            raise ValueError("GLB duplicates a motion target property")
        slots[signature] = item
    results = []
    for channel in clip["channels"]:
        prop = channel["property"]
        if prop == PROPERTY:
            continue
        target = channel["target"]
        is_bone = "bone" in target
        name = target["bone" if is_bone else "node"]
        node = names.get(name)
        binding = slots.get((node, TRANSFORM_PATHS[prop]))
        if binding is None or (node in joints) != is_bone:
            raise ValueError("Export lost the exact declared transform track: " + name + "." + prop)
        times, values, interpolation = reader.track(document, binary, action, binding)
        if prop == "rotation_quaternion" and any(abs(math.hypot(*value) - 1) > .001 for value in values):
            raise ValueError("Exported transform quaternion key must be normalized: " + name)
        duration = (clip["endFrame"] - clip["startFrame"]) / fps
        if (interpolation != "LINEAR" or not reader.matching_time(times[0], 0, fps)
                or not reader.matching_time(times[-1], duration, fps)):
            raise ValueError("Export changed the declared transform interpolation or duration: " + name + "." + prop)
        results.append((channel, node, times, values))
    return results


def transform_curves(action, owner, target, prop):
    position = owner_handle(owner, action)
    path = target.path_from_id(prop)
    found = [curve for layer in action.layers for strip in layer.strips for bag in strip.channelbags
             if bag.slot_handle == position for curve in bag.fcurves if curve.data_path == path]
    dimension = 4 if prop == "rotation_quaternion" else 3
    if sorted(curve.array_index for curve in found) != list(range(dimension)):
        raise ValueError("Motion action lost the exact declared transform F-curves: " + path)
    return sorted(found, key=lambda curve: curve.array_index)


def vector_at(times, values, time, rotation):
    if time <= times[0]:
        return values[0]
    if time >= times[-1]:
        return values[-1]
    right = bisect_right(times, time)
    left_time, right_time = times[right - 1:right + 1]
    factor = (time - left_time) / (right_time - left_time)
    left, right = values[right - 1:right + 1]
    if rotation:
        from mathutils import Quaternion
        first, second = (Quaternion((item[3], *item[:3])).normalized() for item in (left, right))
        result = first.slerp(second if first.dot(second) >= 0 else -second, factor)
        return result.x, result.y, result.z, result.w
    return tuple(a + (b - a) * factor for a, b in zip(left, right, strict=True))


def same_transform(expected, actual, rotation):
    if rotation:
        dot = abs(sum(a * b for a, b in zip(expected, actual, strict=True)))
        norm = math.hypot(*expected) * math.hypot(*actual)
        # Blender interpolates individual F-curve components. The resulting
        # quaternion may be shorter than one between unit-length encoded keys.
        return math.isfinite(norm) and norm > 1e-12 and dot / norm >= math.cos(math.radians(.25) / 2)
    return all(math.isclose(a, b, rel_tol=1e-6, abs_tol=.0001) for a, b in zip(expected, actual, strict=True))


def transform_samples(keys, rotation):
    yield from keys
    fractions = (.25, .5, .75) if rotation else (.5,)
    for left, right in zip(keys, keys[1:]):
        for fraction in fractions:
            yield left + (right - left) * fraction


def compare_export_transforms(tracks, fps):
    from mathutils import Matrix, Quaternion, Vector
    from io_scene_gltf2.blender.com.gltf2_blender_math import mathutils_to_gltf, swizzle_yup, transform
    from authoring import find_action, target_for

    axis = Matrix(((1, 0, 0, 0), (0, 0, 1, 0), (0, -1, 0, 0), (0, 0, 0, 1)))
    for clip_id, channels in tracks.items():
        action = find_action(clip_id)
        for channel, _, times, values in channels:
            prop = channel["property"]
            rotation = prop == "rotation_quaternion"
            owner, target = target_for(channel)
            curves = transform_curves(action, owner, target, prop)
            is_bone = "bone" in channel["target"]
            if is_bone:
                parent = target.parent.bone.matrix_local.inverted() if target.parent else axis
                correction = parent @ target.bone.matrix_local
            else:
                correction = owner.matrix_parent_inverse if owner.parent else Matrix.Identity(4)
            # Baked motion has been rebased to zero before the GLB export. At
            # the midpoint normalized component interpolation and slerp agree.
            # Quarter frames detect fast rotations whose timing differs elsewhere.
            samples = sorted(set(times) | {key.co.x / fps for curve in curves for key in curve.keyframe_points})
            for time in transform_samples(samples, rotation):
                raw = [curve.evaluate(time * fps) for curve in curves]
                local = transform(Quaternion(raw) if rotation else Vector(raw), prop, correction)
                expected = mathutils_to_gltf(local if is_bone else swizzle_yup(local, prop))
                if not same_transform(expected, vector_at(times, values, time, rotation), rotation):
                    raise ValueError("Export changed the sampled declared transform: " + target.name + "." + prop)


def compare_import_transforms(importer, action, tracks, fps):
    from io_scene_gltf2.blender.imp.vnode import VNode
    from mathutils import Vector

    for channel, index, times, values in tracks:
        prop = channel["property"]
        vnode = importer.vnodes[index]
        is_bone = "bone" in channel["target"]
        if (vnode.type == VNode.Bone) != is_bone:
            raise ValueError("Fresh import changed declared transform node ownership")
        if is_bone:
            owner = importer.vnodes[vnode.bone_arma].blender_object
            target = owner.pose.bones[vnode.blender_bone_name]
        else:
            owner = target = vnode.blender_object
        if owner is None:
            raise ValueError("Fresh import lost the exact declared transform node")
        curves = transform_curves(action, owner, target, prop)
        rotation = prop == "rotation_quaternion"
        for time in transform_samples(times, rotation):
            raw = vector_at(times, values, time, rotation)
            if rotation:
                expected = vnode.base_rots_to_final_rots([importer.quaternion_gltf_to_blender(raw)])[0]
                if is_bone:
                    expected = vnode.editbone_rot.conjugated() @ expected
            elif prop == "location":
                expected = vnode.base_locs_to_final_locs([importer.loc_gltf_to_blender(raw)])[0]
                parent = importer.vnodes[vnode.parent] if vnode.parent is not None else None
                if is_bone:
                    expected = vnode.editbone_rot.conjugated() @ (expected - vnode.editbone_trans)
                elif parent is not None and parent.type == VNode.Bone:
                    expected += Vector((0, -parent.bone_length, 0))
            else:
                expected = vnode.base_scales_to_final_scales([importer.scale_gltf_to_blender(raw)])[0]
            actual = [curve.evaluate(time * fps) for curve in curves]
            if not same_transform(expected, actual, rotation):
                raise ValueError("Fresh import changed the sampled declared transform: " + target.name + "." + prop)


def verify_portable(source, recipe, inventory_digest):
    reader = portable_reader(inventory_digest)
    document, binary = reader.read_glb(source)
    clips = [action.get("name") for action in document.get("animations", [])]
    if len(clips) != len(recipe["clips"]) or set(clips) != {clip["id"] for clip in recipe["clips"]}:
        raise ValueError("Mixed motion GLB clip inventory differs from the selected recipe")
    names = {node.get("name"): index for index, node in enumerate(document["nodes"])}
    if len(names) != len(document["nodes"]):
        raise ValueError("GLB morph owner names must be unambiguous")
    output = {}
    transforms = {}
    for clip in recipe["clips"]:
        action = reader.animation(document, clip["id"])
        transforms[clip["id"]] = transform_tracks(reader, document, binary, action, clip, names, recipe["fps"])
        tracks = {}
        for channel in action["channels"]:
            if channel["target"]["path"] == "weights":
                index = channel["target"]["node"]
                if index in tracks:
                    raise ValueError("GLB duplicates a morph weight track")
                tracks[index] = channel
        owners = {}
        for channel in morph_channels(clip):
            target = channel["target"]
            index = names.get(target["node"])
            if index not in tracks:
                raise ValueError("Export lost the exact declared morph track")
            owners.setdefault(index, []).append(channel)
        if set(tracks) != set(owners):
            raise ValueError("Export adds animation to an unowned morph node")
        bindings = []
        for index, channels in owners.items():
            times, values, interpolation = reader.track(document, binary, action, tracks[index])
            expected_length = (clip["endFrame"] - clip["startFrame"]) / recipe["fps"]
            rate = recipe["fps"] * 1000
            if (interpolation != "LINEAR" or not reader.matching_time(times[0], 0, rate)
                    or not reader.matching_time(times[-1], expected_length, rate)):
                raise ValueError("Export changed the motion weight interpolation or duration")
            mesh_index = document["nodes"][index]["mesh"]
            mesh = document["meshes"][mesh_index]
            targets = mesh.get("extras", {}).get("targetNames", [])
            rows = []
            for channel in channels:
                target = channel["target"]
                if targets.count(target["shapeKey"]) != 1:
                    raise ValueError("Export changed the named morph target inventory")
                target_index = targets.index(target["shapeKey"])
                neutral = document["nodes"][index].get("weights", mesh.get("weights", [0] * len(targets)))
                if len(neutral) != len(targets) or abs(neutral[target_index] - channel["neutral"]) > .001:
                    raise ValueError("GLB lost the declared morph neutral")
                rows.extend({**target, "id": target["shapeKey"], "name": target["shapeKey"], "node": index,
                             "sourceNode": target["node"], "mesh": mesh_index, "primitive": primitive,
                             "targetIndex": target_index, "neutral": channel["neutral"],
                             "minimum": channel["minimum"], "maximum": channel["maximum"]}
                            for primitive in range(len(mesh["primitives"])))
                keys = [{"tick": str((frame - clip["startFrame"]) * 1000), "value": weight} for frame, weight in channel["keyframes"]]
                reader.compare_keyframes(times, [item[0] for item in values[target_index::len(targets)]], keys, rate, .001)
            reader.verify_weight_ownership(document, rows, values, len(times))
            bindings.extend(rows)
        output[clip["id"]] = bindings
    return output, transforms
