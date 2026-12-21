"""CPU tests for native engine curve extraction from exact sealed GLB bytes."""

from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
BASE = ROOT / "resources/model-to-performance"
sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("native_curves", BASE / "engines/export-native-curves.py")
native_curves = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_curves)
from performance_glb import write_glb


def fixture_directory():
    directory = ROOT / ".bubo/test-temp"
    directory.mkdir(parents=True, exist_ok=True)
    return tempfile.TemporaryDirectory(prefix="native-curves-", dir=directory)


def put(file, value):
    file.write_bytes(json.dumps(value, separators=(",", ":")).encode())


def seal(directory):
    bindings = json.loads((directory / "bindings.json").read_bytes())

    def identity(name):
        raw = (directory / name).read_bytes()
        return {"path": name, "sha256": sha256(raw).hexdigest(), "bytes": len(raw)}

    package = {key: bindings[key] for key in ("rigFingerprint", "clock", "clip", "channels")}
    package.update(schemaVersion="hephaera-performance-package/v1", glb=identity("performance.glb"),
                   bindings=identity("bindings.json"))
    file = directory / "package.json"
    put(file, package)
    return sha256(file.read_bytes()).hexdigest()


def build(directory, wrong_sample=False, missing_primitive=False, extra_scene=False,
          clock_rate=1_000_000_000, clock_length=1_000_000_000):
    document = {
        "scene": 0, "scenes": [{"name": "Scene", "nodes": [0, 1]}],
        "nodes": [{"name": "Face", "mesh": 0}, {"name": "Jaw"}],
        "meshes": [{
            "weights": [0.1, 0.3], "extras": {"targetNames": ["WinkLeft", "BodySupport"]},
            "primitives": [{"targets": [{}, {}]}, {"targets": [{}, {}]}],
        }],
        "bufferViews": [{"buffer": 0, "byteLength": 12}, {"buffer": 0, "byteOffset": 12, "byteLength": 24},
                        {"buffer": 0, "byteOffset": 36, "byteLength": 48}],
        "accessors": [{"bufferView": index, "componentType": 5126, "count": count, "type": kind}
                      for index, count, kind in [(0, 3, "SCALAR"), (1, 6, "SCALAR"), (2, 3, "VEC4")]],
        "animations": [{"name": "PerformanceFace", "samplers": [{"input": 0, "output": 1}, {"input": 0, "output": 2}],
                        "channels": [{"sampler": 0, "target": {"node": 0, "path": "weights"}},
                                     {"sampler": 1, "target": {"node": 1, "path": "rotation"}}]}],
    }
    if extra_scene:
        document["scenes"].append({"name": "OtherScene", "nodes": []})
    end = clock_length / clock_rate
    binary = struct.pack("<21f", 0, end / 2, end, 0.1, 0.3, 0.8, 0.7 if wrong_sample else 0.3, 0.1, 0.3,
                         0, 0, 0, 1, 0.6, 0, 0, 0.8, 0, 0, 0, 1)
    bindings = [{"id": "lid.left", "kind": "shapeKeyWeight", "node": 0, "primitive": primitive,
                 "targetIndex": 0, "name": "WinkLeft", "neutral": 0.1, "min": 0.1, "max": 0.8}
                for primitive in range(1 if missing_primitive else 2)]
    bindings.append({"id": "jaw.open", "kind": "boneRotation", "node": 1, "name": "Jaw",
                     "neutralQuaternion": [0, 0, 0, 1]})
    put(directory / "bindings.json", {
        "schemaVersion": "bubo-performance-blender-bindings/v1", "rigFingerprint": "f" * 64,
        "clock": {"rate": clock_rate, "length": str(clock_length)}, "clip": "PerformanceFace", "channels": bindings,
        "scene": {"name": "Scene", "nodes": ["Face", "Jaw"]},
    })
    write_glb(directory / "performance.glb", document, binary)
    return seal(directory)


class NativeCurves(unittest.TestCase):
    def test_sealed_binding_mask_and_clock(self):
        with fixture_directory() as temporary:
            directory = Path(temporary)
            digest = build(directory)
            result = native_curves.decode(directory, digest)
            self.assertEqual(result["packageSha256"], digest)
            self.assertEqual(result["clock"]["length"], "1000000000")
            self.assertEqual([entry["kind"] for entry in result["channels"]],
                             ["shapeKeyWeight", "shapeKeyWeight", "boneRotation"])
            self.assertEqual(result["channels"][1]["primitive"], 1)
            self.assertAlmostEqual(result["channels"][1]["weights"][1], 0.8)
            self.assertAlmostEqual(result["channels"][2]["rotations"][4], 0.6)

    def test_morph_ownership(self):
        for bad, kwargs in [("unowned", {"wrong_sample": True}), ("primitive", {"missing_primitive": True})]:
            with self.subTest(bad=bad), fixture_directory() as temporary:
                directory = Path(temporary)
                digest = build(directory, **kwargs)
                with self.assertRaisesRegex(ValueError, bad):
                    native_curves.decode(directory, digest)

    def test_unapproved_scene_fails_even_when_the_packaging_digest_matches(self):
        with fixture_directory() as temporary:
            directory = Path(temporary)
            digest = build(directory, extra_scene=True)
            with self.assertRaisesRegex(ValueError, "outside the admitted actor"):
                native_curves.decode(directory, digest)

    def test_glb_float32_endpoint_is_projected_to_exact_receiver_time(self):
        with fixture_directory() as temporary:
            directory = Path(temporary)
            digest = build(directory, clock_rate=48_000, clock_length=24_580_800)
            for channel in native_curves.decode(directory, digest)["channels"]:
                self.assertEqual(channel["times"][-1], 512.1)
                self.assertEqual(channel["times"][0], 0)

    def test_bytes_and_extra_inventory(self):
        with fixture_directory() as temporary:
            directory = Path(temporary)
            digest = build(directory)
            with self.assertRaisesRegex(ValueError, "digest"):
                native_curves.decode(directory, "0" * 64)
            (directory / "private.wav").write_bytes(b"private fixture")
            with self.assertRaisesRegex(ValueError, "inventory"):
                native_curves.decode(directory, digest)
            (directory / "private.wav").unlink()
            with (directory / "performance.glb").open("ab") as stream:
                stream.write(b"extra")
            with self.assertRaisesRegex(ValueError, "digest"):
                native_curves.decode(directory, digest)


if __name__ == "__main__":
    unittest.main(verbosity=2)
