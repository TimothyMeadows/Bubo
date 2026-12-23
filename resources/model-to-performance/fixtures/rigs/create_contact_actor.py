"""Original diagnostic lip triangles and a closed tooth surface for native contact QA."""

import argparse
from pathlib import Path
import sys

import bpy


def mesh(name, vertices, faces):
    data = bpy.data.meshes.new(name)
    data.from_pydata(vertices, [], faces)
    data.update()
    actor = bpy.data.objects.new(name, data)
    bpy.context.scene.collection.objects.link(actor)
    return actor


def create(destination, tooth_case, labiodental=False):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.context.scene.render.fps = 30
    bpy.context.scene.render.fps_base = 1.001
    lip = [(-.012, -.010, 0), (.012, -.010, 0), (0, .017, 0)]
    mesh("UpperLip", [(x, y, .025) for x, y, _ in lip], [(0, 1, 2)])
    lower = mesh("LowerLip", lip, [(0, 1, 2)])
    lower.shape_key_add(name="Basis")
    shapes = [("Seal", .025), ("Intrude", .015)]
    if labiodental:
        shapes.append(("Labiodental", .030))
    for name, offset in shapes:
        shape = lower.shape_key_add(name=name)
        for point in shape.data:
            point.co.z += offset
    if tooth_case == "flat":
        tooth = mesh("UpperTooth", [(-.025, -.025, .030), (.025, -.025, .030), (.025, .025, .030), (-.025, .025, .030)],
                     [(0, 2, 1), (0, 1, 3), (1, 2, 3), (2, 0, 3)])
    else:
        points = [(-.025, -.025, .030), (.025, -.025, .030), (.025, .025, .030), (-.025, .025, .030),
                  (-.025, -.025, .050), (.025, -.025, .050), (.025, .025, .050), (-.025, .025, .050)]
        faces = [(0, 3, 2, 1), (4, 5, 6, 7), (0, 1, 5, 4), (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7)]
        if tooth_case == "crossing":
            points[4] = (.01, .008, .014)
        elif tooth_case == "coplanar":
            points += [(x + .013, y + .006, z) for x, y, z in points]
            left, right = (3, 0, 4, 7), (10, 9, 13, 14)
            faces = faces[:-1] + [tuple(i + 8 for i in face) for i, face in enumerate(faces) if i != 3]
            faces += [(left[i], left[(i + 1) % 4], right[(i + 1) % 4], right[i]) for i in range(4)]
        tooth = mesh("UpperTooth", points, faces)
    for face in tooth.data.polygons:
        face.use_smooth = True
    if destination.exists():
        raise ValueError("The original contact fixture needs a new path")
    destination.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=str(destination), compress=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--tooth-case", choices=("closed", "flat", "crossing", "coplanar"), default="closed")
    parser.add_argument("--labiodental", action="store_true")
    arguments = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    create(arguments.output, arguments.tooth_case, arguments.labiodental)
