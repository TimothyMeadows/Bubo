"""Original multi-primitive morph and prop fixture for native motion tests."""

from pathlib import Path
import sys

import bpy


bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
scene.render.fps = 24
root = bpy.data.objects.new("MotionRoot", None)
scene.collection.objects.link(root)
bpy.ops.mesh.primitive_cube_add()
face = bpy.context.object
face.name = "Face"
face.data.name = "FaceSurface"
face.parent = root
for name, color in (("Skin", (.5, .2, .08, 1)), ("Detail", (.1, .45, .7, 1))):
    material = bpy.data.materials.new(name)
    material.diffuse_color = color
    face.data.materials.append(material)
for polygon in face.data.polygons:
    polygon.material_index = polygon.index % 2
face.shape_key_add(name="Basis")
wink = face.shape_key_add(name="WinkLeft")
face.data.shape_keys.name = "FaceKeys"
wink.value = .125
for point in wink.data:
    if point.co.x < 0:
        point.co.z -= .3
bpy.ops.mesh.primitive_cube_add(size=.25, location=(1.5, 0, .4))
prop = bpy.context.object
prop.name = "Prop"
prop.parent = root
outputs = sys.argv[sys.argv.index("--") + 1:]
if "--skinned" in outputs:
    outputs.remove("--skinned")
    skeleton = bpy.data.armatures.new("FixtureSkeleton")
    armature = bpy.data.objects.new("FixtureRig", skeleton)
    scene.collection.objects.link(armature)
    armature.parent = root
    bpy.context.view_layer.objects.active = armature
    armature.select_set(True)
    bpy.ops.object.mode_set(mode="EDIT")
    base = skeleton.edit_bones.new("Base")
    base.head, base.tail = (0, 0, 0), (0, 0, .25)
    jaw = skeleton.edit_bones.new("Jaw")
    jaw.head, jaw.tail, jaw.parent = (0, 0, .4), (.12, .02, .55), base
    bpy.ops.object.mode_set(mode="OBJECT")
    for mesh, joint in ((face, "Jaw"), (prop, "Base")):
        group = mesh.vertex_groups.new(name=joint)
        group.add([vertex.index for vertex in mesh.data.vertices], 1, "REPLACE")
        modifier = mesh.modifiers.new("FixtureSkin", "ARMATURE")
        modifier.object = armature
bpy.ops.wm.save_as_mainfile(filepath=str(Path(outputs[0])))
if len(outputs) > 1:
    bpy.ops.export_scene.gltf(filepath=str(Path(outputs[1])), export_format="GLB", export_animations=False,
                             export_morph=True, use_active_scene=True)
