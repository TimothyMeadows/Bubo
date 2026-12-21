"""Version 2 morph channels for the audited motion stages."""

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


def portable_reader():
    root = Path(__file__).resolve().parent
    path = root / "performance_glb.py"
    if not path.is_file():
        path = root.parents[1] / "model-to-performance/blender/performance_glb.py"
    module = ModuleType("_bubo_motion_glb")
    source = path.read_bytes()
    inventory = root / "scripts.json"
    if inventory.is_file() and sha256(source).hexdigest() != json.loads(inventory.read_bytes())["files"].get("performance_glb.py"):
        raise ValueError("Shared audited GLB reader changed")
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
    return owners


def verify_portable(source, recipe):
    reader = portable_reader()
    document, binary = reader.read_glb(source)
    clips = [action.get("name") for action in document.get("animations", [])]
    if len(clips) != len(recipe["clips"]) or set(clips) != {clip["id"] for clip in recipe["clips"]}:
        raise ValueError("Mixed motion GLB clip inventory differs from the selected recipe")
    names = {node.get("name"): index for index, node in enumerate(document["nodes"])}
    if len(names) != len(document["nodes"]):
        raise ValueError("GLB morph owner names must be unambiguous")
    output = {}
    for clip in recipe["clips"]:
        action = reader.animation(document, clip["id"])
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
    return output
