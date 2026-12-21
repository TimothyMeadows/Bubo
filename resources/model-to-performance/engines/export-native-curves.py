"""Decode a sealed performance into an engine-importable, face-only curve document."""

import argparse
from hashlib import sha256
import json
from pathlib import Path
import re
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "blender"))
from performance_glb import (
    MAX_GLB, animation, decode_glb, indexed, matching_time, quaternion_angle, require, track,
    verify_scene_clips, verify_weight_ownership,
)


FILES = {"package.json", "performance.glb", "bindings.json"}
HEX = re.compile(r"[a-f0-9]{64}\Z")
TICK = re.compile(r"0|[1-9][0-9]{0,18}")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate metadata field " + key)
        result[key] = value
    return result


def document(raw):
    def reject_constant(value):
        raise ValueError("Nonfinite JSON constant " + value)
    return json.loads(raw, object_pairs_hook=unique_object, parse_constant=reject_constant)


def read_file(path, limit, expected, size=None):
    require(not path.is_symlink() and path.is_file(), "Package artifact must be a regular unlinked file")
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    require(0 < len(data) <= limit and (size is None or len(data) == size)
            and HEX.fullmatch(expected or "") and sha256(data).hexdigest() == expected,
            "Artifact length or digest differs from the reviewed package")
    return data


def decode(package_dir, digest):
    require(not package_dir.is_symlink() and package_dir.is_dir(), "Expected a sealed package directory")
    require({entry.name for entry in package_dir.iterdir()} == FILES, "Incomplete or excessive runtime inventory")
    package = document(read_file(package_dir / "package.json", 1048576, digest))
    require(package.get("schemaVersion") == "hephaera-performance-package/v1"
            and HEX.fullmatch(package.get("rigFingerprint", "")), "Invalid performance package identity")
    audio = package.get("audio")
    rate, end = package["clock"]["rate"], package["clock"]["length"]
    require(type(rate) is int and 0 < rate <= 1_000_000_000 and TICK.fullmatch(end)
            and 0 < int(end) <= 3600 * rate, "Invalid package clock")
    if audio is not None:
        require(set(audio) == {"assetId", "playableStart", "playableEnd"}
                and isinstance(audio["assetId"], str) and bool(audio["assetId"].strip())
                and TICK.fullmatch(audio["playableStart"]) and TICK.fullmatch(audio["playableEnd"])
                and int(audio["playableEnd"]) - int(audio["playableStart"]) == int(end),
                "Invalid separate audio interval")

    def artifact(item, name, limit):
        require(set(item) == {"path", "sha256", "bytes"} and item["path"] == name
                and type(item["bytes"]) is int, "Invalid sealed artifact identity")
        return read_file(package_dir / name, limit, item["sha256"], item["bytes"])

    bindings = document(artifact(package["bindings"], "bindings.json", 1048576))
    require(bindings.get("schemaVersion") == "bubo-performance-blender-bindings/v1"
            and all(bindings[key] == package[key] for key in ("clock", "rigFingerprint", "clip", "channels")),
            "Bindings differ from the reviewed seal")
    gltf, binary = decode_glb(artifact(package["glb"], "performance.glb", MAX_GLB))
    admitted_clips = [package["clip"]]
    if bindings.get("bodyClip") is not None:
        admitted_clips.append(bindings["bodyClip"])
    verify_scene_clips(gltf, bindings.get("scene"), admitted_clips)
    face = animation(gltf, package["clip"])
    channels = {}
    for channel in face["channels"]:
        identity = (channel["target"]["node"], channel["target"]["path"])
        require(identity not in channels and identity[1] in {"rotation", "weights"}, "Unowned or duplicate face track")
        channels[identity] = channel
    require(0 < len(bindings["channels"]) <= 512 and 0 < len(channels) <= 512, "Too many track bindings")
    morph_bindings, morph_widths = {}, {}
    for binding in bindings["channels"]:
        if binding["kind"] == "shapeKeyWeight":
            morph_bindings.setdefault(binding["node"], []).append(binding)
    selected, samples, result = set(), {}, []
    duration = int(end) / rate
    key_budget = 1200000  # Preserve repeated split-primitive bindings as distinct receiver targets.
    for binding in bindings["channels"]:
        kind = binding["kind"]
        require(kind in {"shapeKeyWeight", "boneRotation"}, "Unsupported binding kind")
        morph = kind == "shapeKeyWeight"
        node_index = binding["node"]
        node = indexed(gltf["nodes"], node_index, "face node")
        require(isinstance(node.get("name"), str) and node["name"], "Owned track requires its exported node name")
        target = (node_index, "weights" if morph else "rotation")
        identity = (target, binding.get("primitive"), binding.get("targetIndex"))
        require(identity not in selected and target in channels, "Ambiguous or missing owned channel")
        selected.add(identity)
        if target not in samples:
            times, values, interpolation = track(gltf, binary, face, channels[target])
            require(len(times) >= 2 and interpolation == "LINEAR" and matching_time(times[0], 0, rate)
                    and matching_time(times[-1], duration, rate) and (len(times) == 2 or times[-2] < duration),
                    "Invalid endpoint or interpolation in the sealed face keys")
            times[0], times[-1] = 0.0, duration
            samples[target] = (times, values)
            if morph:
                morph_widths[node_index], _ = verify_weight_ownership(
                    gltf, morph_bindings[node_index], values, len(times))
        times, values = samples[target]
        key_budget -= len(times)
        require(key_budget >= 0, "Excessive face keys in the sealed clip")
        common = {"id": binding["id"], "kind": kind, "node": node_index, "nodeName": node["name"],
                  "name": binding["name"], "times": times}
        if morph:
            index = binding["targetIndex"]
            width = morph_widths[node_index]
            weights = [row[0] for row in values[index::width]]
            lo, hi, neutral = binding["min"], binding["max"], binding["neutral"]
            require(-10 <= lo <= neutral <= hi <= 10 and all(lo - 1e-6 <= value <= hi + 1e-6 for value in weights),
                    "Morph values exceed the admitted target range")
            common.update(primitive=binding["primitive"], targetIndex=index, neutral=neutral,
                          minimum=lo, maximum=hi, weights=weights)
        else:
            neutral = binding["neutralQuaternion"]
            require(node["name"] == binding["name"] and
                    quaternion_angle(node.get("rotation", [0, 0, 0, 1]), neutral) < 1e-5,
                    "Bone or local rest orientation has changed")
            for value in values:
                quaternion_angle(neutral, value)
            common.update(neutralQuaternion=neutral, rotations=[component for value in values for component in value])
        result.append(common)
    require(set(samples) == set(channels), "The sealed clip contains an unowned track")
    return {"schemaVersion": "hephaera-performance-native-curves/v1", "packageSha256": digest,
            "rigFingerprint": package["rigFingerprint"], "clip": package["clip"], "clock": package["clock"],
            "audio": audio, "channels": result}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", type=Path, required=True)
    parser.add_argument("--package-sha256", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        data = decode(args.package, args.package_sha256)
        require(not args.output.resolve().is_relative_to(args.package.resolve()),
                "Keep converted data outside the sealed input inventory")
        encoded = (json.dumps(data, separators=(",", ":"), allow_nan=False) + "\n").encode()
        with args.output.open("xb") as stream:
            stream.write(encoded)
    except (OSError, ValueError, TypeError, KeyError, IndexError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
