"""Measure calibrated contact and deformation on one evaluated portable clip."""

from collections import Counter, defaultdict
from base64 import b64decode
from fractions import Fraction
from hashlib import sha256
import json
import math
import re
import struct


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


def point_identity(point, vertex_identity=None, evaluated=False):
    weights = point["weights"]
    if evaluated:
        weights = struct.unpack("<3f", struct.pack("<3f", *weights))
    weights = [Fraction(weight) for weight in weights]
    total = sum(weights)
    coefficients = defaultdict(Fraction)
    for vertex, weight in zip(point["vertices"], weights, strict=True):
        if weight:
            identity = vertex_identity(vertex) if vertex_identity else vertex
            coefficients[identity] += weight / total
    return point["mesh"]["node"], frozenset(coefficients.items())


def node_row_counts(document, max_rows):
    counts = []
    total = 0
    for node_index, node in enumerate(document["nodes"]):
        if "mesh" not in node:
            continue
        mesh = document["meshes"][node["mesh"]]
        count = sum(document["accessors"][primitive["attributes"]["POSITION"]]["count"]
                    for primitive in mesh["primitives"])
        require(0 < count <= max_rows - total, "Invalid contact mesh row bounds")
        counts.append([node_index, count])
        total += count
    return counts


def source_rows(document, correspondence, max_rows, expected_counts=None):
    require(isinstance(correspondence, str) and len(correspondence) <= 4 * ((4 * max_rows + 2) // 3),
            "Invalid retained contact split-vertex correspondence")
    rows = b64decode(correspondence, validate=True)
    counts = node_row_counts(document, max_rows)
    require(expected_counts is None or counts == expected_counts, "Contact split layout differs from the verified geometry")
    offsets = {}
    offset = 0
    for node_index, count in counts:
        offsets[node_index] = offset, count
        offset += count
    require(len(rows) == 4 * offset, "Unexpected contact split-vertex inventory length")

    def source_index(node, index, imported_count):
        start, count = offsets[node]
        require(count == imported_count and index < count, "Contact import changed the verified split-vertex rows")
        return struct.unpack_from("<I", rows, 4 * (start + index))[0]

    return source_index


def validate_lip_points(probes, meshes, source_index=None):
    # A timing proof uses only vertices referenced by the bounded probe inventory.
    # Material splits and duplicate editable indices need not imply different motion.
    rows, points = {}, {}

    def coordinates(vector):
        require(all(math.isfinite(value) for value in vector), "Contact motion coordinates must be finite")
        return struct.pack("<3f", *(value if value != 0 else 0.0 for value in vector))

    def motion_row(ref, index):
        if (ref, index) in rows:
            return rows[ref, index]
        mesh = meshes[ref].data
        require(index < len(mesh.vertices), "Contact vertex is missing after fresh import")
        vertex = mesh.vertices[index]
        layers = mesh.shape_keys.key_blocks if mesh.shape_keys else ()
        require(len(layers) <= 1024 and len(vertex.groups) <= 1024, "Contact motion signature exceeds its skin or morph bound")
        skin = sorted((group.group, group.weight) for group in vertex.groups if group.weight)
        signature = sha256()
        signature.update(coordinates(vertex.co))
        signature.update(struct.pack("<II", len(layers), len(skin)))
        for layer in layers:
            signature.update(coordinates(layer.data[index].co))
        for group, weight in skin:
            require(math.isfinite(weight), "Contact skin weights must be finite")
            signature.update(struct.pack("<If", group, weight))
        rows[ref, index] = signature.hexdigest()
        return rows[ref, index]

    def motion_point(point):
        ref = key(point["mesh"])
        node, coefficients = point_identity(point, lambda index: motion_row(ref, index), evaluated=True)
        terms = sorted((row, weight.numerator, weight.denominator) for row, weight in coefficients)
        return sha256(json.dumps([node, terms], separators=(",", ":")).encode("ascii")).hexdigest()

    for probe_id, probe in probes.items():
        kind = probe["kind"]
        if kind not in ("lip-contact", "lip-tooth-contact"):
            continue
        first = probe["first"]
        endpoints = {"first": motion_point(first)}
        if kind == "lip-contact":
            second = probe["second"]
            ref = key(first["mesh"])
            if ref == key(second["mesh"]) and source_index is not None:
                def source_vertex(index):
                    return source_index(ref[0], index, len(meshes[ref].data.vertices))

                require(point_identity(first, source_vertex) != point_identity(second, source_vertex)
                        and point_identity(first, source_vertex, evaluated=True) != point_identity(second, source_vertex, evaluated=True),
                        "Lip-contact evidence requires distinct editable points across export seams")
            endpoints["second"] = motion_point(second)
            require(endpoints["first"] != endpoints["second"], "Lip-contact evidence requires separate motion across split mesh rows")
        points[probe_id] = endpoints
    return points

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
            if kind == "lip-contact":
                require(point_identity(probe["first"]) != point_identity(probe["second"])
                        and point_identity(probe["first"], evaluated=True) != point_identity(probe["second"], evaluated=True),
                        "Lip-contact evidence requires two distinct calibrated lip points")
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
    return interpolate_point(point, a, b, c)


def interpolate_point(point, a, b, c):
    # Use the exact authored barycentric point on the evaluated binary32 vertices.
    # An affine sum must give the same trajectory across equivalent triangle descriptions.
    weights = [Fraction(value) for value in point["weights"]]
    total = sum(weights)
    return tuple(sum(weight * Fraction(value) for weight, value in zip(weights, axis)) / total
                 for axis in zip(a, b, c))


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
    return vertices, triangles


def signed_clearance(point, nearest, surface):
    vertices, triangles = surface
    delta = difference(point, nearest)
    if not any(delta):
        return 0.0
    gap = math.hypot(*delta)

    def angle(indices):
        # Subtract exactly before converting to double, even at a distant world origin.
        a, b, c = (tuple(map(float, difference(tuple(map(Fraction, vertices[i])), point))) for i in indices)
        la, lb, lc = math.hypot(*a), math.hypot(*b), math.hypot(*c)
        cross = (b[1]*c[2] - b[2]*c[1], b[2]*c[0] - b[0]*c[2], b[0]*c[1] - b[1]*c[0])
        denominator = la * lb * lc + dot(a, b) * lc + dot(b, c) * la + dot(c, a) * lb
        return 2 * math.atan2(dot(a, cross), denominator)

    winding = abs(math.fsum(angle(triangle) for triangle in triangles))
    require(winding <= .05 or abs(winding - 4 * math.pi) <= .05,
            "Tooth point classification is ambiguous on this evaluated surface")
    return -gap if winding > 2 * math.pi else gap


# Blender world coordinates are binary32. Integer coordinates on the smallest
# binary32 grid keep projections and equal-distance tie decisions independent
# of face order, triangulation and winding on the same geometric surface.
FLOAT_GRID = 1 << 149


def grid_point(point):
    return tuple(n * (FLOAT_GRID // d) for n, d in (float(value).as_integer_ratio() for value in point))


def difference(a, b):
    return tuple(x - y for x, y in zip(a, b))


def dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def proximity_triangles(surface):
    vertices, faces = surface
    grid = [grid_point(v) for v in vertices]
    for indices in faces:
        triangle = [grid[i] for i in indices]
        yield triangle, [(min(axis), max(axis)) for axis in zip(*triangle)]


def nearest_world_point(world, triangles):
    p = tuple(Fraction(value) * FLOAT_GRID for value in world)
    best = None
    for (a, b, c), bounds in triangles:
        if best and sum(max(low - x, 0, x - high)**2 for x, (low, high) in zip(p, bounds)) > best[0]:
            continue
        u, v, w = difference(b, a), difference(c, a), difference(p, a)
        uu, uv, vv, wu, wv = dot(u, u), dot(u, v), dot(v, v), dot(w, u), dot(w, v)
        denom = uu * vv - uv * uv
        x, y = wu * vv - wv * uv, wv * uu - wu * uv
        if x >= 0 and y >= 0 and x + y <= denom:
            candidates = [tuple(origin + Fraction(x * dx + y * dy, denom) for origin, dx, dy in zip(a, u, v))]
        else:
            candidates = []
            for start, end in ((a, b), (b, c), (c, a)):
                edge = difference(end, start)
                length = dot(edge, edge)
                along = min(length, max(0, dot(difference(p, start), edge)))
                candidates.append(tuple(origin + Fraction(along * dx, length) for origin, dx in zip(start, edge)))
        for location in candidates:
            delta = difference(p, location)
            candidate = (dot(delta, delta), location)
            if best is None or candidate < best:
                best = candidate
    return tuple(Fraction(value) / FLOAT_GRID for value in best[1])


def sample_streams(probes):
    streams = {}
    for probe_id, probe in probes.items():
        if probe["kind"] not in ("lip-contact", "lip-tooth-contact"):
            continue
        for role in ("first", "second"):
            if role in probe:
                point = probe[role]
                streams[probe_id, role] = point, sha256()
    return streams


def update_sample(stream, tick, coordinate):
    require(all(math.isfinite(v) and abs(v) <= 1_000_000 for v in coordinate), "Invalid sampled contact point")
    stream.update(struct.pack("<Q", tick))
    for value in coordinate:
        # Reduced signed fractions are canonical and retain sub-ULP spatial separation.
        for integer in (value.numerator, value.denominator):
            data = integer.to_bytes((integer.bit_length() + 8) // 8, "little", signed=True)
            stream.update(struct.pack("<H", len(data)))
            stream.update(data)


def sampled_identities(streams):
    identities = {}
    for (probe_id, role), (_, stream) in streams.items():
        identities.setdefault(probe_id, {})[role] = stream.hexdigest()
    return identities


def evaluate(document, importer, plan, clock, source_index, face_playback):
    probes, schedule = plan
    meshes = meshes_for(document, importer, probes)
    motion_points = validate_lip_points(probes, meshes, source_index)
    with face_playback(document, CLIP, meshes.values(), importer) as action:
        return sample_contacts(probes, schedule, clock, meshes, motion_points, action)


def sample_contacts(probes, schedule, clock, meshes, motion_points, action):
    import bpy
    streams = sample_streams(probes)
    tooth_streams = {name: sha256() for name, probe in probes.items() if probe["kind"] == "lip-tooth-contact"}
    scene = bpy.context.scene
    fps = scene.render.fps / scene.render.fps_base
    offset = action.frame_range[0]
    require(math.isfinite(fps) and fps > 0 and math.isfinite(offset)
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
        used.update(key(probes[name]["teeth"]) for name in tooth_streams)
        for ref in sorted(used):
            evaluated[ref] = evaluated_mesh(meshes[ref], depsgraph, remaining_vertices)
            remaining_vertices -= len(evaluated[ref][0])
        # Every contact point uses the same ordered sample ticks, including probes
        # whose own windows are idle. Read just three evaluated rows on idle meshes.
        sparse = {}
        lip_positions = {}
        for (name, role), (point, stream) in streams.items():
            ref = key(point["mesh"])
            if ref in evaluated:
                vertices = evaluated[ref][0]
                a, b, c = (vertices[i] for i in point["vertices"])
            else:
                if ref not in sparse:
                    obj = meshes[ref].evaluated_get(depsgraph)
                    require(len(obj.data.vertices) == len(meshes[ref].data.vertices), "Contact sample mesh topology changed")
                    sparse[ref] = obj
                obj = sparse[ref]
                a, b, c = (obj.matrix_world @ obj.data.vertices[i].co for i in point["vertices"])
            position = interpolate_point(point, a, b, c)
            update_sample(stream, sample, position)
            if name in tooth_streams and role == "first":
                lip_positions[name] = position
        proximity, nearest = {}, {}
        for name, stream in tooth_streams.items():
            ref = key(probes[name]["teeth"])
            remaining_winding -= len(evaluated[ref][1])
            require(remaining_winding >= 0, "Tooth proximity geometry work budget exceeded")
            if ref not in proximity:
                surfaces[ref] = tooth_surface(*evaluated[ref])
                proximity[ref] = list(proximity_triangles(surfaces[ref]))
            nearest[name] = nearest_world_point(lip_positions[name], proximity[ref])
            update_sample(stream, sample, nearest[name])
        for window, id_ in checks:
            probe = probes[id_]
            first = point_for(probe["first"], evaluated)
            if "teeth" in probe:
                ref = key(probe["teeth"])
                remaining_winding -= len(evaluated[ref][1])
                require(remaining_winding >= 0, "Tooth clearance geometry work budget exceeded")
                if ref not in surfaces:
                    surfaces[ref] = tooth_surface(*evaluated[ref])
                if id_ not in nearest:
                    remaining_winding -= len(evaluated[ref][1])
                    require(remaining_winding >= 0, "Tooth proximity geometry work budget exceeded")
                    if ref not in proximity:
                        proximity[ref] = list(proximity_triangles(surfaces[ref]))
                    nearest[id_] = nearest_world_point(first, proximity[ref])
                value = signed_clearance(first, nearest[id_], surfaces[ref])
                low, high = probe["minimumClearance"], probe.get("maximumGap")
            else:
                value = math.hypot(*difference(first, point_for(probe["second"], evaluated)))
                low = probe.get("minimumDistance", 0)
                high = probe["maximumGap"] if probe["kind"] == "lip-contact" else probe["maximumDistance"]
            error = max(0, low - value, value - high if high is not None else 0)
            observations.append({"window": window, "probe": id_, "kind": probe["kind"], "tick": str(sample),
                                 "value": value, "minimum": low, "maximum": high, "error": error, "passed": error == 0})
    failures = [item for item in observations if not item["passed"]]
    endpoints = sampled_identities(streams)
    for name, stream in tooth_streams.items():
        endpoints[name]["second"] = stream.hexdigest()
    return {"frames": len(schedule), "motionPoints": motion_points, "sampledPointSpace": "world/v3", "sampledPoints": endpoints, "observations": observations, "failureCount": len(failures),
            "worst": max(failures, key=lambda item: item["error"], default=None), "passed": not failures}
