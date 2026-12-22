"""Test-only authoring and independent array checks for a rigid lower-teeth insert."""

import argparse
import sys

import bpy


def open_actor(path):
    bpy.ops.wm.open_mainfile(filepath=path, use_scripts=False, load_ui=False)


def assign_slot_motion(probe, swap):
    state = probe.animation_data_create()
    if swap:
        original = state.action
        state.action = None
        bpy.data.actions.remove(original)
    action = bpy.data.actions.new("FixtureSlottedAction")
    if swap:
        # Consume the first handle so the first named slot inherits the second slot's old handle.
        action.slots.remove(action.slots.new(id_type="OBJECT", name="Discarded"))
    reserved = action.slots.new(id_type="OBJECT", name="ReservedSpare")
    active = action.slots.new(id_type="OBJECT", name="FixtureSlotProbe")
    state.action = action
    state.action_slot = reserved if swap else active
    for frame, offset in [(0, 0), (15, .25), (60, 0)]:
        probe.location.x = offset
        probe.keyframe_insert(data_path="location", frame=frame)
    state.action_slot = active


def add_insert():
    mesh = bpy.data.meshes.new("FixtureLowerTeethGeometry")
    mesh.from_pydata([(-.08, -.21, 1.36), (.08, -.21, 1.36), (0, -.16, 1.33)], [], [(0, 1, 2)])
    obj = bpy.data.objects.new("FixtureLowerTeeth", mesh)
    bpy.context.scene.collection.objects.link(obj)
    obj.vertex_groups.new(name="ReviewedInsert").add([0, 1, 2], 1, "REPLACE")
    modifier = obj.modifiers.new(name="ApprovedSkin", type="ARMATURE")
    modifier.object = bpy.data.objects["SmithRig"]
    guard = mesh.copy()
    guard.name = "FixtureGuardGeometry"
    equipment = bpy.data.objects.new("FixtureSkinnedGuard", guard)
    bpy.context.scene.collection.objects.link(equipment)
    equipment.vertex_groups.new(name="Jaw").add([0, 1, 2], 1, "REPLACE")
    equipment.modifiers.new(name="EquipmentSkin", type="ARMATURE").object = modifier.object
    witness = bpy.data.meshes.new("FixtureLooseEdgeGeometry")
    witness.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [(0, 1)], [])
    bpy.context.scene.collection.objects.link(bpy.data.objects.new("FixtureLooseEdge", witness))
    rotation_probe = bpy.data.objects.new("FixtureRotationProbe", None)
    bpy.context.scene.collection.objects.link(rotation_probe)
    rotation_probe.rotation_mode = "XYZ"
    for frame, angle in [(0, 0), (15, .3), (60, 0)]:
        rotation_probe.rotation_euler.y = angle
        rotation_probe.keyframe_insert(data_path="rotation_euler", frame=frame)
    slot_probe = bpy.data.objects.new("FixtureSlotProbe", None)
    bpy.context.scene.collection.objects.link(slot_probe)
    assign_slot_motion(slot_probe, swap=False)

    hammer = bpy.data.objects["Hammer"]
    hammer.rotation_mode = "XYZ"
    for frame, angle in [(0, 0), (15, .3), (60, 0)]:
        hammer.rotation_euler.y = angle
        hammer.keyframe_insert(data_path="rotation_euler", frame=frame, group="HammerRotation")
    state = hammer.animation_data
    action, slot = state.action, state.action_slot
    for curve in action.layers[0].strips[0].channelbags[0].fcurves:
        if curve.data_path == "location":
            curve.keyframe_points[1].co.x = 15
            curve.update()
    state.action = None
    track = state.nla_tracks.new()
    strip = track.strips.new("HammerPlayback", 0, action)
    strip.action_slot = slot
    keys = bpy.data.objects["SmithFace"].data.shape_keys
    blink = keys.key_blocks["BlinkLeft"]
    for frame, value in [(0, .075), (15, .55), (60, .075)]:
        blink.value = value
        keys.keyframe_insert(data_path=blink.path_from_id("value"), frame=frame)
    keys.animation_data.action.name = "FixtureBlinkPlayback"
    bpy.context.scene.frame_set(0)


def check_actor(path, prepared):
    open_actor(path)
    scene = bpy.context.scene
    obj = scene.objects["FixtureLowerTeeth"]
    skeleton = scene.objects["SmithRig"]
    hammer = scene.objects["Hammer"]
    rotation_probe = scene.objects["FixtureRotationProbe"]
    slot_probe = scene.objects["FixtureSlotProbe"]
    target = obj.vertex_groups.get("Jaw")
    assert (target is not None) == prepared
    if prepared:
        assert [target.weight(index) for index in range(3)] == [1, 1, 1]
    assert obj.modifiers["ApprovedSkin"].object == skeleton
    assert all(obj.vertex_groups["ReviewedInsert"].weight(index) == 1 for index in range(3))
    assert skeleton.animation_data.action.name == "ForgeIdle"
    assert skeleton.animation_data.action.pose_markers["HoldHammer"].frame == 60
    assert scene.timeline_markers["HoldHammer"].frame == 60
    assert hammer.animation_data.nla_tracks[0].strips[0].action.name == "UnselectedHammerMotion"
    frames, rotations, slot_positions, face_at_peak = [], [], [], None
    for frame in [0, 15, 45, 60, 120]:
        scene.frame_set(frame)
        frames.append(tuple(tuple(row) for row in hammer.matrix_world))
        rotations.append(tuple(tuple(row) for row in rotation_probe.matrix_world))
        slot_positions.append(tuple(slot_probe.matrix_world.translation))
        if frame == 15:
            face = scene.objects["SmithFace"].evaluated_get(bpy.context.evaluated_depsgraph_get())
            face_at_peak = [tuple(vertex.co) for vertex in face.data.vertices]
    assert len(set(frames)) > 1
    return [[tuple(vertex.co) for vertex in obj.data.vertices], [tuple(row) for row in obj.matrix_world],
            [tuple(row) for row in skeleton.data.bones["Jaw"].matrix_local], frames, face_at_peak, rotations, slot_positions]


def check_slots(path):
    open_actor(path)
    state = bpy.data.objects["FixtureSlotProbe"].animation_data
    action = state.action
    [bag] = [bag for layer in action.layers for strip in layer.strips for bag in strip.channelbags if bag.fcurves]
    bag_owner = next(slot for slot in action.slots if slot.handle == bag.slot_handle)
    return [(slot.identifier, slot.target_id_type) for slot in action.slots], state.action_slot.identifier, bag.slot_handle, bag_owner.identifier


parser = argparse.ArgumentParser()
parser.add_argument("stage", choices=("make", "check", "check-rotation", "check-slots", "tamper-action", "tamper-edge", "tamper-nla",
                                     "tamper-rotation", "tamper-group", "tamper-mode", "tamper-key-mute", "tamper-key-pin", "tamper-slot",
                                     "constrain-head", "parent-vertex-equipment", "segment-jaw", "mesh-driver", "armature-driver",
                                     "tamper-equipment-render", "tamper-equipment-weights"))
parser.add_argument("source")
parser.add_argument("destination")
args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
if args.stage == "check-slots":
    original, candidate = check_slots(args.source), check_slots(args.destination)
    assert original[:3] == candidate[:3] and original[3] != candidate[3], "Fixture did not rebind the same bag handle"
elif args.stage in {"check", "check-rotation"}:
    original = check_actor(args.source, False)
    candidate = check_actor(args.destination, True)
    assert original[:3] == candidate[:3], "Fixture insert geometry or bind transforms changed"
    if args.stage == "check-rotation":
        assert all(tuple(row[3] for row in left) == tuple(row[3] for row in right)
                   for left, right in zip(original[3], candidate[3])), "Rotation-only fixture also changed translation"
    assert original[3] == candidate[3], "Hammer world matrix changed"
    assert original[4] == candidate[4], "Evaluated shape-key playback changed"
    assert original[5] == candidate[5], "Rotation probe world matrix changed"
    assert original[6] == candidate[6], "Named slot playback changed"
else:
    open_actor(args.source)
    if args.stage == "make":
        add_insert()
    elif args.stage == "tamper-action":
        action = bpy.data.actions["UnselectedHammerMotion"]
        curves = action.layers[0].strips[0].channelbags[0].fcurves
        next(curve for curve in curves if curve.data_path == "location").keyframe_points[1].co.y += .125
    elif args.stage == "tamper-edge":
        mesh = bpy.data.objects["FixtureLooseEdge"].data
        coordinates = [tuple(vertex.co) for vertex in mesh.vertices]
        mesh.clear_geometry()
        mesh.from_pydata(coordinates, [(0, 2)], [])
    elif args.stage == "tamper-nla":
        bpy.data.objects["Hammer"].animation_data.nla_tracks[0].strips[0].use_reverse = True
    elif args.stage == "tamper-rotation":
        action = bpy.data.actions["UnselectedHammerMotion"]
        curves = action.layers[0].strips[0].channelbags[0].fcurves
        next(curve for curve in curves if curve.data_path == "rotation_euler" and curve.array_index == 1).keyframe_points[1].co.y += .125
    elif args.stage == "tamper-group":
        action = bpy.data.actions["UnselectedHammerMotion"]
        curves = action.layers[0].strips[0].channelbags[0].fcurves
        next(curve.group for curve in curves if curve.data_path == "rotation_euler").mute = True
    elif args.stage == "tamper-mode":
        bpy.data.objects["FixtureRotationProbe"].rotation_mode = "QUATERNION"
    elif args.stage == "tamper-key-mute":
        bpy.data.objects["SmithFace"].data.shape_keys.key_blocks["BlinkLeft"].mute = True
    elif args.stage == "tamper-key-pin":
        face = bpy.data.objects["SmithFace"]
        face.active_shape_key_index = 0
        face.show_only_shape_key = True
    elif args.stage == "tamper-slot":
        assign_slot_motion(bpy.data.objects["FixtureSlotProbe"], swap=True)
        bpy.context.scene.frame_set(0)
    elif args.stage == "constrain-head":
        target = bpy.data.objects.new("DisplacedHeadTarget", None)
        bpy.context.scene.collection.objects.link(target)
        target.location.x = .25
        constraint = bpy.data.objects["SmithRig"].pose.bones["Head"].constraints.new("COPY_LOCATION")
        constraint.target = target
    elif args.stage == "parent-vertex-equipment":
        equipment = bpy.data.objects["FixtureSkinnedGuard"]
        equipment.parent = bpy.data.objects["FixtureLowerTeeth"]
        equipment.parent_type = "VERTEX_3"
        equipment.parent_vertices = (0, 1, 2)
        bpy.context.view_layer.update()
    elif args.stage == "segment-jaw":
        bpy.data.objects["SmithRig"].data.bones["Jaw"].bbone_segments = 3
    elif args.stage in {"mesh-driver", "armature-driver"}:
        obj = bpy.data.objects["FixtureSkinnedGuard" if args.stage == "mesh-driver" else "SmithRig"]
        obj.data["FixtureDriven"] = .25
        obj.data.driver_add('["FixtureDriven"]').driver.type = "SUM"
        assert obj.data.animation_data.drivers
    elif args.stage == "tamper-equipment-render":
        bpy.data.objects["FixtureSkinnedGuard"].modifiers["EquipmentSkin"].show_render = False
    elif args.stage == "tamper-equipment-weights":
        bpy.data.objects["FixtureSkinnedGuard"].modifiers["EquipmentSkin"].use_vertex_groups = False
    bpy.ops.wm.save_as_mainfile(filepath=args.destination, copy=True, compress=False)
