"""Mutation probes for a retained test-performance-blender.py Smith fixture.

Run Blender 4.5 --background --factory-startup --disable-autoexec
--python-exit-code 1 --python tests/test-performance-morph-scene.py -- FIXTURE_DIRECTORY
"""

from copy import deepcopy
from collections import Counter
import math
from pathlib import Path
import struct
import sys
from tempfile import TemporaryDirectory


def refused(check, message):
    try:
        check()
    except ValueError as error:
        if message in str(error):
            return
        raise
    raise AssertionError("Accepted a mutated actor: " + message)


def triangle_object(name):
    import bpy

    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 1, 0)], [], [(0, 1, 2)])
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    return obj


def attachment_probe(scene, geometry):
    import bpy
    from mathutils import Matrix

    bpy.ops.wm.read_factory_settings(use_empty=True)
    parent = bpy.data.objects.new("Parent", None)
    bpy.context.scene.collection.objects.link(parent)
    parent.location.x = 65536
    child = triangle_object("Accessory")
    child.parent = parent
    child.matrix_parent_inverse = Matrix.Translation((.002, 0, 0))
    child.location.x = -.001
    bpy.context.view_layer.update()
    assert parent.matrix_world.translation.x == child.matrix_world.translation.x
    captured = scene.capture([parent, child], [], geometry)
    document = {"scenes": [{"nodes": [0]}], "nodes": [
        {"name": parent.name, "translation": [65536, 0, 0], "children": [1]},
        {"name": child.name, "mesh": 0, "translation": [.001, 0, 0]}]}
    scene.hierarchy(document, captured, geometry)
    document["nodes"][1].pop("translation")
    refused(lambda: scene.hierarchy(document, captured, geometry), "attachment changed")


def posed_triangle_probes(scene, geometry, glb):
    """Separate the facial joint clock from the morph clock on an exact three-row skin."""
    unit = 1 / 32
    zero = (0., 0., 0.)
    identity = (0., 0., 0., 1.)
    onto_y = (.5, .5, .5, .5)
    root = (0, 0, 0, 0)
    single = (1., 0., 0., 0.)
    matrix = tuple(tuple(float(i == j) for i in range(4)) for j in range(4))
    keys = [{"tick": str(tick), "value": value} for tick, value in enumerate((0., 0., 1., 0.))]

    def verify(rotations, *, cancel=False, vectors=None, second=None, third=None, rigid=None, vertical=False):
        edge = 4 * unit if vectors else unit
        basis = [zero, (0, 0, edge), (edge, 0, 0)]
        deltas = vectors or {"Wink": (0, 0, unit)}
        columns = {name: [delta, (second or {}).get(name, zero), (third or {}).get(name, zero)]
                   for name, delta in deltas.items()}
        source = {"Face": {"base": basis, "matrix": matrix if rigid is None else None,
                           "triangles": Counter([(0, 1, 2)]),
                           "targets": {name: [(x, -z, y) for x, y, z in rows] for name, rows in columns.items()},
                           "exactTargets": {name: bytes([7] * 3) for name in deltas},
                           "neutrals": dict.fromkeys(deltas, 0.)}}
        packet = {"channels": [{"node": 0, "kind": "shapeKeyWeight", "id": name.lower(), "name": name,
                                "targetIndex": index} for index, name in enumerate(deltas)]}
        curves = {"clock": {"rate": 1, "length": "3"},
                  "channels": [{"id": name.lower(), "neutral": 0., "keys": keys} for name in deltas]}
        payload = bytearray()
        views, accessors = [], []

        def add(kind, values, fmt="f"):
            offset = len(payload)
            for row in values:
                payload.extend(struct.pack("<" + fmt * len(row), *row))
            accessors.append({"componentType": 5126 if fmt == "f" else 5123, "type": kind, "count": len(values),
                              "bufferView": len(views)})
            views.append({"buffer": 0, "byteOffset": offset, "byteLength": len(payload) - offset})
            return len(accessors) - 1

        ids = [(0, 1, 0, 0), root, root] if cancel else [root, root, (1, 0, 0, 0)]
        if vectors:
            ids = [(1, 0, 0, 0)] * 3
        weights = [(.5, .5, 0., 0.), single, single] if cancel else [single] * 3
        attrs = {"POSITION": add("VEC3", [zero, (0, edge, 0), (edge, 0, 0)]),
                 geometry.MARKER: add("SCALAR", [(0,), (1,), (2,)]),
                 "JOINTS_0": add("VEC4", ids, "H"), "WEIGHTS_0": add("VEC4", weights)}
        primitive = {"attributes": attrs, "targets": [{"POSITION": add("VEC3", rows)} for rows in columns.values()]}
        skin = {"joints": [1, 2], "inverseBindMatrices": add("MAT4", [sum(matrix, ())] * 2)}
        clip = {"name": glb.CLIP,
                "channels": [{"target": {"node": 0, "path": "weights"}, "sampler": 0},
                             {"target": {"node": 2, "path": "rotation"}, "sampler": 1}],
                "samplers": [{"input": add("SCALAR", [(0,), (1,), (2,), (3,)]),
                              "output": add("SCALAR", [(row["value"],) for row in keys for _ in deltas])},
                             {"input": add("SCALAR", [(0,), (.75,), (3,)]), "output": add("VEC4", rotations)}]}
        document = {"nodes": [{"name": "Face", "mesh": 0, "skin": 0}, {"name": "Root", "children": [2]},
                              {"name": "Jaw"}], "animations": [clip], "skins": [skin],
                    "meshes": [{"extras": {"targetNames": list(deltas)}, "primitives": [primitive]}],
                    "bufferViews": views, "accessors": accessors, "buffers": [{"byteLength": len(payload)}]}
        if rigid is not None:
            del document["skins"], document["nodes"][0]["skin"], attrs["JOINTS_0"], attrs["WEIGHTS_0"]
            document["nodes"][2]["children"] = [0]
            document["nodes"][rigid]["translation"] = [0, 65536, 0] if vertical else [65536, 0, 0]
        activity = geometry.delivered_activity(document, payload, packet, curves, glb, scene)
        registry = geometry.check_surface(document, payload, packet, source, activity=activity)[2]
        assert len(activity[0]["motionWitnesses"]) == 1
        return registry

    # C reaches B before the first morph span and stays exactly coincident.
    refused(lambda: verify([identity, onto_y, onto_y]), "no resolved movement on a contributing triangle")
    assert verify([identity, identity, onto_y]) == [{"node": 0, "name": "Wink"}]
    # With the triangle open, opposing influences cancel A's Z displacement.
    for residue in (0., 2 ** -24):
        flip = (1., 0., 0., residue)
        refused(lambda: verify([identity, flip, flip], cancel=True), "no resolved movement on a contributing triangle")
    assert verify([identity] * 3, cancel=True) == [{"node": 0, "name": "Wink"}]
    # A synchronized pair can cancel while a third shape still visibly
    # moves the mesh. Only the combined pose gets a movement sample.
    diagonal = (0., 0., math.sin(math.pi / 8), math.cos(math.pi / 8))
    opposite = {"Left": (unit, 0., 0.), "Right": (-unit, 0., 0.), "Raise": (0., unit, 0.)}
    for pose in (identity, diagonal):
        rotations = [identity, pose, pose]
        for residue in (0., 2 ** -22):
            vectors = {**opposite, "Right": (-unit * (1 - residue), 0., 0.)}
            assert len(verify(rotations, vectors=vectors)) == 3
        refused(lambda: verify(rotations, vectors={k: opposite[k] for k in ("Left", "Right")}),
                "no resolved movement on a contributing triangle")
        independent = {**opposite, "Right": (0., 0., unit)}
        assert verify(rotations, vectors=independent) == [{"node": 0, "name": name} for name in independent]
        # A third shape pulls A right and B left.
        first = {**opposite, "Raise": (unit, unit, 0.)}
        second = {**opposite, "Raise": (-unit, unit, 0.)}
        assert len(verify(rotations, vectors=first, second=second)) == 3
        # Independent excursions on separate vertices must still qualify.
        split = {**first, "Right": zero}
        assert len(verify(rotations, vectors=split, second={**second, "Left": zero})) == 3
        # No pair sums to zero. Muting the first three together changes no
        # vertex at any instant, despite the fourth lane's opposing X terms.
        group = {"One": (unit, 0., 0.), "Two": (2 * unit, 0., 0.), "Three": (-3 * unit, 0., 0.)}
        first = {**group, "Raise": (unit, unit, 0.)}
        second = {**group, "Raise": (-unit, unit, 0.)}
        refused(lambda: verify(rotations, vectors=group, second=group), "no resolved movement on a contributing triangle")
        assert len(verify(rotations, vectors=first, second=second)) == 4
        independent = {**first, "Three": (0., 0., -3 * unit)}
        assert len(verify(rotations, vectors=independent)) == 4

    # The same world-precision rule applies to unskinned objects and rigid
    # attachments, including an animated ancestor rotating local Z into X.
    x = {"Wink": (1 / 1024, 0., 0.)}
    z = {"Wink": (0., 0., 1 / 1024)}
    for rigid in (0, 1, 2):
        refused(lambda: verify([identity] * 3, rigid=rigid, vectors=x), "no resolved movement on a contributing triangle")
        assert len(verify([identity] * 3, rigid=rigid, vectors=z)) == 1
    turn = [identity, onto_y, onto_y]
    refused(lambda: verify(turn, rigid=1, vectors=z), "no resolved movement on a contributing triangle")
    assert len(verify(turn, rigid=1, vectors=x)) == 1
    # The two synchronized Y components round away at world Y=65536.
    # Only the third channel moves the surface along X at either vertex.
    for y in (1 / 1024, 1 / 32):
        pair = {"Left": (unit, y, 0.), "Right": (-unit, y, 0.)}
        first = {"Left": zero, "Right": zero, "Pull": (unit, 0., 0.)}
        second = {**pair, "Pull": (unit, 0., 0.)}
        third = {**pair, "Pull": (-unit, 0., 0.)}
        case = dict(vectors=first, second=second, third=third, rigid=1, vertical=True)
        assert len(verify([identity] * 3, **case)) == 3
        if y == 1 / 1024:
            refused(lambda: verify([identity] * 3, vectors=pair, rigid=1, vertical=True),
                    "no resolved movement on a contributing triangle")


def deform_group_probe(scene, geometry, objects, doc, binary, mapping):
    """Non-deforming helpers remain in the hierarchy without direct vertex influence."""
    face = next(obj for obj in objects if obj.name == "SmithFace")
    rig = face.modifiers["Skin"].object
    index = next(i for i, node in enumerate(doc["nodes"]) if node["name"] == face.name)
    mesh = doc["nodes"][index]
    attrs = doc["meshes"][mesh["mesh"]]["primitives"][0]["attributes"]
    joints = [doc["nodes"][joint]["name"] for joint in doc["skins"][mesh["skin"]]["joints"]]
    def capture():
        return scene.capture(objects, [face.data], geometry)

    original = capture()
    _, ids = scene.check_scene(doc, binary, original, geometry, mapping)
    vertex = ids[index, 0][0]
    bone, = original[face.name]["weights"][vertex]
    rig.data.bones["Root"].use_deform = False
    rig.data.bones["HandR"].use_deform = False
    face.vertex_groups[bone].add([vertex], .5, "REPLACE")
    face.vertex_groups.new(name="HandR").add([vertex], .5, "REPLACE")
    captured = capture()
    assert captured[face.name]["weights"][vertex] == {bone: 1.}
    assert captured["HandR"]["parent"] == "Root" and captured["Head"]["parent"] == "Root"
    scene.check_scene(doc, binary, captured, geometry, mapping)
    bad = bytearray(binary)
    for field, values in (("JOINTS_0", (joints.index(bone), joints.index("HandR"))), ("WEIGHTS_0", (.5, .5))):
        accessor = doc["accessors"][attrs[field]]
        view = doc["bufferViews"][accessor["bufferView"]]
        offset = view.get("byteOffset", 0) + accessor.get("byteOffset", 0)
        fmt = {5121: "B", 5123: "H", 5126: "f"}[accessor["componentType"]]
        struct.pack_into("<2" + fmt, bad, offset, *values)
    refused(lambda: scene.check_scene(doc, bad, captured, geometry, mapping), "joint assignments changed")
    face.vertex_groups[bone].remove([vertex])
    refused(capture, "one to four nonzero joint weights")


def rigid_morph_probe(worker, work):
    """Stock Blender export of an unskinned facial mesh with a translated parent."""
    import bpy

    scene, geometry = worker.scene_geometry, worker.morph_geometry
    cases = [(rotated, distance, body, None) for rotated, body in ((False, False), (True, False), (True, True))
             for distance in (1 / 32, 1 / 1024)]
    # Native rounding hides the tiny X change on one vertex. A second vertex
    # still moves 125 mm, for all three cyclic orderings of the same face.
    cases.extend((True, 1 / 1024, False, cycle) for cycle in range(3))
    for rotated, distance, body, cycle in cases:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        anchor = bpy.data.objects.new("Anchor", None)
        bpy.context.scene.collection.objects.link(anchor)
        anchor.location.x = 65536
        face = triangle_object("RigidFace")
        face.parent = anchor
        if rotated:
            anchor.location.y = 65536
            face.rotation_euler.z = .73
            face.data.vertices[0].co.x = 158.
        first = 0
        if cycle is not None:
            vertices = [tuple(v.co) for v in face.data.vertices]
            for index, vertex in enumerate(face.data.vertices):
                vertex.co = vertices[(index + cycle) % 3]
            first, moving = -cycle % 3, (1 - cycle) % 3
        face.shape_key_add(name="Basis")
        wink = face.shape_key_add(name="Wink")
        wink.points[first].co.x += distance
        if cycle is not None:
            wink.points[moving].co.z += .125
        bpy.context.view_layer.update()
        fps = bpy.context.scene.render.fps
        target = {"kind": "shapeKeyWeight", "name": "Wink", "object": face.name}
        keys = [{"tick": str(tick), "value": value} for tick, value in enumerate((0., 1., 0.))]
        curves = {"clock": {"rate": fps, "length": "2"},
                  "channels": [{"id": "wink", "neutral": 0., "target": target, "keys": keys}]}
        objects, tracked = worker.current_objects(), []
        source = geometry.capture_source(objects, curves, tracked)
        captured = scene.capture(objects, tracked, geometry)
        mappings = worker.write_face_actions(curves, fps, {}, {face.name: ([0, 1, 2], [0., 1., 2.])})
        clips = [worker.CLIP]
        if body:
            for tick, angle in ((0, 0.), (1, .000043), (2, .000043)):
                anchor.rotation_euler.z = angle
                anchor.keyframe_insert("rotation_euler", frame=tick)
            anchor.animation_data.action.name = "TurnBody"
            clips.append("TurnBody")
            bpy.context.scene.frame_set(0)
        geometry.tag(tracked)
        with TemporaryDirectory(prefix="rigid-morph-", dir=work) as folder:
            path = Path(folder) / "rigid.glb"
            worker.run_export(path, clips, correspondence=True)
            doc, binary = worker.glb.read_glb(path)
        packet = {"channels": worker.bind_glb(doc, mappings)}
        node = packet["channels"][0]["node"]
        assert "skin" not in doc["nodes"][node]
        _, ids = scene.check_scene(doc, binary, captured, geometry)
        activity = geometry.delivered_activity(doc, binary, packet, curves, worker.glb, scene)

        def verify():
            return geometry.check_surface(doc, binary, packet, source, activity=activity, correspondence=ids)[2]

        if not rotated and distance == 1 / 1024:
            refused(verify, "no resolved movement on a contributing triangle")
            continue
        animated = verify()
        assert animated == [{"node": node, "name": "Wink"}]

        def native(importer=None):
            assert len(activity[node]["motionWitnesses"]) == 1
            ids = activity[node]["sourceRows"]
            row = ids.index(first) if importer else first
            obj = next(v.blender_object for v in importer.vnodes.values()
                       if v.mesh_node_idx == node and v.blender_object is not None) if importer else face
            samples = []
            for tick in (0., .5, 1., 1.5, 2.):
                frame = bpy.data.actions[worker.CLIP].frame_range[0] + tick
                bpy.context.scene.frame_set(int(frame), subframe=frame - int(frame))
                evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
                samples.append(tuple(evaluated.matrix_world @ evaluated.data.vertices[row].co))
            state = obj.data.shape_keys.animation_data
            saved = state.action, state.action_slot, bpy.context.scene.frame_current_final
            if body and importer:
                from mathutils import Quaternion
                # The importer can clear an action while retaining the last
                # evaluated rotation on the affected object.
                obj.parent.animation_data.action = None
                obj.parent.rotation_quaternion = Quaternion((0, 0, 1), .000043)
            if body:
                parent_state = obj.parent.animation_data.action, tuple(obj.parent.matrix_basis.to_quaternion())

            def check():
                return scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer,
                                                 editable if importer else None)

            measured = None
            if cycle is not None:
                assert len(set(samples)) == 1
                measured = check()
                sample, = measured
                assert sample["combinedDistanceMeters"] == .125
                assert sample["sourceVertex"] == ids[sample["importedVertex"]] == moving
                if importer:
                    wrong = [{**sample, "sourceVertex": first, "importedVertex": row}]
                    refused(lambda: scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer, wrong),
                            "unresolved in Blender world coordinates")
            elif distance == 1 / 1024:
                if body and not importer:
                    assert samples[0] != samples[2]
                elif not body:
                    assert len(set(samples)) == 1 and samples[0] == (65653.734375, 65641.3671875, 0.)
                refused(check, "unresolved in Blender world coordinates")
            else:
                if not body or not importer:
                    assert samples[0] != samples[2]
                measured = check()
                assert measured[0]["combinedDistanceMeters"] > 0
            assert saved == (state.action, state.action_slot, bpy.context.scene.frame_current_final)
            if body:
                assert parent_state == (obj.parent.animation_data.action, tuple(obj.parent.matrix_basis.to_quaternion()))
            return measured

        editable = native()
        clean = geometry.strip_diagnostic_attributes(doc, binary)
        with TemporaryDirectory(prefix="rigid-replay-", dir=work) as folder:
            path = Path(folder) / "clean.glb"
            worker.glb.write_glb(path, doc, clean)
            importer = worker.import_actor(path, doc, clean)
            scene.check_imported(doc, clean, packet, curves, importer, {"animatedTargets": animated}, geometry, worker.glb)
            replay = native(importer)
            if editable:
                metrics = scene.compare_native_motion(editable, replay)
                assert metrics["maxWorldSampleErrorMeters"] == 0
                altered = deepcopy(replay)
                altered[0]["start"][0] += 1 / 128
                refused(lambda: scene.compare_native_motion(editable, altered), "differs from the editable actor")
        del activity[node]["project"]
        refused(verify, "requires the delivered world pose")


def material_order_motion_probe(worker, work):
    """A stationary early adjustment must not hide a later resolved excursion."""
    import bpy

    scene, geometry = worker.scene_geometry, worker.morph_geometry
    reference = None
    for order in (("SurfaceA", "SurfaceB"), ("SurfaceB", "SurfaceA")):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        mesh = bpy.data.meshes.new("SplitFace")
        mesh.from_pydata([(158, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 2), (1, 0, 2), (0, 1, 2)],
                         [], [(0, 1, 2), (3, 4, 5)])
        face = bpy.data.objects.new(mesh.name, mesh)
        bpy.context.scene.collection.objects.link(face)
        face.location = (65536., 65536., 0.)
        face.rotation_euler.z = .73
        for name in order:
            material = bpy.data.materials.new(name)
            material.use_nodes = True
            mesh.materials.append(material)
        mesh.polygons[0].material_index = order.index("SurfaceA")
        mesh.polygons[1].material_index = order.index("SurfaceB")
        face.shape_key_add(name="Basis")
        wink = face.shape_key_add(name="Wink")
        for row in (0, 3):
            wink.points[row].co.x += 1 / 32
        bpy.context.view_layer.update()
        fps = bpy.context.scene.render.fps
        target = {"kind": "shapeKeyWeight", "name": "Wink", "object": face.name}
        keys = [{"tick": str(i), "value": value} for i, value in enumerate((0., 1 / 32, 1., 0.))]
        curves = {"clock": {"rate": fps, "length": "3"},
                  "channels": [{"id": "wink", "neutral": 0., "target": target, "keys": keys}]}
        objects, tracked = worker.current_objects(), []
        source = geometry.capture_source(objects, curves, tracked)
        captured = scene.capture(objects, tracked, geometry)
        mapping = worker.write_face_actions(curves, fps, {}, {face.name: ([0, 1, 2, 3], [0., 1., 2., 3.])})
        geometry.tag(tracked)
        with TemporaryDirectory(prefix="ordered-morph-", dir=work) as folder:
            path = Path(folder) / "split.glb"
            worker.run_export(path, [worker.CLIP], correspondence=True)
            doc, binary = worker.glb.read_glb(path)
        packet = {"channels": worker.bind_glb(doc, mapping)}
        node = packet["channels"][0]["node"]
        primitives = doc["meshes"][doc["nodes"][node]["mesh"]]["primitives"]
        assert tuple(doc["materials"][p["material"]]["name"] for p in primitives) == order
        _, ids = scene.check_scene(doc, binary, captured, geometry)
        activity = geometry.delivered_activity(doc, binary, packet, curves, worker.glb, scene)
        animated = geometry.check_surface(doc, binary, packet, source, activity=activity, correspondence=ids)[2]
        tracks = activity[node]
        assert tracks["motionWitnesses"][0]["halfKeyIndices"] == [0, 2]

        def trace(obj, importer=None):
            rows = [tracks["sourceRows"].index(row) if importer else row for row in range(6)]
            result = []
            with scene.face_playback(doc, worker.CLIP, [obj], importer) as action:
                for tick in range(7):
                    frame = (action.frame_range[0] if importer else 0.) + tick * .5
                    bpy.context.scene.frame_set(int(frame), subframe=frame - int(frame))
                    current = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
                    result.append([tuple(current.matrix_world @ current.data.vertices[i].co) for i in rows])
            return result

        full = trace(face)
        assert full[0] == full[1] == full[2] and full[2] != full[4]
        assert reference is None or reference == full
        reference = full
        editable = scene.check_native_motion(doc, activity, worker.CLIP, geometry)
        sample, = editable
        assert sample["halfKeyIndices"] == [2, 4] and .033 < sample["combinedDistanceMeters"] < .034
        clean = geometry.strip_diagnostic_attributes(doc, binary)
        with TemporaryDirectory(prefix="ordered-replay-", dir=work) as folder:
            path = Path(folder) / "split.glb"
            worker.glb.write_glb(path, doc, clean)
            importer = worker.import_actor(path, doc, clean)
            scene.check_imported(doc, clean, packet, curves, importer, {"animatedTargets": animated}, geometry, worker.glb)
            obj = next(v.blender_object for v in importer.vnodes.values()
                       if v.mesh_node_idx == node and v.blender_object is not None)
            assert trace(obj, importer) == full
            observed = scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer, editable)
            assert scene.compare_native_motion(editable, observed)["maxWorldSampleErrorMeters"] == 0
            wrong = [{**sample, "halfKeyIndices": [0, 2]}]
            refused(lambda: scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer, wrong),
                    "unresolved in Blender world coordinates")


def combined_morph_probes(worker, work):
    """Observe actual motion separately from the registry of authored weight channels."""
    import bpy

    scene, geometry = worker.scene_geometry, worker.morph_geometry
    pair = {"Left": (1 / 32, 0., 2 ** -26), "Right": (-1 / 32, 0., 2 ** -26)}
    cases = [("delta", {"Raise": (0., 0., 1 / 8)}), ("mirror", {"Raise": (0., 0., 1 / 8)}),
             ("corrective", {"Raise": (0., 0., 1 / 32), "Tuck": (1 / 256, 0., -1 / 128)}),
             ("combined", {**pair, "Pull": (1 / 64, 0., 1 / 32)}), ("fixed", pair)]
    for case, targets in cases:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        face = triangle_object("CoupledFace")
        face.location.z = 1.
        face.shape_key_add(name="Basis")
        fps = bpy.context.scene.render.fps
        curves = {"clock": {"rate": fps, "length": "2"}, "channels": []}
        for name, delta in targets.items():
            key = face.shape_key_add(name=name, from_mix=False)
            key.points[0].co = delta
            curves["channels"].append({"id": name.lower(), "neutral": 0.,
                                       "target": {"kind": "shapeKeyWeight", "object": face.name, "name": name},
                                       "keys": [{"tick": str(i), "value": v} for i, v in enumerate((0., 1., 0.))]})
        clips = [worker.CLIP]
        if case in ("delta", "mirror"):
            parent = bpy.data.objects.new("Parent", None)
            bpy.context.scene.collection.objects.link(parent)
            face.parent = parent
            field = "scale" if case == "mirror" else "delta_location"
            body_values = (-1., -1.25, -1.) if case == "mirror" else (.25, .375, .25)
            for tick, value in enumerate(body_values):
                getattr(parent, field).x = value
                parent.keyframe_insert(field, index=0, frame=tick)
            parent.animation_data.action.name = "BodyDelta"
            clips.append("BodyDelta")
            bpy.context.scene.frame_set(0)
            with TemporaryDirectory(prefix="body-delta-", dir=work) as folder:
                path = Path(folder) / "baseline.glb"
                worker.run_export(path, ["BodyDelta"])
                baseline = worker.glb.body_signature(*worker.glb.read_glb(path), "BodyDelta")
        bpy.context.view_layer.update()
        objects, tracked = worker.current_objects(), []
        source = geometry.capture_source(objects, curves, tracked)
        captured = scene.capture(objects, tracked, geometry)
        mappings = worker.write_face_actions(curves, fps, {}, {face.name: ([0, 1, 2], [0., 1., 2.])})
        geometry.tag(tracked)
        with TemporaryDirectory(prefix="combined-", dir=work) as folder:
            path = Path(folder) / "raw.glb"
            worker.run_export(path, clips, correspondence=True)
            doc, binary = worker.glb.read_glb(path)
        if case in ("delta", "mirror"):
            assert worker.glb.body_signature(doc, binary, "BodyDelta") == baseline
            rest = next(n for n in doc["nodes"] if n["name"] == "Parent")
            if case == "mirror":
                assert rest["scale"] == [-1., -1., -1.] and abs(rest["rotation"][0]) == 1.
            else:
                assert rest["translation"][0] == .25
        packet = {"channels": worker.bind_glb(doc, mappings)}
        node = packet["channels"][0]["node"]
        _, ids = scene.check_scene(doc, binary, captured, geometry)
        activity = geometry.delivered_activity(doc, binary, packet, curves, worker.glb, scene)
        tracks = activity[node]
        for binding in packet["channels"]:
            values = [row[binding["targetIndex"]] for row in tracks["weights"]]
            channel = next(c for c in curves["channels"] if c["id"] == binding["id"])
            worker.glb.verify_authored_weight_spans(tracks["times"], values, channel["keys"], fps)

        def verify():
            return geometry.check_surface(doc, binary, packet, source, activity=activity, correspondence=ids)[2]

        if case == "fixed":
            refused(verify, "no resolved movement on a contributing triangle")
            continue
        animated = verify()
        assert {row["name"] for row in animated} == targets.keys()

        def native(importer=None):
            obj = next(v.blender_object for v in importer.vnodes.values()
                       if v.mesh_node_idx == node and v.blender_object is not None) if importer else face
            if case in ("delta", "mirror") and not importer:
                bpy.context.scene.frame_set(1)
                assert parent.location.x == 0. and getattr(parent, field).x == body_values[1]
                saved = parent.rotation_mode, tuple(parent.rotation_euler), tuple(parent.scale)
            observed = scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer,
                                                 editable if importer else None)
            sample, = observed
            assert "selection" not in sample and sample["comparison"] == "transition"
            if case in ("delta", "mirror"):
                assert sample["end"] == [.25 if case == "delta" else 0., 0., 1.125]
                assert sample["combinedDistanceMeters"] == .125
                if not importer:
                    assert parent.location.x == 0. and getattr(parent, field).x == body_values[1]
                    assert saved == (parent.rotation_mode, tuple(parent.rotation_euler), tuple(parent.scale))
                    assert parent.animation_data.action.name == "BodyDelta"
                return observed

            def replay():
                rows = []
                for tick in (0., .5, 1., 1.5, 2.):
                    frame = bpy.data.actions[worker.CLIP].frame_range[0] + tick
                    bpy.context.scene.frame_set(int(frame), subframe=frame - int(frame))
                    current = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
                    rows.append([tuple(current.matrix_world @ v.co) for v in current.data.vertices])
                return rows

            with scene.face_playback(doc, worker.CLIP, [obj], importer):
                full = replay()
                for name in (pair if case == "combined" else ("Tuck",)):
                    obj.data.shape_keys.key_blocks[name].mute = True
                reduced = replay()
            if case == "combined":
                assert full == reduced and sample["end"] == [1 / 64, 0., 1.03125]
            else:
                row = sample["importedVertex" if importer else "sourceVertex"]
                assert full[2][row] == (1 / 256, 0., 1 + 3 / 128)
                assert reduced[2][row] == (0., 0., 1 + 1 / 32)
            return observed

        editable = native()
        clean = geometry.strip_diagnostic_attributes(doc, binary)
        with TemporaryDirectory(prefix="combined-replay-", dir=work) as folder:
            path = Path(folder) / "clean.glb"
            worker.glb.write_glb(path, doc, clean)
            importer = worker.import_actor(path, doc, clean)
            scene.check_imported(doc, clean, packet, curves, importer, {"animatedTargets": animated}, geometry, worker.glb)
            metrics = scene.compare_native_motion(editable, native(importer))
            assert metrics["maxWorldSampleErrorMeters"] == 0


def material_probes(worker, work):
    import bpy

    scene, geometry = worker.scene_geometry, worker.morph_geometry
    bpy.ops.wm.read_factory_settings(use_empty=True)
    cases = [("Opaque", 1., None), ("Blend", .65, None),
             ("Rounded", .71, "ROUND"), ("Clipped", .85, "GREATER_THAN")]
    for index, (name, alpha, operation) in enumerate(cases):
        obj = triangle_object(name)
        obj.location.x = index
        material = bpy.data.materials.new(name)
        material.use_nodes = True
        obj.data.materials.append(material)
        tree = material.node_tree
        shader = tree.get_output_node("ALL").inputs["Surface"].links[0].from_node
        if name == "Opaque":
            shader.inputs["Base Color"].default_value = (1, 1, 1, 1)
        if operation:
            clip = tree.nodes.new("ShaderNodeMath")
            clip.operation = operation
            clip.inputs[0].default_value = alpha
            clip.inputs[1].default_value = .625
            tree.links.new(clip.outputs[0], shader.inputs["Alpha"])
        else:
            shader.inputs["Alpha"].default_value = alpha
    bpy.context.view_layer.update()
    meshes = []
    captured = scene.capture(worker.current_objects(), meshes, geometry)
    geometry.tag(meshes)
    with TemporaryDirectory(prefix="material-test-", dir=work) as folder:
        path = Path(folder) / "materials.glb"
        worker.run_export(path, [], correspondence=True)
        doc, binary = worker.glb.read_glb(path)
    mapping, _ = scene.check_scene(doc, binary, captured, geometry)
    clean = geometry.strip_diagnostic_attributes(doc, binary)

    def verify(document=doc, payload=clean):
        scene.check_scene(document, payload, captured, geometry, mapping)

    verify()
    uninstanced = deepcopy(doc)
    uninstanced["meshes"].append(deepcopy(uninstanced["meshes"][0]))
    refused(lambda: verify(uninstanced), "uninstanced mesh")
    tinted = deepcopy(doc)
    white = next(node for node in tinted["nodes"] if node["name"] == "Opaque")
    attrs = tinted["meshes"][white["mesh"]]["primitives"][0]["attributes"]
    count = tinted["accessors"][attrs["POSITION"]]["count"]
    black = bytes(12 * count)
    attrs["COLOR_0"] = len(tinted["accessors"])
    tinted["accessors"].append({"bufferView": len(tinted["bufferViews"]), "componentType": 5126,
                                "count": count, "type": "VEC3"})
    tinted["bufferViews"].append({"buffer": 0, "byteOffset": len(clean), "byteLength": len(black)})
    tinted["buffers"][0]["byteLength"] = len(clean) + len(black)
    refused(lambda: verify(tinted, clean + black), "vertex colour stream")
    for name, mode in (("Opaque", "OPAQUE"), ("Blend", "BLEND"), ("Rounded", "MASK"), ("Clipped", "MASK")):
        changed = deepcopy(doc)
        slot = next(item for item in changed["materials"] if item["name"] == name)
        assert slot.get("alphaMode", "OPAQUE") == mode
        slot["pbrMetallicRoughness"].setdefault("baseColorFactor", [1, 1, 1, 1])[3] = .125
        refused(lambda: verify(changed), "opacity changed")
    changed = deepcopy(doc)
    next(m for m in changed["materials"] if m["name"] == "Clipped")["alphaCutoff"] = .95
    refused(lambda: verify(changed), "opacity changed")
    # Every triangle in this fixture has exactly three independent vertices.
    # Reusing one index leaves a declared position row entirely unchecked.
    primitive = doc["meshes"][0]["primitives"][0]
    accessor = doc["accessors"][primitive["indices"]]
    view = doc["bufferViews"][accessor["bufferView"]]
    offset = view.get("byteOffset", 0) + accessor.get("byteOffset", 0)
    width = {5121: 1, 5123: 2, 5125: 4}[accessor["componentType"]]
    orphaned = bytearray(clean)
    orphaned[offset:offset + width] = clean[offset + width:offset + 2 * width]
    refused(lambda: verify(payload=orphaned), "unused exported POSITION")
    material = bpy.data.materials["Blend"]
    tree = material.node_tree
    shader = tree.get_output_node("ALL").inputs["Surface"].links[0].from_node
    tree.links.new(tree.nodes.new("ShaderNodeTexImage").outputs["Alpha"], shader.inputs["Alpha"])
    refused(lambda: scene.source_material(material), "Graph-dependent actor opacity")


def main(work):
    root = Path(__file__).resolve().parents[1]
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(root / "resources/model-to-performance/blender"))
    import performance as worker

    geometry, scene, glb = worker.morph_geometry, worker.scene_geometry, worker.glb
    baked = work / "bake"
    evidence = worker.document(baked / "morph-geometry.json")
    actor = worker.file_ref(work, evidence["source"])
    curves = worker.document(work / "curves.json")
    bindings = worker.document(baked / "bindings.json")
    path = baked / "performance.glb"
    doc, binary = glb.read_glb(path)
    worker.load_actor(actor, evidence["source"]["sha256"], work)
    objects = worker.current_objects()
    tracked = []
    source = geometry.capture_source(objects, curves, tracked)
    original = scene.capture(objects, tracked, geometry)
    activity = geometry.delivered_activity(doc, binary, bindings, curves, glb, scene)

    def verify(document=doc, payload=binary, mapping=evidence["correspondence"]):
        _, ids = scene.check_scene(document, payload, original, geometry, mapping)
        geometry.check_surface(document, payload, bindings, source, activity=activity, correspondence=ids)

    def node(document, name):
        return next(n for n in document["nodes"] if n["name"] == name)

    def primitives(document, name):
        return document["meshes"][node(document, name)["mesh"]]["primitives"]

    def replace(index, value, fmt="f"):
        accessor = doc["accessors"][index]
        if "sparse" in accessor:
            accessor = accessor["sparse"]["values"]
        view = doc["bufferViews"][accessor["bufferView"]]
        offset = view.get("byteOffset", 0) + accessor.get("byteOffset", 0)
        changed = bytearray(binary)
        struct.pack_into("<" + fmt, changed, offset, value)
        assert changed != binary
        return changed

    verify()
    swapped = deepcopy(doc)
    left, right = primitives(swapped, "SmithFace")
    left["material"], right["material"] = right["material"], left["material"]
    refused(lambda: verify(swapped), "assigned material")
    invisible = deepcopy(doc)
    material = invisible["materials"][primitives(invisible, "Eyelash")[0]["material"]]
    material.update(alphaMode="MASK", alphaCutoff=.5)
    refused(lambda: verify(invisible), "opacity changed")
    material["pbrMetallicRoughness"]["baseColorFactor"][3] = 0
    refused(lambda: verify(invisible), "opacity changed")
    material.pop("alphaMode")
    material.pop("alphaCutoff")
    refused(lambda: verify(invisible), "opacity changed")
    material["pbrMetallicRoughness"]["baseColorFactor"][3] = 1
    material["doubleSided"] = False
    refused(lambda: verify(invisible), "sidedness changed")
    material["doubleSided"] = True
    material["pbrMetallicRoughness"]["baseColorFactor"][1] = .9
    refused(lambda: verify(invisible), "base colour changed")
    modifier = next(obj for obj in objects if obj.name == "SmithFace").modifiers["Skin"]
    modifier.use_deform_preserve_volume = True
    try:
        refused(lambda: scene.capture(objects, [], geometry), "Preserve Volume")
    finally:
        modifier.use_deform_preserve_volume = False
    missing = deepcopy(doc)
    missing["nodes"].remove(node(missing, "Eyelash"))
    refused(lambda: verify(missing), "lost or renamed")
    mirrored = deepcopy(doc)
    node(mirrored, "Eyelash")["scale"][0] *= -1
    refused(lambda: verify(mirrored), "rest placement changed")
    moved = deepcopy(doc)
    node(moved, "SmithFace")["translation"] = [.125, 0, 0]
    refused(lambda: verify(moved), "extra node transform")
    rigid = primitives(doc, "UpperTeeth")[0]["attributes"]
    refused(lambda: verify(payload=replace(rigid["POSITION"], .3125)), "accessory positions")
    lash = primitives(doc, "Eyelash")[0]["attributes"]
    refused(lambda: verify(payload=replace(lash["POSITION"], .3125)), "basis positions")
    lash_target = primitives(doc, "Eyelash")[0]["targets"][0]["POSITION"]
    refused(lambda: verify(payload=replace(lash_target, .3125)), "morph deltas")
    skin = doc["skins"][node(doc, "SmithFace")["skin"]]
    refused(lambda: verify(payload=replace(skin["inverseBindMatrices"], .5)), "inverse bind")
    attrs = primitives(doc, "SmithFace")[0]["attributes"]
    joint_type = doc["accessors"][attrs["JOINTS_0"]]["componentType"]
    refused(lambda: verify(payload=replace(attrs["JOINTS_0"], 0, {5121: "B", 5123: "H"}[joint_type])),
            "joint assignments changed")
    refused(lambda: verify(payload=replace(attrs["WEIGHTS_0"], .5)), "skin weights")
    refused(lambda: verify(mapping=evidence["correspondence"][:-4]), "split-vertex correspondence")
    deform_group_probe(scene, geometry, objects, doc, binary, evidence["correspondence"])

    importer = worker.import_actor(path, doc, binary)

    def reimport(proof=evidence):
        return scene.check_imported(doc, binary, bindings, curves, importer, proof, geometry, glb)

    result = reimport()
    assert result["animatedTargets"] == 3 and result["importedPositionRows"] > 0
    refused(lambda: reimport({**evidence, "animatedTargets": []}), "activity differs")
    face = doc["nodes"].index(node(doc, "SmithFace"))
    owner = worker.imported_mesh_owner(importer, face, doc["nodes"][face]["mesh"])
    key = owner.key_blocks["BlinkLeft"]
    scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer)
    key.mute = True
    try:
        refused(lambda: scene.check_native_motion(doc, activity, worker.CLIP, geometry, importer),
                "muted animated shape")
    finally:
        key.mute = False
    point, basis = next((p, b) for p, b in zip(key.points, owner.reference_key.points, strict=True) if p.co != b.co)
    point.co = 2 * basis.co - point.co
    refused(reimport, "Fresh imported coordinates differ")
    posed_triangle_probes(scene, geometry, glb)
    attachment_probe(scene, geometry)
    rigid_morph_probe(worker, work)
    material_order_motion_probe(worker, work)
    combined_morph_probes(worker, work)
    material_probes(worker, work)
    print("PASS: native scene, skin, accessory, activity and independent imported-coordinate mutation probes.", flush=True)


if __name__ == "__main__":
    main(Path(sys.argv[sys.argv.index("--") + 1]).resolve(strict=True))
