"""Original asymmetric diagnostic character for actual facial round-trip tests."""

import argparse
from pathlib import Path
import sys

import bpy


def color(name, rgba):
    material = bpy.data.materials.new(name)
    material.diffuse_color = (*rgba, 1)
    return material


def rigid_part(name, location, size, material, rig, bone):
    bpy.ops.mesh.primitive_uv_sphere_add(segments=16, ring_count=8, location=location)
    obj = bpy.context.object
    obj.name = name
    obj.scale = size
    obj.data.materials.append(material)
    bpy.context.view_layer.update()
    world = obj.matrix_world.copy()
    obj.parent = rig
    obj.parent_type = "BONE"
    obj.parent_bone = bone
    obj.matrix_world = world
    return obj


def create(path, material_library=None, inactive_body=False, body_morph=False, wide_morphs=False):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.fps = 30
    scene.render.fps_base = 1.001
    scene.frame_start = 0
    scene.frame_end = 120
    rig = bpy.data.objects.new("SmithRig", bpy.data.armatures.new("SmithSkeleton"))
    scene.collection.objects.link(rig)
    bpy.context.view_layer.objects.active = rig
    rig.select_set(True)
    bpy.ops.object.mode_set(mode="EDIT")
    for name, head, tail, parent in (
        ("Root", (0, 0, 0), (0, 0, .6), None),
        ("Head", (0, 0, 1.15), (0, 0, 1.7), "Root"),
        ("Jaw", (0, -.04, 1.4), (0, -.18, 1.29), "Head"),
        ("HandR", (-.6, 0, .85), (-.8, 0, .85), "Root"),
    ):
        bone = rig.data.edit_bones.new(name)
        bone.head, bone.tail = head, tail
        if parent:
            bone.parent = rig.data.edit_bones[parent]
    bpy.ops.object.mode_set(mode="OBJECT")
    skin = color("Skin", (.57, .24, .13))
    asym = color("Left cheek", (.72, .32, .18))
    enamel = color("Teeth", (.85, .82, .68))
    iris = color("Iris", (.06, .23, .31))
    metal = color("Hammer", (.27, .34, .41))
    bpy.ops.mesh.primitive_uv_sphere_add(segments=16, ring_count=12, location=(0, 0, 1.5))
    face = bpy.context.object
    face.name = "SmithFace"
    for vertex in face.data.vertices:
        vertex.co.x *= .29
        vertex.co.y *= .23
        vertex.co.z *= .36
    face.data.materials.append(skin)
    face.data.materials.append(asym)
    for polygon in face.data.polygons:
        if polygon.center.x > 0:
            polygon.material_index = 1
    head = face.vertex_groups.new(name="Head")
    jaw = face.vertex_groups.new(name="Jaw")
    for vertex in face.data.vertices:
        group = jaw if vertex.co.z < -.12 else head
        group.add([vertex.index], 1, "REPLACE")
    modifier = face.modifiers.new("Skin", "ARMATURE")
    modifier.object = rig
    bpy.context.view_layer.update()
    world = face.matrix_world.copy()
    face.parent = rig
    face.matrix_world = world
    face.shape_key_add(name="Basis")
    for name in ("BlinkLeft", "BlinkRight", "LipSeal", "Pucker", "Funnel", "CheekRaise",
                 "CornerLeft", "CornerRight", "Brow", "Tongue"):
        key = face.shape_key_add(name=name)
        key.value = 0
        for vertex in face.data.vertices:
            x, y, z = vertex.co
            if y >= -.1:
                continue
            if name == "BlinkLeft" and x > 0 and .05 < z < .23:
                key.data[vertex.index].co.z -= .065
            elif name == "BlinkRight" and x < 0 and .04 < z < .22:
                key.data[vertex.index].co.z -= .04
            elif name == "LipSeal" and -.18 < z < -.06:
                key.data[vertex.index].co.z = -.115
            elif name == "Pucker" and -.19 < z < -.065:
                key.data[vertex.index].co.x *= .72
                key.data[vertex.index].co.y -= .018
            elif name == "Funnel" and -.19 < z < -.065:
                key.data[vertex.index].co.z += (z + .115) * .45
            elif name == "CheekRaise" and abs(x) > .16 and -.13 < z < .12:
                key.data[vertex.index].co.z += .025
            elif name == "CornerLeft" and x > .12 and -.18 < z < -.065:
                key.data[vertex.index].co.z += .035
            elif name == "CornerRight" and x < -.12 and -.18 < z < -.065:
                key.data[vertex.index].co.z += .025
            elif name == "Brow" and z > .17:
                key.data[vertex.index].co.z += .025
            elif name == "Tongue" and -.20 < z < -.145 and abs(x) < .11:
                key.data[vertex.index].co.y -= .012
    if wide_morphs:
        for index in range(100):
            extra = face.shape_key_add(name=f"UnboundFixture{index:03d}")
            extra.data[0].co.z += .001 * (index + 1)
        face.shape_key_add(name="MutedFixture").mute = True
    # Keep one nonzero rest value and visibly different left/right eye scales.
    face.data.shape_keys.key_blocks["BlinkLeft"].value = .075
    eyelash = rigid_part("Eyelash", (.115, -.22, 1.65), (.05, .01, .015), iris, rig, "Head")
    world = eyelash.matrix_world.copy()
    eyelash.parent_type = "OBJECT"
    eyelash.parent = face
    eyelash.matrix_world = world
    eyelash.shape_key_add(name="Basis")
    eyelash.shape_key_add(name="BlinkLeft").data[0].co.z += .01
    rigid_part("EyeLeft", (.115, -.19, 1.6), (.075, .041, .052), iris, rig, "Head")
    rigid_part("EyeRight", (-.115, -.19, 1.6), (.057, .041, .05), iris, rig, "Head")
    rigid_part("UpperTeeth", (0, -.19, 1.37), (.08, .023, .017), enamel, rig, "Head")
    rigid_part("LowerTeeth", (0, -.18, 1.32), (.08, .023, .014), enamel, rig, "Jaw")
    hammer = rigid_part("Hammer", (-.79, -.04, .83), (.18, .08, .082), metal, rig, "HandR")
    pivot = hammer.location.z
    for frame, height in [(0, pivot), (30, pivot + .1), (60, pivot)]:
        hammer.location.z = height
        hammer.keyframe_insert("location", frame=frame)
    hammer.animation_data.action.name = "UnselectedHammerMotion"
    extra = bpy.data.scenes.new("UnselectedScene")
    extra.collection.objects.link(bpy.data.objects.new("UnselectedSceneObject", None))
    hand = rig.pose.bones["HandR"]
    for frame, height in [(0, 0), (60, .045), (120, 0)]:
        hand.location.z = height
        hand.keyframe_insert("location", frame=frame)
    body = rig.animation_data.action
    body.name = "ForgeIdle"
    body.pose_markers.new("HoldHammer").frame = 60
    if body_morph:
        keys = face.data.shape_keys
        state = keys.animation_data_create()
        state.action = body
        slot = body.slots.new(id_type="KEY", name=keys.name)
        state.action_slot = slot
        left = keys.key_blocks["BlinkLeft"]
        for frame, weight in [(0, .075), (60, .4), (120, .075)]:
            left.value = weight
            keys.keyframe_insert(left.path_from_id("value"), frame=frame)
        stash = state.nla_tracks.new()
        stash.name = body.name
        stash.strips.new(body.name, 0, body).action_slot = slot
        stash.mute = True
        state.action = None
    if inactive_body:
        owner = rig.animation_data
        original_slot = owner.action_slot
        stash = owner.nla_tracks.new()
        stash.name = body.name
        stash.strips.new(body.name, 0, body).action_slot = original_slot
        stash.mute = True
        preview = bpy.data.actions.new("UnselectedJawPreview")
        owner.action = preview
        owner.action_slot = preview.slots.new(id_type="OBJECT", name=rig.name)
        jaw = rig.pose.bones["Jaw"]
        for frame, offset in [(0, 0), (30, .02), (60, 0)]:
            jaw.location.x = offset
            jaw.keyframe_insert("location", frame=frame)
    scene.timeline_markers.new("HoldHammer", frame=60)
    scene.frame_set(0)
    if material_library is not None:
        with bpy.data.libraries.load(str(material_library), link=True) as (available, linked):
            linked.materials = [available.materials[0]]
        face.data.materials[0] = linked.materials[0]
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        raise ValueError("Original rig fixture must have a new path")
    bpy.ops.wm.save_as_mainfile(filepath=str(path))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--material-library", type=Path)
    parser.add_argument("--inactive-body", action="store_true")
    parser.add_argument("--body-morph", action="store_true")
    parser.add_argument("--wide-morphs", action="store_true")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    create(args.output, args.material_library, args.inactive_body, args.body_morph, args.wide_morphs)
