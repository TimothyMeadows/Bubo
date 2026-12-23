"""Bounded, Blender-independent checks against the actual exported GLB."""

import json
import math
import struct
from bisect import bisect_left
from hashlib import sha256

MAX_GLB = 128 * 1024 * 1024
CLIP = "PerformanceFace"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_glb(path):
    size = path.stat().st_size
    require(28 <= size <= MAX_GLB, "GLB exceeds the supported file budget")
    raw = path.read_bytes()
    require(len(raw) == size, "GLB changed while opening")
    return decode_glb(raw)


def decode_glb(raw):
    size = len(raw)
    require(28 <= size <= MAX_GLB, "GLB exceeds the supported file budget")
    magic, version, length = struct.unpack_from("<4sII", raw)
    require((magic, version, length) == (b"glTF", 2, size), "Invalid GLB header")
    json_size, kind = struct.unpack_from("<I4s", raw, 12)
    end = 20 + json_size
    require(kind == b"JSON" and json_size % 4 == 0 and end + 8 <= size, "Invalid GLB JSON chunk")
    document = json.loads(raw[20:end].decode("utf-8"))
    bin_size, kind = struct.unpack_from("<I4s", raw, end)
    require(kind == b"BIN\x00" and bin_size % 4 == 0 and end + 8 + bin_size == size,
            "Invalid GLB binary chunk")
    return document, memoryview(raw)[end + 8:]


def glb_chunks(document, binary):
    data = json.dumps(document, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")
    data += b" " * (-len(data) % 4)
    return (struct.pack("<4sIII4s", b"glTF", 2, 28 + len(data) + len(binary), len(data), b"JSON"),
            data, struct.pack("<I4s", len(binary), b"BIN\x00"), binary)


def write_glb(path, document, binary):
    chunks = glb_chunks(document, binary)
    with path.open("xb") as output:
        for chunk in chunks:
            output.write(chunk)


def indexed(entries, index, label):
    require(type(index) is int and 0 <= index < len(entries), "Invalid " + label)
    return entries[index]


def accessor(document, binary, index, expected):
    item = indexed(document.get("accessors", []), index, "accessor")
    widths = {"SCALAR": 1, "VEC3": 3, "VEC4": 4}
    require(item.get("componentType") == 5126 and item.get("type") == expected and
            not item.get("normalized") and "sparse" not in item, "Unsupported animation accessor")
    view = indexed(document.get("bufferViews", []), item.get("bufferView"), "buffer view")
    count = item.get("count")
    local = item.get("byteOffset", 0)
    start = view.get("byteOffset", 0)
    length = view.get("byteLength")
    row_bytes = widths[expected] * 4
    stride = view.get("byteStride", row_bytes)
    require(view.get("buffer") == 0 and all(type(n) is int for n in (count, local, start, length, stride))
            and 0 < count <= 2_000_000 and start >= 0 and local >= 0 and
            stride >= row_bytes and stride % 4 == 0 and (start + local) % 4 == 0 and
            start + length <= len(binary) and local + stride * (count - 1) + row_bytes <= length,
            "Animation accessor points outside its declared allocation")
    unpack = struct.Struct("<" + "f" * widths[expected]).unpack_from
    values = [unpack(binary, start + local + row * stride) for row in range(count)]
    require(all(math.isfinite(value) for row in values for value in row), "Nonfinite animation value")
    return values


def animation(document, name):
    matches = [item for item in document.get("animations", []) if item.get("name") == name]
    require(len(matches) == 1, "GLB must contain exactly one clip named " + name)
    return matches[0]


def track(document, binary, clip, channel):
    sampler = indexed(clip.get("samplers", []), channel.get("sampler"), "animation sampler")
    interpolation = sampler.get("interpolation", "LINEAR")
    require(interpolation in {"LINEAR", "STEP", "CUBICSPLINE"}, "Unsupported animation interpolation")
    path = channel["target"]["path"]
    require(path in {"weights", "rotation", "translation", "scale"}, "Unsupported animation target path")
    times = track_times(document, binary, sampler["input"])
    output_type = {"weights": "SCALAR", "rotation": "VEC4", "translation": "VEC3", "scale": "VEC3"}[path]
    values = accessor(document, binary, sampler["output"], output_type)
    if path != "weights":
        require(len(values) == len(times) * (3 if interpolation == "CUBICSPLINE" else 1),
                "Invalid transform animation output count")
    return times, values, interpolation


def track_times(document, binary, accessor_index):
    times = [row[0] for row in accessor(document, binary, accessor_index, "SCALAR")]
    require(times[0] >= 0 and all(a < b for a, b in zip(times, times[1:])), "Invalid animation times")
    return times


def body_signature(document, binary, name):
    clip = animation(document, name)
    records = []
    for channel in clip.get("channels", []):
        target = channel["target"]
        node = indexed(document["nodes"], target.get("node"), "body node")
        require(isinstance(node.get("name"), str), "Body clip requires named node bindings")
        records.append((node["name"], target["path"], track(document, binary, clip, channel)))
    identities = [(owner, target) for owner, target, _ in records]
    require(records and len(identities) == len(set(identities)), "Ambiguous body clip tracks")
    canonical = json.dumps(sorted(records), separators=(",", ":"), allow_nan=False).encode()
    return sha256(canonical).hexdigest()


def verify_scene_clips(document, admitted, clips):
    names = admitted.get("nodes") if isinstance(admitted, dict) else None
    require(isinstance(names, list) and names and all(isinstance(name, str) and name for name in names)
            and len(set(names)) == len(names), "Missing admitted scene inventory")
    scenes = document.get("scenes", [])
    require(len(scenes) == 1 and document.get("scene", 0) == 0 and scenes[0].get("name") == admitted.get("name"),
            "GLB contains a scene outside the admitted actor")
    nodes = document.get("nodes", [])
    exported = [node.get("name") for node in nodes]
    require(all(isinstance(name, str) and name for name in exported) and len(exported) == len(set(exported))
            and set(exported) <= set(names), "GLB contains a node outside the admitted actor")
    remaining = list(scenes[0].get("nodes", []))
    seen = set()
    while remaining:
        index = remaining.pop()
        node = indexed(nodes, index, "scene node")
        require(index not in seen, "GLB scene has a repeated node or hierarchy cycle")
        seen.add(index)
        remaining.extend(node.get("children", []))
    require(len(seen) == len(nodes), "GLB contains nodes outside its admitted scene tree")
    exported_clips = [clip.get("name") for clip in document.get("animations", [])]
    require(len(exported_clips) == len(clips) and set(exported_clips) == set(clips),
            "GLB clip inventory differs from the selected face and body clips")


def weight_binding(document, binding):
    node = indexed(document["nodes"], binding["node"], "morph node")
    mesh = indexed(document["meshes"], node.get("mesh"), "morph mesh")
    names = mesh.get("extras", {}).get("targetNames", [])
    require(names and len(names) == len(set(names)) and
            indexed(names, binding["targetIndex"], "target index") == binding["name"],
            "GLB morph target ordering differs from the verified binding")
    primitives = mesh.get("primitives", [])
    require(primitives and all(len(p.get("targets", [])) == len(names) for p in primitives),
            "GLB primitive morph target widths disagree")
    indexed(primitives, binding["primitive"], "morph primitive")
    return len(names)


def verify_weight_ownership(document, items, values, sample_count, *, strict=False):
    node = indexed(document["nodes"], items[0]["node"], "morph node")
    mesh = indexed(document["meshes"], node["mesh"], "morph mesh")
    primitives = set(range(len(mesh["primitives"])))
    by_target = {}
    for item in items:
        width = weight_binding(document, item)
        require(len(values) == sample_count * width, "Invalid GLB weight sample dimensions")
        by_target.setdefault(item["targetIndex"], []).append(item)
    neutral = node.get("weights", mesh.get("weights", [0] * width))
    require(len(neutral) == width, "Invalid GLB rest weight width")
    for target, entries in by_target.items():
        require(len(entries) == len(primitives) and {entry["primitive"] for entry in entries} == primitives and
                len({entry["id"] for entry in entries}) == 1, "Missing or duplicate split primitive binding")
    for target in set(range(width)) - set(by_target):
        rest = neutral[target]
        lane = values[target::width]
        if strict:
            require(type(rest) in (int, float) and math.isfinite(rest) and abs(rest) <= 100, "Invalid GLB rest weight")
            encoded_rest = float32(rest)
            static = all(value[0] == encoded_rest for value in lane)
        else:
            static = all(abs(value[0] - rest) <= 0.001 for value in lane)
        require(static, "GLB facial clip animates an unowned shape weight")
    return width, by_target


def float32(value):
    return struct.unpack("<f", struct.pack("<f", value))[0]


def encoded_times(keys, rate):
    expected = [float32(int(key["tick"]) / rate) for key in keys]
    require(all(a < b for a, b in zip(expected, expected[1:])), "Distinct face keys collapse at float32 precision")
    return expected


def matching_time(actual, expected, _rate):
    # The frame coordinate, reciprocal FPS base and final GLB accessor are each
    # stored in binary32. Two adjacent representable values cover their rounding.
    # The master-clock tick size has no bearing on the writer's floating error.
    if not math.isfinite(actual) or not math.isfinite(expected) or min(actual, expected) < 0:
        return False
    if actual == expected:
        return True
    actual_bits = struct.unpack("<I", struct.pack("<f", actual))[0]
    expected_bits = struct.unpack("<I", struct.pack("<f", expected))[0]
    return abs(actual_bits - expected_bits) <= 2


def scalar_at(times, values, time):
    right = bisect_left(times, time)
    if right == 0:
        return values[0]
    if right == len(times):
        return values[-1]
    fraction = (time - times[right - 1]) / (times[right] - times[right - 1])
    return values[right - 1] * (1 - fraction) + values[right] * fraction


def authored_key_indices(times, keys, rate):
    expected = encoded_times(keys, rate)
    indices = [nearest(times, time) for time in expected]
    require(all(a < b for a, b in zip(indices, indices[1:])) and
            all(matching_time(times[index], time, rate) for index, time in zip(indices, expected)),
            "GLB lost a declared key time or collapsed distinct keys")
    return expected, indices


def delivered_samples(times, keys, rate):
    """Bind each authored event to a separate representable key, then evaluate every delivered timestamp."""
    expected, indices = authored_key_indices(times, keys, rate)
    expected_values = [key["value"] for key in keys]
    events = dict(zip(indices, expected_values, strict=True))
    for index, time in enumerate(times):
        if index in events:
            yield events[index]
        else:
            yield scalar_at(expected, expected_values, time)


def signed_spans(keys):
    values = [key["value"] for key in keys]
    require(all(abs(right - left) < math.pi - 1e-6 for left, right in zip(values, values[1:])),
            "Adjacent facial bone angles must span less than 180 degrees; insert an intermediate key")


def midpoint_samples(times, keys, rate):
    authored = encoded_times(keys, rate)
    values = [key["value"] for key in keys]
    for left, right in zip(times, times[1:]):
        time = (left + right) / 2
        yield time, scalar_at(authored, values, time)


def compare_keyframes(times, values, keys, rate, error_limit):
    max_error = max(abs(value - expected) for value, expected in zip(values, delivered_samples(times, keys, rate), strict=True))
    require(max_error <= error_limit, "GLB lost or changed a declared facial weight")
    return max_error


def verify_weight_excursion(values, keys, neutral):
    """Distinguish a representable authored excursion from a delivered hold."""
    authored = {float32(key["value"]) for key in keys}
    low, high = min(values), max(values)
    changing = low != high
    require(len(authored) <= 1 or changing, "An authored facial weight excursion collapsed to a hold in the delivered animation")
    neutral = float32(neutral)
    active = low != neutral or high != neutral
    require(authored <= {neutral} or active, "An authored nonneutral shape target was flattened in the delivered animation")
    return active, changing


def verify_authored_weight_spans(times, values, keys, rate):
    """Bind authored shape poses and holds to their own delivered sampler spans."""
    _, indices = authored_key_indices(times, keys, rate)
    authored = [float32(key["value"]) for key in keys]
    require(all(values[index] == value for index, value in zip(indices, authored, strict=True)),
            "A delivered facial weight differs at its authored key time")
    require(all(value == authored[0] for value in values[:indices[0]])
            and all(value == authored[-1] for value in values[indices[-1] + 1:]),
            "Delivered facial animation adds movement outside its authored keys")
    for start, end, before, after in zip(indices[:-1], indices[1:], authored[:-1], authored[1:], strict=True):
        sign = after - before
        steps = zip(values[start:end], values[start + 1:end + 1], strict=True)
        if sign == 0.:
            require(all(left == right for left, right in steps), "Delivered facial animation adds movement to an authored hold")
        else:
            require(all((right - left) * sign >= 0. for left, right in steps), "Delivered facial animation reverses in an authored span")


def nearest(sorted_times, time):
    index = bisect_left(sorted_times, time)
    if index == 0:
        return 0
    if index == len(sorted_times) or time - sorted_times[index - 1] < sorted_times[index] - time:
        return index - 1
    return index


def quaternion_angle(reference, actual):
    require(isinstance(reference, (list, tuple)) and len(reference) == 4 and
            all(type(value) in (int, float) and math.isfinite(value) for value in reference),
            "GLB rotation reference is not normalized")
    reference_norm = math.sqrt(sum(v * v for v in reference))
    norm = math.sqrt(sum(v * v for v in actual))
    require(abs(norm - 1) <= 0.001 and abs(reference_norm - 1) <= 0.001, "GLB rotation is not normalized")
    dot = abs(sum(a * b for a, b in zip(reference, actual))) / (norm * reference_norm)
    return 2 * math.acos(min(1, dot))


def axis_quaternion(axis, radians):
    require(len(axis) == 3 and all(type(value) in (int, float) and math.isfinite(value) for value in axis)
            and abs(sum(value * value for value in axis) - 1) <= 1e-6, "Invalid calibrated bone axis")
    half = radians * 0.5
    return [*(value * math.sin(half) for value in axis), math.cos(half)]


def quaternion_product(left, right):
    x, y, z, w = left
    a, b, c, d = right
    return [w*a + x*d + y*c - z*b, w*b - x*c + y*d + z*a,
            w*c + x*b - y*a + z*d, w*d - x*a - y*b - z*c]


def normalize_quaternion(value):
    length = math.sqrt(sum(component * component for component in value))
    require(math.isfinite(length) and length > 1e-8, "Facial interpolation yielded an invalid quaternion")
    return [component / length for component in value]


def quaternion_midpoint(left, right):
    left, right = normalize_quaternion(left), normalize_quaternion(right)
    sign = -1 if sum(a * b for a, b in zip(left, right)) < 0 else 1
    return normalize_quaternion([a + sign * b for a, b in zip(left, right)])


def verify(document, binary, curves, bindings):
    require(bindings["rigFingerprint"] == curves["rigFingerprint"] and bindings["clock"] == curves["clock"] and
            bindings["clip"] == CLIP, "Facial binding and approved curves disagree")
    clips = [CLIP, bindings["bodyClip"]] if bindings.get("bodyClip") else [CLIP]
    verify_scene_clips(document, bindings.get("scene"), clips)
    require(0 < len(bindings["channels"]) <= 512, "Portable binding row budget exceeded")
    clip = animation(document, CLIP)
    commands = {channel["id"]: channel for channel in curves["channels"]}
    channels = {}
    for channel in clip.get("channels", []):
        target = channel["target"]
        identity = (target["node"], target["path"])
        require(identity not in channels, "Duplicate GLB animation target")
        channels[identity] = channel
    expected = {}
    for item in bindings["channels"]:
        kind = item["kind"]
        require(kind in {"shapeKeyWeight", "boneRotation"} and item["id"] in commands,
                "Facial binding lacks a corresponding owned curve")
        target = commands[item["id"]]["target"]
        require(item["name"] == target["name"] and kind == target["kind"],
                "Facial binding changed semantic target identity")
        if kind == "shapeKeyWeight":
            require(indexed(document["nodes"], item["node"], "morph node")["name"] == target["object"],
                    "GLB changed the owner of a reviewed shape target")
        else:
            require(item.get("axis") == target["axis"], "GLB binding changed the approved local axis")
        expected.setdefault((item["node"], "weights" if kind == "shapeKeyWeight" else "rotation"), []).append(item)
    require(set(channels) == set(expected) and {item["id"] for item in bindings["channels"]} == set(commands),
            "GLB clip lost a facial track or animates an unowned target")
    rate, length = curves["clock"]["rate"], int(curves["clock"]["length"])
    max_weight_error = 0.0
    max_rotation_error = 0.0
    for identity, items in expected.items():
        times, values, interpolation = track(document, binary, clip, channels[identity])
        require(interpolation == "LINEAR" and matching_time(times[0], 0, rate) and
                matching_time(times[-1], length / rate, rate),
                "Facial GLB clip duration or interpolation differs from the approved clock")
        if identity[1] == "weights":
            width, by_target = verify_weight_ownership(document, items, values, len(times), strict=True)
            for target, entries in by_target.items():
                scalar = [value[0] for value in values[target::width]]
                curve = commands[entries[0]["id"]]
                max_weight_error = max(max_weight_error,
                    compare_keyframes(times, scalar, curve["keys"], rate, 0.001))
                verify_weight_excursion(scalar, curve["keys"], curve["neutral"])
                verify_authored_weight_spans(times, scalar, curve["keys"], rate)
        else:
            require(len(items) == 1, "A jaw rotation has multiple owners")
            item = items[0]
            require(indexed(document["nodes"], item["node"], "bone")["name"] == item["name"],
                    "GLB bone binding changed")
            keys = commands[item["id"]]["keys"]
            signed_spans(keys)
            reference = document["nodes"][item["node"]].get("rotation", [0, 0, 0, 1])
            require(quaternion_angle(reference, item["neutralQuaternion"]) < 1e-5,
                    "GLB rest rotation differs from the reviewed bone binding")
            for actual, angle in zip(values, delivered_samples(times, keys, rate), strict=True):
                # The Blender 4.5 exporter applies the bone's local bind rotation on
                # the left. The source pose axis remains local to that bind basis.
                orientation = quaternion_product(reference, axis_quaternion(item["axis"], angle))
                error = quaternion_angle(orientation, actual)
                max_rotation_error = max(max_rotation_error, math.degrees(error))
            for left, right, (_, angle) in zip(values[:-1], values[1:], midpoint_samples(times, keys, rate), strict=True):
                orientation = quaternion_product(reference, axis_quaternion(item["axis"], angle))
                error = quaternion_angle(orientation, quaternion_midpoint(left, right))
                max_rotation_error = max(max_rotation_error, math.degrees(error))
            require(max_rotation_error <= 0.25, "GLB lost or changed the signed orientation of a facial bone")
    if bindings.get("bodyClip"):
        body = animation(document, bindings["bodyClip"])
        body_weights = {channel["target"]["node"] for channel in body["channels"]
                        if channel["target"]["path"] == "weights"}
        require(not any(node in body_weights and kind == "weights" for node, kind in expected),
                "The selected body action already owns a facial morph node")
        require(body_signature(document, binary, bindings["bodyClip"]) == bindings["bodyClipSha256"],
                "Previously reviewed body animation changed")
    return {"faceChannels": len(channels), "maxWeightError": max_weight_error,
            "maxRotationTravelErrorDegrees": max_rotation_error, "bodyPreserved": bool(bindings.get("bodyClip"))}
