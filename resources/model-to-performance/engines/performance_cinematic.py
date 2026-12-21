"""Immutable cinematic assembly of a verified glTF face clip and body action."""

from fractions import Fraction
from hashlib import sha256
import json
from math import ceil
import re

from performance_glb import (
    MAX_GLB, animation, body_signature, decode_glb, indexed, matching_time, require, track_times, write_glb,
)

CINEMATIC = "PerformanceCinematic"
ARTIFACT = "cinematic.glb"
MANIFEST = "cinematic.json"
SOURCE_MARKERS = "bubo-performance-cinematic-markers/v1"
MAX_CINEMATIC_TRACKS = 1024
MAX_ACCESSOR_ROWS = 1_200_000
MAX_SECONDS = 600
ID = re.compile(r"[a-z0-9][a-z0-9_.-]{0,79}\Z")
TICK = re.compile(r"0|[1-9][0-9]{0,18}")


def weights_width(document, node):
    mesh = indexed(document["meshes"], node.get("mesh"), "body morph mesh")
    widths = {len(primitive.get("targets", ())) for primitive in mesh["primitives"]}
    require(len(widths) == 1 and next(iter(widths)) > 0, "Body animation has inconsistent morph target widths")
    return next(iter(widths))


def collect_tracks(document, binary, body, face):
    require(0 < len(body["channels"]) and len(body["channels"]) + len(face["channels"]) <= MAX_CINEMATIC_TRACKS,
            "Unsupported cinematic track count")
    channels, samplers, targets = [], [], set()
    row_budget = MAX_ACCESSOR_ROWS
    body_end = 0.0
    for clip in (body, face):
        require(not clip.get("extensions"), "Extended animation playback cannot be composed")
        for track in clip["channels"]:
            target = track["target"]
            node = indexed(document["nodes"], target.get("node"), "cinematic node")
            property_name = target.get("path")
            require(set(target) == {"node", "path"} and not track.get("extensions")
                    and property_name in {"translation", "rotation", "scale", "weights"},
                    "Unsupported cinematic target")
            route = (target["node"], property_name)
            require(route not in targets, "Body and face have overlapping or duplicate glTF target writes")
            targets.add(route)
            sampler = indexed(clip["samplers"], track.get("sampler"), "cinematic sampler")
            interpolation = sampler.get("interpolation", "LINEAR")
            require(not sampler.get("extensions") and interpolation in {"LINEAR", "STEP", "CUBICSPLINE"},
                    "Unsupported cinematic sampler")
            inputs, outputs = [indexed(document["accessors"], sampler.get(key), "cinematic accessor")
                               for key in ("input", "output")]
            sample_count, value_count = inputs["count"], outputs["count"]
            width = weights_width(document, node) if property_name == "weights" else 1
            require(type(sample_count) is int and sample_count > 0 and type(value_count) is int
                    and value_count == sample_count * width * (3 if interpolation == "CUBICSPLINE" else 1),
                    "Cinematic accessor counts disagree with the target")
            row_budget -= sample_count + value_count
            require(row_budget >= 0, "Too many cinematic animation accessor rows")
            if clip is body:
                body_end = max(body_end, track_times(document, binary, sampler["input"])[-1])
            channels.append({"sampler": len(samplers), "target": target})
            samplers.append({"input": sampler["input"], "output": sampler["output"], "interpolation": interpolation})
    require(0 < body_end <= MAX_SECONDS, "Cinematic body duration is outside the supported bounds")
    return channels, samplers, body_end


def checked_markers(value, clip, signature, rate, endpoint):
    require(isinstance(value, dict) and set(value) == {"schemaVersion", "bodyClip", "bodyClipSha256", "rate", "markers"}
            and value["schemaVersion"] == SOURCE_MARKERS and value["bodyClip"] == clip
            and value["bodyClipSha256"] == signature and type(value["rate"]) is int and value["rate"] == rate,
            "Body marker inventory must bind the same action and master clock")
    markers, seen = value["markers"], set()
    require(isinstance(markers, list) and len(markers) <= 1024, "Unsupported body marker inventory size")
    previous = 0
    for marker in markers:
        require(isinstance(marker, dict) and set(marker) == {"id", "name", "tick"}
                and isinstance(marker["id"], str) and ID.fullmatch(marker["id"])
                and isinstance(marker["name"], str) and 0 < len(marker["name"]) <= 128
                and all(ord(char) >= 32 and ord(char) != 127 for char in marker["name"])
                and isinstance(marker["tick"], str) and TICK.fullmatch(marker["tick"]), "Invalid body action marker")
        tick = int(marker["tick"])
        require(marker["id"] not in seen and previous <= tick <= endpoint, "Duplicate, unsorted or out-of-range body marker")
        seen.add(marker["id"])
        previous = tick
    return markers


def assemble(package, bindings, document, binary, package_digest, markers, marker_digest, policy):
    face = animation(document, package["clip"])
    body_name = bindings.get("bodyClip")
    require(isinstance(body_name, str) and body_name and body_name not in {CINEMATIC, package["clip"]},
            "Cinematic assembly requires a separately verified body clip")
    require(not any("uri" in item for collection in ("buffers", "images") for item in document.get(collection, ())),
            "Cinematic GLB must embed its complete media closure")
    body = animation(document, body_name)
    channels, samplers, body_seconds = collect_tracks(document, binary, body, face)
    signature = body_signature(document, binary, body_name)
    require(signature == bindings.get("bodyClipSha256"), "Body action bytes differ from the verified binding")
    rate = package["clock"]["rate"]
    face_ticks = int(package["clock"]["length"])
    require(face_ticks <= MAX_SECONDS * rate, "Cinematic face duration is outside the supported bounds")
    require(policy in {"same-duration", "hold-shorter"}, "Select an explicit cinematic duration policy")
    aligned = matching_time(body_seconds, face_ticks / rate, rate)
    require(policy == "hold-shorter" or aligned, "The same-duration policy requires aligned body and face endpoints")
    body_ticks = face_ticks if aligned else ceil(Fraction(body_seconds) * rate)
    marks = checked_markers(markers, body_name, signature, rate, body_ticks)
    clip = {"name": CINEMATIC, "channels": channels, "samplers": samplers}
    combined = {**document, "animations": [*document["animations"], clip]}
    report = {"schemaVersion": "bubo-performance-cinematic/v1", "packageSha256": package_digest,
              "rigFingerprint": package["rigFingerprint"], "faceClip": package["clip"], "bodyClip": body_name,
              "bodyClipSha256": signature, "markerInventorySha256": marker_digest, "markers": marks, "clip": CINEMATIC,
              "clock": {"rate": rate, "length": str(max(body_ticks, face_ticks))}, "audio": package.get("audio"),
              "timing": {"policy": policy, "bodyEndTick": str(body_ticks), "faceEndTick": str(face_ticks),
                         "bodyGlbEndSeconds": body_seconds}}
    return combined, binary, report


def verify_glb(raw, document, binary):
    actual, actual_binary = decode_glb(raw)
    require(actual == document and actual_binary == binary,
            "Cinematic GLB changed the admitted sampler references, original animation or binary payload")


def write_output(output, document, binary, report):
    output.mkdir()
    glb = output / ARTIFACT
    write_glb(glb, document, binary)
    with glb.open("rb") as stream:
        raw = stream.read(MAX_GLB + 1)
    verify_glb(raw, document, binary)
    descriptor = {**report, "glb": {"path": ARTIFACT, "bytes": len(raw), "sha256": sha256(raw).hexdigest()}}
    encoded = (json.dumps(descriptor, separators=(",", ":"), allow_nan=False) + "\n").encode()
    with (output / MANIFEST).open("xb") as stream:
        stream.write(encoded)
    return sha256(encoded).hexdigest()


def check_output(output, document, binary, report, digest, read_file, decode_json):
    require(not output.is_symlink() and output.is_dir() and {item.name for item in output.iterdir()} == {ARTIFACT, MANIFEST},
            "Invalid cinematic output inventory")
    metadata = decode_json(read_file(output / MANIFEST, 1048576, digest))
    glb = metadata.pop("glb")
    require(metadata == report and set(glb) == {"path", "bytes", "sha256"} and glb["path"] == ARTIFACT
            and type(glb["bytes"]) is int, "Cinematic timing, marker or source receipt changed")
    verify_glb(read_file(output / ARTIFACT, MAX_GLB, glb["sha256"], glb["bytes"]), document, binary)
