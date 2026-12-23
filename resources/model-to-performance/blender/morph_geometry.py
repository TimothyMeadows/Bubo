"""Source correspondence and raw surface verification for performance morphs."""

from array import array
from collections import Counter
from hashlib import sha256
from itertools import pairwise
import math
import struct

MARKER = "_BUBO_PERFORMANCE_VERTEX"
SCHEMA = "bubo-performance-morph-geometry/v1"
MAX_ROWS = 2_000_000
MAX_COORDINATE = 100_000
FLOAT64_ROUNDING = 8 * 2 ** -52


def require(condition, message):
    if not condition:
        raise ValueError(message)


def entry(table, index, label):
    require(type(index) is int and 0 <= index < len(table), "Invalid " + label)
    return table[index]


def buffer_length(document, binary):
    buffers = document.get("buffers")
    require(isinstance(buffers, list) and len(buffers) == 1 and isinstance(buffers[0], dict)
            and "uri" not in buffers[0], "Morph geometry requires one embedded GLB buffer")
    length = buffers[0].get("byteLength")
    require(type(length) is int and 0 < length <= len(binary) <= length + 3,
            "The declared morph geometry buffer length differs from the BIN chunk")
    return length


def view_extent(view, limit):
    start, size = view.get("byteOffset", 0), view.get("byteLength")
    index = view.get("buffer")
    require(type(index) is int and index == 0 and type(start) is int and type(size) is int
            and 0 <= start < start + size <= limit, "Morph geometry view exceeds its declared buffer")
    return start, start + size


def accessor(document, binary, index, kind, formats, budget):
    item = entry(document.get("accessors", []), index, "morph geometry accessor")
    component = item.get("componentType")
    count = item.get("count")
    require(item.get("type") == kind and component in formats and not item.get("normalized")
            and "sparse" not in item and type(count) is int and 0 < count <= budget,
            "Unsupported or oversized morph geometry accessor")
    return rows(document, binary, item, count, formats[component], 3 if kind == "VEC3" else 1)


def rows(document, binary, item, count, component, width, *, packed=False):
    values = struct.Struct("<" + component * width)
    view = entry(document.get("bufferViews", []), item.get("bufferView"), "morph geometry buffer view")
    start, end = view_extent(view, buffer_length(document, binary))
    offset, stride = item.get("byteOffset", 0), view.get("byteStride", values.size)
    align = struct.calcsize(component)
    require(type(offset) is int and type(stride) is int and offset >= 0 and stride >= values.size and stride % align == 0
            and (not packed or "byteStride" not in view)
            and (start + offset) % align == 0 and start + offset + (count - 1) * stride + values.size <= end,
            "Morph geometry accessor exceeds its declared bytes")
    read = values.unpack_from
    return [read(binary, start + offset + row * stride) for row in range(count)]


def vectors(document, binary, index, count_limit, *, zero=False):
    if not zero:
        values = accessor(document, binary, index, "VEC3", {5126: "f"}, count_limit)
    elif index is None:
        return [(0., 0., 0.)] * count_limit
    else:
        item = entry(document.get("accessors", []), index, "morph position accessor")
        require(item.get("componentType") == 5126 and item.get("type") == "VEC3"
                and type(item.get("count")) is int and item["count"] == count_limit and not item.get("normalized"),
                "Invalid morph position accessor")
        values = (rows(document, binary, item, count_limit, "f", 3) if "bufferView" in item
                  else [(0., 0., 0.)] * count_limit)
        if "sparse" in item:
            sparse = item["sparse"]
            count = sparse.get("count")
            indices = sparse.get("indices", {})
            index_format = {5121: "B", 5123: "H", 5125: "I"}.get(indices.get("componentType"))
            require(type(count) is int and 0 < count <= count_limit and index_format is not None,
                    "Invalid sparse morph position accessor")
            overrides = rows(document, binary, sparse.get("values", {}), count, "f", 3, packed=True)
            previous = -1
            for (offset,), value in zip(rows(document, binary, indices, count, index_format, 1, packed=True),
                                         overrides, strict=True):
                require(previous < offset < count_limit, "Sparse morph position indices are duplicate or out of range")
                values[offset] = value
                previous = offset
    require(all(math.isfinite(value) and abs(value) <= MAX_COORDINATE for row in values for value in row),
            "Morph geometry contains nonfinite or out-of-range positions")
    return values


def face_primitives(document, bindings):
    nodes = sorted({item["node"] for item in bindings["channels"] if item["kind"] == "shapeKeyWeight"})
    for index in nodes:
        node = entry(document.get("nodes", []), index, "morph geometry node")
        mesh = entry(document.get("meshes", []), node.get("mesh"), "morph geometry mesh")
        names = mesh.get("extras", {}).get("targetNames", [])
        require(names and len(set(names)) == len(names) and all(isinstance(name, str) for name in names),
                "Morph geometry needs unique named targets")
        yield index, node, mesh, names


def triangle(vertices):
    a, b, c = vertices
    return min((a, b, c), (b, c, a), (c, a, b))


def capture_mesh(obj, channels):
    require(not obj.show_only_shape_key,
            "Morph geometry requires an animated shape-key owner without a pinned shape key display")
    from io_scene_gltf2.blender.com.data_path import get_sk_exported

    mesh = obj.data
    owner = mesh.shape_keys
    require(owner and owner.use_relative and len(mesh.vertices) <= MAX_ROWS,
            "Morph geometry needs a bounded relative-shape mesh")
    keys = list(get_sk_exported(owner.key_blocks))
    require(keys and len(mesh.vertices) * (len(keys) + 1) <= MAX_ROWS,
            "Morph geometry exceeds the source vertex and target budget")
    base = [tuple(point.co) for point in owner.reference_key.points]
    armatures = [m for m in obj.modifiers if m.type == "ARMATURE" and m.object and m.show_viewport]
    require(len(armatures) <= 1, "Morph geometry needs one verified armature modifier per face mesh")
    mesh.calc_loop_triangles()
    triangles = Counter(triangle(tuple(t.vertices)) for t in mesh.loop_triangles)
    require(triangles, "Morph geometry needs an editable triangle surface")
    targets = {}
    exact_targets = {}
    masked_targets = {}
    neutrals = {}
    for key in keys:
        neutral = key.value
        channel = channels.get(key.name)
        if channel:
            require(float32(neutral) == float32(channel["neutral"]),
                    "Calibrated morph rest weight differs from the editable mesh: " + key.name)
        neutrals[key.name] = neutral
        group = obj.vertex_groups.get(key.vertex_group) if key.vertex_group else None
        require(not key.vertex_group or group is not None, "Morph geometry mask references a missing vertex group")
        points = []
        exact_rows = bytearray()
        masked_rows = array("f") if group is not None else None
        for vertex, point, relative, basis in zip(mesh.vertices, key.points, key.relative_key.points, base, strict=True):
            weight = 1. if group is None else next((item.weight for item in vertex.groups if item.group == group.index), 0.)
            deltas = []
            exact = 0
            for axis, (value, origin, rest) in enumerate(zip(point.co, relative.co, basis, strict=True)):
                difference = value - origin
                delta = difference * weight
                deltas.append(delta)
                if weight == 0. or (sum_is_exact(value, -origin, difference) and product_is_exact(difference, weight, delta)):
                    exact |= 1 << axis
                if masked_rows is not None:
                    # Blender's relative shape evaluation subtracts, applies the
                    # group weight and accumulates into binary32 mesh coordinates.
                    masked_rows.append(float32(rest + float32(float32(difference) * weight)))
            points.append(tuple(deltas))
            exact_rows.append(exact)
        targets[key.name] = points
        exact_targets[key.name] = exact_rows
        if masked_rows is not None:
            masked_targets[key.name] = masked_rows
    matrix = obj.matrix_world.copy() if armatures else None
    packed_base = pack_blender_rows(base, matrix) if matrix is not None else None
    return {"base": base, "targets": targets, "triangles": triangles, "neutrals": neutrals,
            "matrix": matrix, "packedBase": packed_base, "exactTargets": exact_targets, "maskedTargets": masked_targets}


def capture_source(objects, curves, selected):
    """Read the exact editable source position data before export changes state."""
    by_object = {}
    for channel in curves["channels"]:
        target = channel["target"]
        if target["kind"] == "shapeKeyWeight":
            by_object.setdefault(target["object"], {})[target["name"]] = channel
    result = {}
    for obj in objects:
        if obj.name not in by_object:
            continue
        result[obj.name] = capture_mesh(obj, by_object[obj.name])
        selected.append(obj.data)
    return result


def tag(meshes):
    for mesh in meshes:
        require(MARKER not in mesh.attributes, "Editable mesh already uses the reserved morph correspondence attribute")
        marker = mesh.attributes.new(MARKER, "FLOAT", "POINT")
        marker.data.foreach_set("value", list(range(len(mesh.vertices))))


def float32(value):
    return struct.unpack("<f", struct.pack("<f", value))[0]


def adjacent_float32(value, increasing):
    bits = struct.unpack("<I", struct.pack("<f", value))[0]
    if value == 0.:
        bits = 1 if increasing else 0x80000001
    else:
        bits += 1 if (value > 0.) == increasing else -1
    return struct.unpack("<f", struct.pack("<I", bits))[0]


def binary32_error(value, calculation_error):
    return max(abs(float32(value + calculation_error) - value), abs(float32(value - calculation_error) - value))


def sum_is_exact(first, second, total):
    # FastTwoSum tests whether binary64 arithmetic discarded any bits.
    if abs(second) > abs(first):
        first, second = second, first
    return math.isfinite(total) and total - first == second


def product_is_exact(first, second, product):
    if not math.isfinite(product):
        return False
    if abs(first) in (0., 1.) or abs(second) in (0., 1.):
        return True
    a, b = first.as_integer_ratio()
    c, d = second.as_integer_ratio()
    p, q = product.as_integer_ratio()
    return p * b * d == a * c * q


def exact_projected_endpoint(base, delta, exact, row, sign):
    terms = []
    for axis, factor in enumerate(row[:3]):
        if factor == 0.:
            continue
        if not exact & (1 << axis):
            return None
        endpoint = base[axis] + delta[axis]
        product = endpoint * factor
        if not sum_is_exact(base[axis], delta[axis], endpoint) or not product_is_exact(endpoint, factor, product):
            return None
        terms.append(product)
    terms = [term for term in terms if term != 0.]
    if len(terms) > 2:
        # A common dyadic denominator bounds every accumulation order, including
        # the intermediates used by the exporter's matrix multiplication.
        ratios = [term.as_integer_ratio() for term in terms]
        denominator = max(divisor for _, divisor in ratios)
        units = [numerator * (denominator // divisor) for numerator, divisor in ratios]
        if max(sum(unit for unit in units if unit > 0), -sum(unit for unit in units if unit < 0)) > 2 ** 53:
            return None
    # Blender rounds the linear result before adding translation in a separate
    # binary64 operation. That final addition's rounding is deterministic, even
    # when it rounds a near-halfway value onto a binary32 tie.
    return (math.fsum(terms) + row[3]) * sign


def export_axes(matrix):
    affine = ((1., 0., 0., 0.), (0., 1., 0., 0.), (0., 0., 1., 0.)) if matrix is None else tuple(tuple(row) for row in matrix)[:3]
    return ((affine[0], 1.), (affine[2], 1.), (affine[1], -1.))


def pack_blender_rows(points, matrix):
    import numpy as np
    from io_scene_gltf2.blender.exp.primitive_extract import PrimitiveCreator

    # Project editable rows independently of the delivered GLB using Blender's
    # matrix multiplication, translation and binary32 storage order.
    vectors = np.asarray(points, dtype=np.float32).reshape(-1, 3)
    packed = PrimitiveCreator.apply_mat_to_all(matrix, vectors).astype(np.float32)
    PrimitiveCreator.zup2yup(packed)
    return packed


def source_basis(source, transformed):
    packed = source.get("packedBase")
    if packed is not None:
        return packed
    axes = export_axes(source["matrix"])
    rows = []
    for point, (position, errors) in zip(source["base"], transformed, strict=True):
        row = []
        for coordinate, error, (affine, sign) in zip(position, errors, axes, strict=True):
            low, high = float32(coordinate - error), float32(coordinate + error)
            if low != high:
                exact = exact_projected_endpoint(point, (0., 0., 0.), 7, affine, sign)
                require(exact is not None, "Cannot determine the projected editable morph basis")
                low = float32(exact)
            row.append(low)
        rows.append(tuple(row))
    return rows


def packed_masked_positions(points, matrix):
    if matrix is not None and hasattr(matrix, "to_3x3"):
        return pack_blender_rows(points, matrix)
    coordinates = iter(points)
    rows = list(zip(coordinates, coordinates, coordinates, strict=True))
    return source_basis({"base": rows, "matrix": matrix}, transformed_positions(rows, matrix))


def transformed_positions(values, matrix, direction=False):
    """Return exact affine estimates in glTF axes with a float64 calculation bound."""
    result = []
    affine = None if matrix is None else tuple(tuple(row) for row in matrix)[:3]
    for value in values:
        if affine is None:
            components = tuple((n, 0.) for n in value)
        else:
            terms = [tuple(row[i] * value[i] for i in range(3)) + (() if direction else (row[3],)) for row in affine]
            components = tuple((math.fsum(items), FLOAT64_ROUNDING * math.fsum(map(abs, items))) for items in terms)
        (x, dx), (y, dy), (z, dz) = components
        position = (x, z, -y)
        require(all(math.isfinite(n) and abs(n) <= MAX_COORDINATE for n in position),
                "Editable morph geometry contains nonfinite or out-of-range positions")
        result.append((position, (dx, dz, dy)))
    return result


def export_positions(values, matrix, direction=False):
    """Return glTF-axis positions and the component-wise serialization uncertainty."""
    positions = transformed_positions(values, matrix, direction)
    if direction:
        return positions
    return [(position, tuple(binary32_error(value, error) for value, error in zip(position, errors, strict=True)))
            for position, errors in positions]


def in_export_space(values, matrix, direction=False):
    return [position for position, _ in export_positions(values, matrix, direction)]


def component_errors(actual, expected, tolerance):
    errors = tuple(abs(a - b) for a, b in zip(actual, expected, strict=True))
    return errors if all(error <= bound for error, bound in zip(errors, tolerance, strict=True)) else None


def compare_component_rows(actual, expected):
    """Check a sequence of raw positions against source vectors with per-axis bounds."""
    errors = (component_errors(row, position, tolerance) for row, (position, tolerance) in zip(actual, expected, strict=True))
    return all(error is not None for error in errors)


def delivered_activity(document, binary, bindings, curves, glb, scene=None):
    """Keep the real packed delivered weight vectors, including concurrent shapes."""
    owned = {}
    commands = {item["id"]: item for item in curves["channels"]}
    for binding in bindings["channels"]:
        if binding["kind"] == "shapeKeyWeight":
            owned.setdefault(binding["node"], {})[binding["targetIndex"]] = binding
    if not owned:
        return {}
    clip = glb.animation(document, glb.CLIP)
    samplers = {track["target"]["node"]: track for track in clip["channels"] if track["target"]["path"] == "weights"}
    active = {}
    world = None
    for index, node, mesh, names in face_primitives(document, bindings):
        require(index in samplers, "The admitted morph node lost its delivered animation")
        times, weights, interpolation = glb.track(document, binary, clip, samplers[index])
        require(interpolation == "LINEAR" and len(weights) == len(names) * len(times),
                "Invalid delivered morph weight sampler for surface verification")
        rest = node.get("weights", mesh.get("weights", [0.] * len(names)))
        require(len(rest) == len(names), "Invalid delivered shape rest width")
        packed = tuple(tuple(item[0] for item in weights[i:i + len(names)]) for i in range(0, len(weights), len(names)))
        moved, moving = {}, set()
        for target, binding in owned[index].items():
            command = commands[binding["id"]]
            visible, changes = glb.verify_weight_excursion([row[target] for row in packed], command["keys"], command["neutral"])
            if visible:
                name = binding["name"]
                moved[name] = target
                if changes:
                    moving.add(name)
        active[index] = {"lanes": moved, "moving": moving, "weights": packed, "rest": tuple(map(float32, rest)),
                         "times": times}
        if scene is not None:
            if world is None:
                world = scene.world_motion(document, binary, glb, rows)
            active[index]["project"] = world(index)
    return active


def topology(document, binary, primitive, count, budget):
    require(primitive.get("mode", 4) == 4, "Morph geometry requires a triangle primitive")
    if "indices" in primitive:
        indices = [value[0] for value in accessor(document, binary, primitive["indices"], "SCALAR",
                                                   {5121: "B", 5123: "H", 5125: "I"}, budget)]
    else:
        require(count <= budget, "Morph geometry triangle index budget exceeded")
        indices = list(range(count))
    require(len(indices) % 3 == 0 and max(indices) < count,
            "Morph geometry has missing or invalid triangle vertex references")
    require(len(set(indices)) == count, "Morph geometry contains unused exported POSITION rows")
    return indices


def extend_hash(digest, rows, packer):
    pack = struct.Struct(packer).pack
    for row in rows:
        digest.update(pack(*row))


def source_deltas(source, expected_base, name):
    matrix = source["matrix"]
    deltas = source["targets"][name]
    exact_rows = source["exactTargets"][name]
    displacement = transformed_positions(deltas, matrix, direction=True)
    masked = source.get("maskedTargets", {}).get(name)
    if masked is not None:
        for (vector, _), packed in zip(displacement, packed_masked_positions(masked, matrix), strict=True):
            yield vector, tuple((float(coordinate), float(coordinate)) for coordinate in packed)
        return
    gltf_axes = export_axes(matrix)
    for index, ((vector, difference_error), (basis, basis_error)) in enumerate(zip(displacement, expected_base, strict=True)):
        bounds = []
        for delta, dot, origin, origin_error, (row, sign) in zip(vector, difference_error, basis, basis_error, gltf_axes, strict=True):
            # Hold the endpoint bounds until the actual exported, source-checked
            # basis row is available as the subtraction operand.
            endpoint = math.fsum((origin, delta))
            final_error = origin_error + dot + FLOAT64_ROUNDING * (abs(origin) + abs(delta))
            low, high = float32(endpoint - final_error), float32(endpoint + final_error)
            if low != high:
                exact = exact_projected_endpoint(source["base"][index], deltas[index], exact_rows[index], row, sign)
                if exact is not None:
                    low = high = float32(exact)
            bounds.append((low, high))
        yield vector, tuple(bounds)


def matches_delta(actual, basis, expected, endpoints):
    for received, origin, delta, (low, high) in zip(actual, basis, expected, endpoints, strict=True):
        if delta == 0.:
            # Equal projected endpoints share the same float32 rounding choice,
            # including when the coordinates are on a half-way boundary.
            if received != 0.:
                return False
            continue
        if received * delta < 0.:
            return False
        # The endpoint has to be a binary32 value in this interval. An
        # independently representable delta between two reachable values is
        # still impossible. Only the endpoints bracketing the inverse sum (or
        # the nearest allowed bound) can produce the requested subtraction.
        endpoint = min(high, max(low, float32(math.fsum((origin, received)))))
        delivered = float32(endpoint - origin)
        if delivered != received:
            neighbor = adjacent_float32(endpoint, delivered < received)
            if not low <= neighbor <= high or float32(neighbor - origin) != received:
                return False
    return True


def deformed_position(index, positions, shapes, weights):
    return tuple(math.fsum((positions[index][axis], *(values[index][axis] * weight for values, weight in zip(shapes, weights, strict=True))))
                 for axis in range(3))


def triangle_contributes(points):
    origin, a, b = points
    x, y, z = (a[i] - origin[i] for i in range(3))
    u, v, w = (b[i] - origin[i] for i in range(3))
    # A nearly coincident pair of posed vertices cannot prove a contributing
    # surface through the rounding residue on the much shorter edge.
    scale = max(math.hypot(x, y, z), math.hypot(u, v, w), math.dist(a, b))
    return math.hypot(y * w - z * v, z * u - x * w, x * v - y * u) > 2 ** -22 * scale * scale


def motion_candidates(activity, covered):
    """Search the packed clock in order, independent of material and primitive order."""
    lanes = activity["lanes"]
    samples, resting, times = activity["weights"], activity["rest"], activity["times"]
    changing = activity["moving"]
    require(samples and len(times) == len(samples), "Delivered world pose and morph sample times disagree")

    def charge(amount):
        # All candidates, primitives and mesh nodes share one raw work budget.
        activity["poseBudget"][0] -= amount
        require(activity["poseBudget"][0] >= 0, "Morph proof exceeds its rendered triangle evaluation budget")

    def supports(primitive, start, end, first, last, changes):
        positions, shapes, indices, resolved, project = primitive
        charge(1)
        if not changes.intersection(resolved):
            return False

        def posed(time, index, position):
            return project(time, index, tuple(map(float32, position)), charge)

        poses = {}

        def vertex(sample, index):
            key = sample, index
            if key not in poses:
                charge(len(shapes))
                if len(poses) >= 8192:
                    poses.clear()
                poses[key] = deformed_position(index, positions, shapes, last if sample else first)
            return poses[key]

        for offset in range(0, len(indices), 3):
            charge(len(changes))
            triangle_indices = indices[offset:offset + 3]
            candidates = [(row, index) for row, index in enumerate(triangle_indices)
                          if any(index in resolved.get(name, ()) for name in changes)]
            if not candidates:
                continue
            surface = [posed(end, index, vertex(1, index)) for index in triangle_indices]
            after = [tuple(map(float32, point)) for point in surface]
            if not triangle_contributes(surface) or not triangle_contributes(after):
                continue
            for row, index in candidates:
                initial = vertex(0, index)
                before = tuple(map(float32, posed(start, index, initial)))
                held = tuple(map(float32, posed(end, index, initial)))
                if after[row] == before or after[row] == held:
                    continue
                # A moving joint alone cannot supply a morph sample. Verify
                # the net weight displacement also survives the posed linear map.
                charge(len(shapes))
                net = tuple(math.fsum(shape[index][axis] * (b - a)
                                      for shape, a, b in zip(shapes, first, last, strict=True)) for axis in range(3))
                if not any(project(end, index, net, charge, direction=True)):
                    continue
                return True
        return False

    def spans():
        for i, sample in enumerate(samples):
            time = times[i]
            if i and changing - covered:
                previous, start = samples[i - 1], times[i - 1]
                yield start, time, previous, sample, changing, (2 * i - 2, 2 * i)
                yield time, start, sample, previous, changing, (2 * i, 2 * i - 2)
                midpoint = tuple((a + b) / 2 for a, b in zip(previous, sample, strict=True))
                yield start, (start + time) / 2, previous, midpoint, changing, (2 * i - 2, 2 * i - 1)
            if lanes.keys() - changing - covered:
                yield time, time, resting, sample, lanes.keys() - changing, (2 * i, 2 * i)

    for start, end, first, last, selected, ordinal in spans():
        if covered == lanes.keys():
            return
        changes = {name for name, lane in lanes.items() if first[lane] != last[lane]}
        interval = (changes & selected) - covered
        if not interval:
            continue
        # A raw candidate can round to a stationary pose in the dependency
        # graph. Cache the analytical result, but let each caller decide when
        # the interval is covered. Native replay can continue to the next one.
        tested = activity["testedSpans"]
        if ordinal not in tested:
            charge(len(lanes))
            tested[ordinal] = any(supports(primitive, start, end, first, last, changes)
                                  for primitive in activity["motionPrimitives"])
        if tested[ordinal]:
            yield {"start": start, "end": end, "first": first, "last": last,
                   "lanes": interval, "halfKeyIndices": list(ordinal)}


def read_surface(document, binary, primitive, names, budget, index_budget):
    attributes = primitive.get("attributes", {})
    positions = vectors(document, binary, attributes.get("POSITION"), budget)
    count = len(positions)
    targets = primitive.get("targets")
    require(isinstance(targets, list) and len(targets) == len(names) and count * (1 + len(names)) <= budget,
            "Morph geometry changed its target width or exceeded its row budget")
    indices = topology(document, binary, primitive, count, index_budget)
    digest = sha256()
    extend_hash(digest, positions, "<3f")
    extend_hash(digest, ((index,) for index in indices), "<I")
    for target in targets:
        values = vectors(document, binary, target.get("POSITION"), count, zero=True)
        require(len(values) == count, "Morph target position count differs from its base primitive")
        extend_hash(digest, values, "<3f")
        yield values
    yield positions, indices, digest.hexdigest()


def check_surface(document, binary, bindings, source=None, *, activity=None, correspondence=None):
    """Measure the actual raw basis, topology, morph deltas and shape deformation."""
    proof = []
    max_error = 0.
    budget = MAX_ROWS
    index_budget = MAX_ROWS
    pose_budget = [20_000_000]
    protected = set()
    motion = []
    for node_index, node, mesh, names in face_primitives(document, bindings):
        original = None if source is None else source.get(node.get("name"))
        rest = node.get("weights", mesh.get("weights", [0.] * len(names)))
        require(isinstance(rest, list) and len(rest) == len(names) and all(type(value) in (float, int)
                and math.isfinite(value) and abs(value) <= 100 for value in rest), "Invalid morph rest weights")
        registry = sha256()
        for name, value in zip(names, rest, strict=True):
            encoded = name.encode("utf-8")
            registry.update(struct.pack("<Id", len(encoded), value))
            registry.update(encoded)
        if source is not None:
            require(activity is not None and node_index in activity, "Editable morph verification requires the exact delivered shape activity")
            require(original is not None and set(names) == original["targets"].keys(),
                    "Exported morph target registry differs from the editable mesh")
            protected.add(node["name"])
            require(("skin" in node) == (original["matrix"] is not None),
                    "Exported morph mesh skinning differs from the editable mesh")
            transformed = transformed_positions(original["base"], original["matrix"])
            expected_base = source_basis(original, transformed)
            require(all(float32(value) == float32(original["neutrals"][name])
                    for name, value in zip(names, rest, strict=True)),
                    "Exported morph rest weights differ from the editable mesh")
            expected_shapes = {name: list(source_deltas(original, transformed, name))
                               for name in names}
            expected_triangles = original["triangles"].copy()
            tracks = activity[node_index]
            active = tracks["lanes"]
            require(active.keys() <= set(names), "The delivered morph activity names an unbound target")
            covered = set()
            tracks["sourceRows"] = array("I")
            tracks["triangleRows"] = array("I")
            tracks["motionWitnesses"] = []

            tracks["motionPrimitives"] = []
            tracks["testedSpans"] = {}
            tracks["poseBudget"] = pose_budget
        for primitive_index, primitive in enumerate(mesh["primitives"]):
            surface = read_surface(document, binary, primitive, names, budget, index_budget)
            actual_shapes = [next(surface) for _ in names]
            positions, indices, identity = next(surface)
            count = len(positions)
            budget -= count * (1 + len(names))
            index_budget -= len(indices)
            require(index_budget >= 0, "Morph geometry exceeds the total triangle index budget")
            proof.append({"node": node_index, "primitive": primitive_index, "vertices": count,
                          "triangles": len(indices) // 3, "sha256": identity, "registrySha256": registry.hexdigest()})
            if original is None:
                require(MARKER not in primitive["attributes"], "Private morph correspondence leaked into the portable mesh")
                continue
            marker_accessor = primitive["attributes"].get(MARKER)
            if marker_accessor is not None:
                marker = accessor(document, binary, marker_accessor, "SCALAR", {5126: "f"}, count)
                require(all(identifier.is_integer() for (identifier,) in marker), "Invalid export split-vertex correspondence")
                ids = [int(identifier) for (identifier,) in marker]
                require(correspondence is None or ids == correspondence.get((node_index, primitive_index)),
                        "The tagged mesh disagrees with the retained split-vertex correspondence")
            else:
                ids = () if correspondence is None else correspondence.get((node_index, primitive_index), ())
            require(len(ids) == count and all(type(identifier) is int and 0 <= identifier < len(expected_base) for identifier in ids),
                    "Invalid export split-vertex correspondence")
            known = Counter(triangle(tuple(ids[i] for i in indices[offset:offset + 3]))
                            for offset in range(0, len(indices), 3))
            require(all(amount <= expected_triangles[t] for t, amount in known.items()),
                    "Exported morph topology differs from the editable mesh")
            expected_triangles.subtract(known)
            imported_start = len(tracks["sourceRows"])
            tracks["sourceRows"].extend(ids)
            tracks["triangleRows"].extend(imported_start + index for index in indices)
            for index in range(count):
                source_index = ids[index]
                require(positions[index] == tuple(expected_base[source_index]),
                        "Exported morph basis positions differ from the editable mesh")
                max_error = max(max_error, math.dist(positions[index], transformed[source_index][0]))
            resolved = {}
            for name, actual in zip(names, actual_shapes, strict=True):
                source_vertices = set()
                for index in range(count):
                    expected, endpoints = expected_shapes[name][ids[index]]
                    require(matches_delta(actual[index], positions[index], expected, endpoints),
                            "Exported morph deltas differ from the editable mesh: " + name)
                    max_error = max(max_error, math.dist(actual[index], expected))
                    if name in active and any(delta * received > 0
                            for delta, received in zip(expected, actual[index], strict=True)):
                        source_vertices.add(index)
                if source_vertices:
                    resolved[name] = source_vertices
            if resolved:
                require(tracks["weights"] and len(tracks["rest"]) == len(actual_shapes),
                        "Active morph targets require actual delivered combined weights")
                require(callable(tracks.get("project")) and "times" in tracks,
                        "Morph verification requires the delivered world pose")
                project = tracks["project"](primitive, count)
                tracks["motionPrimitives"].append((positions, actual_shapes, indices, resolved, project))
        if original is not None:
            require(not any(expected_triangles.values()), "Exported morph topology lost editable triangles")
            if active:
                for witness in motion_candidates(tracks, covered):
                    tracks["motionWitnesses"].append(witness)
                    covered.update(witness["lanes"])
            require(active.keys() == covered, "An active facial interval has no resolved movement on a contributing triangle")
            # The registry describes delivered weight activity. The separate
            # samples measure the resulting combined surface motion.
            motion.extend({"node": node_index, "name": name} for name in active)
    require(source is None or protected == source.keys(), "Exported morph geometry lost an editable face mesh")
    return proof, max_error, motion


def referenced_accessors(document):
    for mesh in document.get("meshes", ()):
        for primitive in mesh["primitives"]:
            if "indices" in primitive:
                yield primitive["indices"]
            yield from primitive["attributes"].values()
            for target in primitive.get("targets", ()):
                yield from target.values()
    for animation in document.get("animations", ()):
        for sampler in animation["samplers"]:
            yield sampler["input"]
            yield sampler["output"]
    for skin in document.get("skins", ()):
        if "inverseBindMatrices" in skin:
            yield skin["inverseBindMatrices"]


def strip_diagnostic_attributes(document, binary):
    """Restore the normal export attribute policy and erase the private bytes."""
    removed = set()
    markers = set()
    custom = []
    for mesh in document.get("meshes", ()):
        for primitive in mesh["primitives"]:
            attributes = primitive["attributes"]
            for name in list(attributes):
                if name.startswith("_"):
                    index = attributes[name]
                    entry(document.get("accessors", []), index, "diagnostic attribute accessor")
                    custom.append((attributes, name))
                    removed.add(index)
                    if name == MARKER:
                        markers.add(index)
    if not removed:
        return binary
    accessors = document["accessors"]
    views = document["bufferViews"]
    limit = buffer_length(document, binary)
    extents = [view_extent(view, limit) for view in views]
    require(all(left[1] <= right[0] for left, right in pairwise(sorted(extents))),
            "Diagnostic export buffer views overlap runtime data")
    storage = {}
    allocations = {}
    for index, item in enumerate(accessors):
        declared = []
        if "bufferView" in item:
            declared.append(item["bufferView"])
        if "sparse" in item:
            for sparse_part in ("values", "indices"):
                declared.append(item["sparse"][sparse_part]["bufferView"])
        for view in declared:
            entry(extents, view, "diagnostic attribute storage")
            storage.setdefault(view, set()).add(index)
        allocations[index] = declared
    protected_views = set()
    for image in document.get("images", ()):
        if "bufferView" in image:
            view = image["bufferView"]
            entry(extents, view, "embedded image buffer view")
            protected_views.add(view)
    for attributes, name in custom:
        del attributes[name]
    live = set()
    for index in referenced_accessors(document):
        entry(accessors, index, "runtime accessor")
        live.add(index)
    require(not markers & live, "Private morph correspondence reuses an active runtime accessor")
    removed -= live
    scrub_views = {view for index in removed for view in allocations[index]}
    require(all(storage[view] <= removed and view not in protected_views for view in scrub_views),
            "Diagnostic attribute shares exported runtime storage")
    scrub = bytearray(binary)
    for view in scrub_views:
        start, end = extents[view]
        scrub[start:end] = bytes(end - start)
    for index in removed:
        # The neutral, buffer-less accessor preserves all existing accessor indices.
        accessors[index] = {"componentType": 5126, "count": 1, "type": "SCALAR"}
    return scrub


def require_evidence(document, binary, bindings, evidence):
    require(isinstance(evidence, dict) and evidence.get("schemaVersion") == SCHEMA,
            "Invalid private morph geometry evidence")
    proof, _, _ = check_surface(document, binary, bindings)
    require(proof == evidence.get("surfaces"), "GLB morph surface differs from baked geometry evidence")
    motion = evidence.get("animatedTargets")
    require(isinstance(motion, list), "Invalid private animated morph target evidence")
    return motion


def check_imported_motion(animated, key_owner):
    checked = set()
    owners = {}
    for item in animated:
        require(isinstance(item, dict) and set(item) == {"node", "name"} and type(item["node"]) is int
                and isinstance(item["name"], str), "Invalid private animated morph target")
        node, name = item["node"], item["name"]
        require((node, name) not in checked, "Repeated private animated morph target")
        checked.add((node, name))
        if node not in owners:
            owners[node] = key_owner(node)
        owner = owners[node]
        key = owner.key_blocks.get(name)
        require(key is not None and key != owner.reference_key, "Fresh Blender import lost an animated morph target")
        require(any(math.dist(point.co, basis.co) > .0000001
                    for point, basis in zip(key.points, owner.reference_key.points, strict=True)),
                "Fresh Blender import lost the animated morph deformation")
    return {"animatedTargets": len(checked)}
