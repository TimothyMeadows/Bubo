"""Bind one explicitly identified rigid facial insert to an existing deform bone."""

from hashlib import sha256
import json
import math
import re
import struct


def require(condition, message):
    if not condition:
        raise ValueError(message)


def parse(plan, source):
    names = ("mesh", "armature", "modifier", "bone", "mask")
    required = {*names, "schemaVersion", "source", "rigFingerprint", "vertexCount"}
    require(type(plan) is dict and set(plan) == required and plan["schemaVersion"] == "bubo-performance-rig-preparation/v1"
            and plan["source"] == source and type(plan["rigFingerprint"]) is str
            and re.fullmatch("[a-f0-9]{64}", plan["rigFingerprint"])
            and type(plan["vertexCount"]) is int and 3 <= plan["vertexCount"] <= 16_384,
            "Invalid exact bounded rig preparation plan")
    require(all(type(plan[name]) is str and plan[name] == plan[name].strip() and 0 < len(plan[name].encode("utf-8")) <= 63
                and all(not (ord(character) < 32 or 127 <= ord(character) <= 159) for character in plan[name]) for name in names)
            and plan["bone"] != plan["mask"], "Invalid existing rig object, modifier, bone or mask names")
    return plan


def binding(plan, prepared):
    import bpy

    objects = bpy.context.scene.objects
    mesh, armature = objects.get(plan["mesh"]), objects.get(plan["armature"])
    require(mesh is not None and mesh.type == "MESH" and mesh.data.users == 1 and mesh.data.shape_keys is None
            and mesh.animation_data is None and not mesh.constraints
            and (mesh.parent is None or mesh.parent == armature and mesh.parent_type == "OBJECT")
            and len(mesh.data.vertices) == plan["vertexCount"], "Rig preparation requires the declared isolated, single-user rigid mesh")
    require(not any(child.parent_type in {"VERTEX", "VERTEX_3"} for child in mesh.children),
            "Rigid insert cannot own vertex-parented attachments")
    require(armature is not None and armature.type == "ARMATURE" and armature.data.users == 1,
            "Rig preparation requires the declared single-user armature")
    bone = armature.pose.bones.get(plan["bone"])
    require(bone is not None and bone.bone.use_deform, "Rig preparation requires the declared existing deform bone")
    require(bone.bone.bbone_segments == 1, "Rigid insert requires a single-segment deform bone")
    ancestor = bone
    while ancestor is not None:
        require(not ancestor.constraints, "The declared deform bone and each of its ancestors must be unconstrained")
        ancestor = ancestor.parent
    require(not armature.constraints, "The declared armature must be unconstrained for the local motion proof")
    modifier = mesh.modifiers.get(plan["modifier"])
    require(len(mesh.modifiers) == 1 and modifier is not None and modifier.type == "ARMATURE"
            and modifier.object == armature and modifier.use_vertex_groups and not modifier.use_bone_envelopes
            and not modifier.vertex_group and modifier.show_viewport and modifier.show_render,
            "Rigid mesh must have only the declared active armature modifier using vertex groups")
    deform_names = {item.name for item in armature.data.bones if item.use_deform}
    mask = mesh.vertex_groups.get(plan["mask"])
    deform = mesh.vertex_groups.get(plan["bone"])
    require(mask is not None and mask.name not in deform_names, "Exact non-deforming authored mask is missing or conflicts with a deform bone")
    require((deform is not None) == prepared, "The declared deform binding already exists or is missing from the prepared copy")
    deform_indices = {group.index for group in mesh.vertex_groups if group.name in deform_names}
    expected = {deform.index: 1.0} if prepared else {}
    for vertex in mesh.data.vertices:
        weights = {group.group: group.weight for group in vertex.groups}
        require(weights.get(mask.index) == 1.0, "Rigid insert requires the authored mask at weight one on every vertex")
        require({index: weight for index, weight in weights.items() if index in deform_indices and weight != 0.0} == expected,
                "Rigid insert has conflicting deform weights or an incorrect prepared weight")
    return mesh, armature, bone


def assign(plan):
    mesh, _, bone = binding(plan, prepared=False)
    target = mesh.vertex_groups.new(name=bone.name)
    require(target.name == bone.name, "Blender changed the exact deform group name")
    target.add(list(range(plan["vertexCount"])), 1.0, "REPLACE")
    binding(plan, prepared=True)


def slot_identity(slot):
    return (slot.handle, slot.identifier, slot.target_id_type) if slot is not None else None


def action_inventory():
    import bpy

    actions = sorted(bpy.data.actions, key=lambda action: action.name)
    require(len(actions) <= 128, "Actor exceeds the rig preparation action inventory limit")
    total_keys = 0
    inventory = []
    for action in actions:
        require(action.layers or not action.fcurves, "Rig preparation requires explicitly slotted action curves")
        require(all(slot.target_id_type in {"OBJECT", "KEY"} for slot in action.slots),
                "Rig preparation supports animation ownership on objects and shape keys")
        layers = []
        for layer in action.layers:
            strips = []
            for strip in layer.strips:
                require(strip.type == "KEYFRAME", "Rig preparation cannot verify a non-keyframe action strip")
                bags = []
                for bag in strip.channelbags:
                    curves = []
                    for curve in bag.fcurves:
                        total_keys += len(curve.keyframe_points) + 1
                        require(total_keys <= 100_000 and not curve.modifiers and not curve.sampled_points,
                                "Rig preparation requires bounded editable action curves without modifiers")
                        group = (curve.group.name, curve.group.mute) if curve.group is not None else None
                        curves.append((curve.data_path, curve.array_index, curve.extrapolation, curve.mute, group, [
                            (list(key.co), list(key.handle_left), list(key.handle_right), key.handle_left_type,
                             key.handle_right_type, key.interpolation, key.easing, key.amplitude, key.back, key.period)
                            for key in curve.keyframe_points]))
                    bags.append((bag.slot_handle, curves))
                strips.append(bags)
            layers.append((layer.name, strips))
        inventory.append((action.name, list(action.frame_range), [slot_identity(slot) for slot in action.slots],
                          [(mark.name, mark.frame) for mark in action.pose_markers], layers))
    owners = []
    for owner in [*bpy.data.objects, *bpy.data.shape_keys]:
        state = owner.animation_data
        if state is None:
            continue
        require(not state.use_tweak_mode, "Finalize NLA tweak mode before preparing the rig copy")
        tracks = []
        for track in state.nla_tracks:
            strips = []
            for strip in track.strips:
                require(strip.type == "CLIP" and strip.action is not None and not strip.fcurves and not strip.modifiers
                        and not strip.use_animated_time and not strip.use_animated_influence,
                        "Rig preparation cannot verify this complex NLA strip")
                strips.append((strip.name, strip.action.name, slot_identity(strip.action_slot),
                               strip.frame_start, strip.frame_end, strip.action_frame_start, strip.action_frame_end,
                               strip.repeat, strip.scale, strip.blend_type, strip.extrapolation, strip.influence, strip.mute,
                               strip.use_reverse, strip.use_sync_length, strip.use_auto_blend, strip.blend_in, strip.blend_out))
            tracks.append((track.name, track.mute, track.is_solo, strips))
        owners.append((owner.bl_rna.identifier, owner.name, state.action.name if state.action else None,
                       slot_identity(state.action_slot), state.action_blend_type,
                       state.action_extrapolation, state.action_influence, state.use_nla, tracks))
    scene = bpy.context.scene
    return {"actions": inventory, "owners": sorted(owners), "timeline": [(mark.name, mark.frame) for mark in scene.timeline_markers]}


def scene_signature(rig_fingerprint):
    import bpy

    evidence = action_inventory()
    evidence["rig"] = rig_fingerprint
    evidence["rotationModes"] = [(obj.name, obj.rotation_mode, [(bone.name, bone.rotation_mode) for bone in obj.pose.bones]
                                 if obj.type == "ARMATURE" else []) for obj in sorted(bpy.data.objects, key=lambda item: item.name)]
    evidence["shapeKeyPlayback"] = [(owner.name, [(key.name, key.mute, key.vertex_group) for key in owner.key_blocks])
                                    for owner in sorted(bpy.data.shape_keys, key=lambda item: item.name)]
    evidence["pinnedShapeKeys"] = [(obj.name, obj.show_only_shape_key, obj.active_shape_key_index if obj.show_only_shape_key else None)
                                   for obj in sorted(bpy.data.objects, key=lambda item: item.name)
                                   if obj.type == "MESH" and obj.data.shape_keys is not None]
    evidence["armatureModifiers"] = [
        (obj.name, index, modifier.name, modifier.object.name if modifier.object is not None else None,
         modifier.show_viewport, modifier.show_render, modifier.show_in_editmode, modifier.show_on_cage,
         modifier.use_vertex_groups, modifier.use_bone_envelopes, modifier.use_deform_preserve_volume,
         modifier.use_multi_modifier, modifier.vertex_group, modifier.invert_vertex_group)
        for obj in sorted(bpy.context.scene.objects, key=lambda item: item.name)
        for index, modifier in enumerate(obj.modifiers) if modifier.type == "ARMATURE"
    ]
    evidence["edges"] = []
    count = 0
    for obj in sorted(bpy.context.scene.objects, key=lambda item: item.name):
        if obj.type != "MESH":
            continue
        edges = sha256()
        count += len(obj.data.edges)
        require(count <= 1_000_000, "Actor exceeds rig copy edge inventory bounds")
        for edge in obj.data.edges:
            edges.update(struct.pack("<II", *edge.vertices))
        evidence["edges"].append((obj.name, edges.hexdigest()))
    payload = json.dumps(evidence, sort_keys=True, allow_nan=False, separators=(",", ":")).encode()
    return sha256(payload).hexdigest()


def finite_points(points):
    require(all(math.isfinite(component) for point in points for component in point),
            "Rig copy evaluation produced nonfinite coordinates")
    return points


def maximum_distance(first, second):
    require(len(first) == len(second) and first, "Rig copy evaluation changed vertex count")
    distances = [math.dist(before, after) for before, after in zip(finite_points(first), finite_points(second))]
    require(all(math.isfinite(distance) for distance in distances), "Rig copy evaluation produced a nonfinite distance")
    return max(distances)


def measure(plan, prepared):
    import bpy
    from mathutils import Matrix

    mesh, armature, bone = binding(plan, prepared)
    view = bpy.context.view_layer

    def sample():
        view.update()
        obj = mesh.evaluated_get(bpy.context.evaluated_depsgraph_get())
        points = finite_points([obj.matrix_world @ vertex.co for vertex in obj.data.vertices])
        require(len(points) == plan["vertexCount"], "Evaluated insert changed vertex count")
        return points

    armature.data.pose_position = "REST"
    neutral = sample()
    if not prepared:
        return neutral, None
    if armature.animation_data is not None:
        armature.animation_data.action = None
        armature.animation_data.use_nla = False
    for joint in armature.pose.bones:
        joint.matrix_basis = Matrix.Identity(4)
    armature.data.pose_position = "POSE"
    baseline = sample()
    require(maximum_distance(neutral, baseline) <= 0.00001, "Evaluated zero-angle pose differs from the neutral insert")
    local_rest = bone.matrix.copy()
    world = armature.matrix_world.copy()
    expected_delta = Matrix.Rotation(0.25, 4, "X")
    bone.matrix_basis = expected_delta
    moved = sample()
    actual_delta = local_rest.inverted() @ bone.matrix
    require(maximum_distance(list(actual_delta), list(expected_delta)) <= 0.00001
            and maximum_distance(list(armature.matrix_world), list(world)) <= 0.00001,
            "Evaluated bone does not make the exact requested local rotation")
    expected_transform = world @ local_rest @ expected_delta @ local_rest.inverted() @ world.inverted()
    expected = [expected_transform @ point for point in baseline]
    error = maximum_distance(moved, expected)
    travel = maximum_distance(moved, baseline)
    require(error <= 0.00001 and travel >= 0.0001, "Evaluated insert does not follow the declared local bone rotation")
    return neutral, {"maxPoseError": error, "maxPoseTravel": travel}
