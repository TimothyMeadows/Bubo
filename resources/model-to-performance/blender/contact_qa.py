"""Measure calibrated contact and deformation on one evaluated portable clip."""

from collections import Counter, defaultdict
import math
import re


SCHEMA = "bubo-performance-contact-probes/v1"
CLIP = "PerformanceFace"
MAX_PROBES = 32
MAX_WINDOWS = 48
MAX_TICKS = 240
MAX_OBSERVATIONS = 1024
MAX_VERTEX_EVALUATIONS = 4_000_000
MAX_SURFACE_TRIANGLES = 1024
MAX_SURFACE_PAIR_TESTS = 100_000
MAX_WINDING_TRIANGLES = 2_000_000
ID = re.compile(r"[a-z0-9][a-z0-9_.-]{0,63}")
TICK = re.compile(r"0|[1-9][0-9]{0,18}")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def fields(value, *names):
    require(isinstance(value, dict) and set(value) == set(names), "Unknown or missing contact probe fields")


def bounded_number(value, low, high):
    return type(value) in (int, float) and math.isfinite(value) and low <= value <= high


def mesh_ref(value):
    fields(value, "node", "name")
    require(type(value["node"]) is int and 0 <= value["node"] < 4096 and isinstance(value["name"], str)
            and 1 <= len(value["name"]) <= 256 and all(ord(ch) >= 32 for ch in value["name"]),
            "An exact bounded GLB node index and name are required")


def surface_point(value):
    fields(value, "mesh", "triangle", "vertices", "weights")
    mesh_ref(value["mesh"])
    indices = value["vertices"]
    weights = value["weights"]
    require(type(value["triangle"]) is int and 0 <= value["triangle"] < 200_000 and isinstance(indices, list)
            and len(indices) == 3 and all(type(i) is int and 0 <= i < 100_000 for i in indices) and len(set(indices)) == 3
            and isinstance(weights, list) and len(weights) == 3 and all(bounded_number(w, 0, 1) for w in weights)
            and abs(math.fsum(weights) - 1) <= 1e-8, "Contact points need an exact triangle and normalized barycentric weights")


def tick(value, maximum):
    require(isinstance(value, str) and TICK.fullmatch(value) and int(value) <= maximum,
            "Contact windows use exact bounded decimal sample ticks")
    return int(value)


def parse(spec, candidate, clock):
    fields(spec, "schemaVersion", "glb", "clip", "clock", "units", "probes", "windows")
    require(spec["schemaVersion"] == SCHEMA and spec["clip"] == CLIP and spec["units"] == "meters"
            and spec["glb"] == candidate and spec["clock"] == clock,
            "Contact specification must bind the exact GLB, face clip and master clock in meters")
    raw, windows = spec["probes"], spec["windows"]
    require(isinstance(raw, list) and 1 <= len(raw) <= MAX_PROBES and isinstance(windows, list)
            and 1 <= len(windows) <= MAX_WINDOWS, "Contact specification exceeds its probe or window budget")
    probes = {}
    for probe in raw:
        kind = probe.get("kind") if isinstance(probe, dict) else None
        if kind == "lip-contact":
            fields(probe, "id", "kind", "first", "second", "maximumGap")
            require(bounded_number(probe["maximumGap"], 0, 10), "Invalid maximum contact gap")
        elif kind == "deformation":
            fields(probe, "id", "kind", "first", "second", "minimumDistance", "maximumDistance")
            require(bounded_number(probe["maximumDistance"], 0, 10)
                    and bounded_number(probe["minimumDistance"], 0, probe["maximumDistance"]), "Invalid deformation distance range")
        elif kind in ("tooth-clearance", "lip-tooth-contact"):
            band = kind == "lip-tooth-contact"
            fields(probe, "id", "kind", "first", "teeth", "minimumClearance", *(("maximumGap",) if band else ()))
            mesh_ref(probe["teeth"])
            require(bounded_number(probe["minimumClearance"], -.01, 0 if band else 10),
                    "Invalid minimum signed tooth clearance")
            if band:
                require(bounded_number(probe["maximumGap"], 0, 10), "Invalid maximum lip-to-tooth contact gap")
        else:
            raise ValueError("Unknown contact probe kind")
        id_ = probe["id"]
        require(isinstance(id_, str) and ID.fullmatch(id_) and id_ not in probes, "Missing or repeated contact probe id")
        surface_point(probe["first"])
        if kind == "lip-tooth-contact":
            require(probe["first"]["mesh"]["node"] != probe["teeth"]["node"],
                    "Lip-to-tooth contact needs separate lip and tooth mesh nodes")
        if "second" in probe:
            surface_point(probe["second"])
        probes[id_] = probe
    schedule, seen, used = defaultdict(list), set(), set()
    maximum, count = int(clock["length"]), 0
    for window in windows:
        fields(window, "id", "startTick", "endTick", "stepTicks", "probes")
        id_, ids = window["id"], window["probes"]
        require(isinstance(id_, str) and ID.fullmatch(id_) and id_ not in seen and isinstance(ids, list)
                and 1 <= len(ids) <= len(probes) and all(isinstance(item, str) and item in probes for item in ids)
                and len(set(ids)) == len(ids), "Invalid contact window identity or probe selection")
        start, end, step = (tick(window[key], maximum) for key in ("startTick", "endTick", "stepTicks"))
        require(start <= end and step > 0 and (end - start) // step + 1 + bool((end - start) % step) <= MAX_TICKS,
                "Contact window exceeds its ordered sample budget")
        seen.add(id_)
        used.update(ids)
        samples = list(range(start, end + 1, step))
        if samples[-1] != end:
            samples.append(end)
        count += len(samples) * len(ids)
        require(count <= MAX_OBSERVATIONS, "Contact observation budget exceeded")
        for sample in samples:
            schedule[sample].extend((id_, probe) for probe in ids)
        require(len(schedule) <= MAX_TICKS, "Contact frame budget exceeded")
    require(used == set(probes), "Each calibrated contact probe must have a measurement window")
    return probes, schedule


def key(ref):
    return ref["node"], ref["name"]


def meshes_for(document, importer, probes):
    refs = {key(point["mesh"]) for probe in probes.values() for role in ("first", "second") if (point := probe.get(role))}
    refs.update(key(probe["teeth"]) for probe in probes.values() if "teeth" in probe)
    bound = {}
    for index, name in refs:
        require(index < len(document.get("nodes", ())) and document["nodes"][index].get("name") == name
                and "mesh" in document["nodes"][index], "A contact mesh no longer binds its exact GLB node")
        objects = [node.blender_object for node in importer.vnodes.values()
                   if node.mesh_node_idx == index and node.blender_object is not None]
        require(len(objects) == 1 and objects[0].type == "MESH", "Fresh import lost the contact mesh instance")
        bound[index, name] = objects[0]
    return bound


def evaluated_mesh(obj, depsgraph, remaining):
    evaluated = obj.evaluated_get(depsgraph)
    mesh = evaluated.to_mesh()
    try:
        count = len(mesh.vertices)
        require(0 < count <= min(100_000, remaining), "Contact mesh vertex work budget exceeded")
        mesh.calc_loop_triangles()
        require(0 < len(mesh.loop_triangles) <= 200_000, "Contact mesh triangle budget exceeded")
        points = [evaluated.matrix_world @ vertex.co for vertex in mesh.vertices]
        require(all(all(math.isfinite(v) and abs(v) <= 1_000_000 for v in point) for point in points),
                "Contact geometry has invalid evaluated coordinates")
        return points, [tuple(face.vertices) for face in mesh.loop_triangles]
    finally:
        evaluated.to_mesh_clear()


def point_for(point, meshes):
    vertices, faces = meshes[key(point["mesh"])]
    triangle = point["triangle"]
    require(triangle < len(faces) and faces[triangle] == tuple(point["vertices"]), "Contact triangle binding changed after fresh import")
    a, b, c = (vertices[index] for index in faces[triangle])
    require((b - a).cross(c - a).length_squared > 1e-24, "Contact probe triangle is degenerate")
    u, v, w = point["weights"]
    return a * u + b * v + c * w


def check_coplanar_faces(vertices, triangles, extent):
    tolerance = max(1e-9, extent * 1e-6)
    prepared = []
    for indices in triangles:
        points = tuple(vertices[index] for index in indices)
        low = tuple(min(point[axis] for point in points) for axis in range(3))
        high = tuple(max(point[axis] for point in points) for axis in range(3))
        normal = (points[1] - points[0]).cross(points[2] - points[0]).normalized()
        prepared.append((low, high, points, normal, set(indices)))
    sweep = max(range(3), key=lambda axis: max(item[1][axis] for item in prepared) - min(item[0][axis] for item in prepared))
    prepared.sort(key=lambda item: item[0][sweep])

    def overlap_2d(first, second, normal, share_vertex):
        discard = max(range(3), key=lambda axis: abs(normal[axis]))
        axes = [axis for axis in range(3) if axis != discard]
        base = first[0]

        def project(points):
            return [tuple(point[axis] - base[axis] for axis in axes) for point in points]

        a, b = project(first), project(second)
        for triangle in (a, b):
            for i, (x1, y1) in enumerate(triangle):
                x2, y2 = triangle[(i + 1) % 3]
                length = math.hypot(x2 - x1, y2 - y1)
                vx, vy = (y2 - y1) / length, (x1 - x2) / length
                left, right = [x * vx + y * vy for x, y in a], [x * vx + y * vy for x, y in b]
                depth = min(max(left), max(right)) - max(min(left), min(right))
                if depth < -tolerance or (share_vertex and depth <= tolerance):
                    return False
        return True

    tested = 0
    for i, (low, high, first, normal, keys) in enumerate(prepared):
        for j in range(i + 1, len(prepared)):
            other_low, other_high, second, other_normal, other_keys = prepared[j]
            if other_low[sweep] > high[sweep] + tolerance:
                break
            if any(low[axis] > other_high[axis] + tolerance or other_low[axis] > high[axis] + tolerance for axis in range(3)):
                continue
            shared = keys & other_keys
            if len(shared) >= 2:
                continue  # Adjacent coplanar folds are checked by the shared-edge test.
            tested += 1
            require(tested <= MAX_SURFACE_PAIR_TESTS, "Tooth surface overlap work budget exceeded")
            if abs(normal.dot(other_normal)) >= 1 - 1e-5 and all(abs(normal.dot(point - first[0])) <= tolerance for point in second):
                require(not overlap_2d(first, second, normal, bool(shared)), "Tooth surface contains overlapping coplanar faces")


def tooth_surface(vertices, triangles):
    from mathutils.bvhtree import BVHTree

    require(4 <= len(triangles) <= MAX_SURFACE_TRIANGLES, "Tooth surface triangle budget exceeded or surface is incomplete")
    edges, neighbors, links, opposite = Counter(), defaultdict(set), defaultdict(dict), {}
    for i, j, k in triangles:
        a, b, c = vertices[i], vertices[j], vertices[k]
        require((b - a).cross(c - a).length_squared > 1e-24, "Tooth surface contains degenerate geometry")
        for start, end, third in ((i, j, k), (j, k, i), (k, i, j)):
            edges[start, end] += 1
            neighbors[start].add(end)
            neighbors[end].add(start)
            opposite[start, end] = third
            links[start][end] = third
    require(all(count == 1 and edges[end, start] == 1 for (start, end), count in edges.items()),
            "Signed tooth clearance requires a closed consistently wound surface")
    for link in links.values():
        first = current = next(iter(link))
        for steps in range(1, len(link) + 1):
            current = link[current]
            if current == first:
                break
        require(steps == len(link) and current == first, "Tooth surface has a non-manifold vertex")
    pending, visited = [next(iter(neighbors))], set()
    while pending:
        index = pending.pop()
        if index not in visited:
            visited.add(index)
            pending.extend(neighbors[index] - visited)
    require(len(visited) == len(neighbors), "Select one connected tooth surface per clearance probe")
    positions = [vertices[index] for index in visited]
    require(len({tuple(vertex) for vertex in positions}) == len(positions),
            "Tooth surface contains coincident vertices")
    origin = positions[0]
    extent = max(max(vertex[axis] for vertex in positions) - min(vertex[axis] for vertex in positions) for axis in range(3))
    volume6 = math.fsum((vertices[i] - origin).dot((vertices[j] - origin).cross(vertices[k] - origin))
                        for i, j, k in triangles)
    require(abs(volume6) > max(1e-24, extent ** 3 * 1e-9), "Tooth surface must enclose a nonzero volume")

    check_coplanar_faces(vertices, triangles, extent)
    for (start, end), third in opposite.items():
        if start >= end:
            continue
        origin = vertices[start]
        edge = vertices[end] - origin
        first = edge.cross(vertices[third] - origin)
        second = edge.cross(vertices[opposite[end, start]] - origin)
        require(first.dot(second) <= 0 or first.cross(second).length > first.length * second.length * 1e-6,
                "Tooth surface contains overlapping adjacent faces")

    tree = BVHTree.FromPolygons(vertices, triangles, all_triangles=True)
    for left, right in tree.overlap(tree):
        if left >= right:
            continue
        shared = set(triangles[left]).intersection(triangles[right])
        require(shared and len(shared) < 3, "Tooth surface contains intersecting faces")
        if len(shared) == 1:
            center = next(iter(shared))

            def trimmed(face):
                origin = vertices[center]
                first, second = [vertices[index] for index in face if index != center]
                points = [origin.lerp(first, 1e-5), first, second, origin.lerp(second, 1e-5)]
                return BVHTree.FromPolygons(points, [(0, 1, 2, 3)])

            require(not trimmed(triangles[left]).overlap(trimmed(triangles[right])),
                    "Tooth surface contains intersecting faces near a shared vertex")
    return tree, vertices, triangles


def signed_clearance(point, surface):
    tree, vertices, triangles = surface
    _, _, index, gap = tree.find_nearest(point)
    require(index is not None and gap is not None and math.isfinite(gap), "Tooth surface nearest point is unavailable")
    if gap <= 1e-8:
        return 0.0

    def angle(indices):
        a, b, c = (vertices[i] - point for i in indices)
        denominator = a.length * b.length * c.length + a.dot(b) * c.length + b.dot(c) * a.length + c.dot(a) * b.length
        return 2 * math.atan2(a.dot(b.cross(c)), denominator)

    winding = abs(math.fsum(angle(triangle) for triangle in triangles))
    require(winding <= .05 or abs(winding - 4 * math.pi) <= .05,
            "Tooth point classification is ambiguous on this evaluated surface")
    return -gap if winding > 2 * math.pi else gap


def evaluate(document, importer, plan, clock):
    import bpy
    from io_scene_gltf2.blender.imp.animation import BlenderAnimation

    probes, schedule = plan
    meshes = meshes_for(document, importer, probes)
    action = bpy.data.actions.get(CLIP)
    require(action is not None, "Fresh Blender import lost the sampled face clip")
    BlenderAnimation.restore_animation(importer, CLIP)
    scene = bpy.context.scene
    fps = scene.render.fps / scene.render.fps_base
    offset = action.frame_range[0]
    require(math.isfinite(fps) and 1 <= fps <= 240 and math.isfinite(offset)
            and abs((action.frame_range[1] - offset) / fps - int(clock["length"]) / clock["rate"]) <= 1 / fps,
            "Contact sampling clock differs from the imported facial action")
    observations, remaining_vertices, remaining_winding = [], MAX_VERTEX_EVALUATIONS, MAX_WINDING_TRIANGLES
    for sample, checks in sorted(schedule.items()):
        frame = offset + sample * fps / clock["rate"]
        whole = math.floor(frame)
        scene.frame_set(whole, subframe=frame - whole)
        depsgraph = bpy.context.evaluated_depsgraph_get()
        evaluated, surfaces = {}, {}
        selected = [probes[probe] for _, probe in checks]
        used = {key(point["mesh"]) for probe in selected for role in ("first", "second") if (point := probe.get(role))}
        used.update(key(probe["teeth"]) for probe in selected if "teeth" in probe)
        for ref in sorted(used):
            evaluated[ref] = evaluated_mesh(meshes[ref], depsgraph, remaining_vertices)
            remaining_vertices -= len(evaluated[ref][0])
        for window, id_ in checks:
            probe = probes[id_]
            first = point_for(probe["first"], evaluated)
            if "teeth" in probe:
                ref = key(probe["teeth"])
                remaining_winding -= len(evaluated[ref][1])
                require(remaining_winding >= 0, "Tooth clearance geometry work budget exceeded")
                if ref not in surfaces:
                    surfaces[ref] = tooth_surface(*evaluated[ref])
                value = signed_clearance(first, surfaces[ref])
                low, high = probe["minimumClearance"], probe.get("maximumGap")
            else:
                value = (first - point_for(probe["second"], evaluated)).length
                low = probe.get("minimumDistance", 0)
                high = probe["maximumGap"] if probe["kind"] == "lip-contact" else probe["maximumDistance"]
            error = max(0, low - value, value - high if high is not None else 0)
            observations.append({"window": window, "probe": id_, "kind": probe["kind"], "tick": str(sample),
                                 "value": value, "minimum": low, "maximum": high, "error": error, "passed": error == 0})
    failures = [item for item in observations if not item["passed"]]
    return {"frames": len(schedule), "observations": observations, "failureCount": len(failures),
            "worst": max(failures, key=lambda item: item["error"], default=None), "passed": not failures}
