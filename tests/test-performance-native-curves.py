"""CPU tests for native engine curve extraction from exact sealed GLB bytes."""

from fractions import Fraction
from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
BASE = ROOT / "resources/model-to-performance"
sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("native_curves", BASE / "engines/export-native-curves.py")
native_curves = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native_curves)
from performance_glb import body_signature, float32, read_glb, write_glb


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


class CinematicAssembly(unittest.TestCase):
    def setUp(self):
        self.temporary = fixture_directory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.source = self.root / "package"
        self.source.mkdir()
        self.output = self.root / "take"
        self.markers = self.root / "markers.json"

    def make_package(self, body_end, overlap=False, stale_signature=False, clock_rate=24_000):
        build(self.source, clock_rate=clock_rate, clock_length=clock_rate)
        glb = self.source / "performance.glb"
        document, binary = read_glb(glb)
        document["nodes"].append({"name": "HandWithProp"})
        document["scenes"][0]["nodes"].append(2)
        data = bytes(binary) + struct.pack("<12f", 0, body_end / 2, body_end, 0, 0, 0, 0, .4, 0, 0, 0, 0)
        document["bufferViews"].extend([{"buffer": 0, "byteOffset": len(binary), "byteLength": 12},
                                        {"buffer": 0, "byteOffset": len(binary) + 12, "byteLength": 36}])
        document["accessors"].extend([{"bufferView": 3, "componentType": 5126, "count": 3, "type": "SCALAR"},
                                      {"bufferView": 4, "componentType": 5126, "count": 3, "type": "VEC3"}])
        sampler = {"input": 3, "output": 4}
        target = {"node": 2, "path": "translation"}
        if overlap:
            sampler, target = {"input": 0, "output": 2}, {"node": 1, "path": "rotation"}
        document["animations"].append({"name": "Body", "samplers": [sampler],
                                       "channels": [{"sampler": 0, "target": target}], "extras": {"preserved": True}})
        glb.unlink()
        write_glb(glb, document, data)
        signature = body_signature(document, data, "Body")
        binding = self.source / "bindings.json"
        bindings = json.loads(binding.read_bytes())
        bindings["scene"]["nodes"].append("HandWithProp")
        bindings.update(bodyClip="Body", bodyClipSha256="0" * 64 if stale_signature else signature)
        put(binding, bindings)
        self.package_digest = seal(self.source)
        put(self.markers, {"schemaVersion": "bubo-performance-cinematic-markers/v1", "bodyClip": "Body",
                           "bodyClipSha256": signature, "rate": clock_rate,
                           "markers": [{"id": "hold-prop", "name": "Hold Prop", "tick": "12000"}]})

    def invoke(self, policy, *flags):
        return subprocess.run([sys.executable, str(BASE / "engines/export-native-curves.py"),
                               "--package", str(self.source), "--package-sha256", self.package_digest,
                               "--cinematic-policy", policy, "--body-markers", str(self.markers),
                               "--body-markers-sha256", sha256(self.markers.read_bytes()).hexdigest(),
                               "--output", str(self.output), *flags], capture_output=True, text=True, timeout=20)

    def test_copy_retains_both_actions_and_declared_markers(self):
        self.make_package(2)
        package = self.source / "package.json"
        audio = {"assetId": "approved-forge-line", "playableStart": "600", "playableEnd": "24600"}
        put(package, {**json.loads(package.read_bytes()), "audio": audio})
        self.package_digest = sha256(package.read_bytes()).hexdigest()
        original = {path.name: path.read_bytes() for path in self.source.iterdir()}
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["clock"], {"rate": 24_000, "length": "48000"})
        self.assertEqual(receipt["timing"]["faceEndTick"], "24000")
        self.assertEqual(receipt["audio"], audio)
        self.assertEqual(receipt["markers"], [{"id": "hold-prop", "name": "Hold Prop", "tick": "12000"}])
        self.assertEqual(original, {path.name: path.read_bytes() for path in self.source.iterdir()})
        source, binary = read_glb(self.source / "performance.glb")
        derived, copied_binary = read_glb(self.output / "cinematic.glb")
        combined = derived["animations"].pop()
        self.assertEqual((derived, copied_binary), (source, binary))
        self.assertEqual(combined["name"], "PerformanceCinematic")
        self.assertEqual([track["target"]["path"] for track in combined["channels"]], ["translation", "weights", "rotation"])
        self.assertEqual([(sampler["input"], sampler["output"]) for sampler in combined["samplers"]], [(3, 4), (0, 1), (0, 2)])
        check = self.invoke("hold-shorter", "--verify-cinematic-sha256", result.stdout.strip())
        self.assertEqual(check.returncode, 0, check.stderr)
        extra = self.output / "unexpected.bin"
        extra.write_bytes(b"unexpected")
        self.assertIn("output inventory", self.invoke("hold-shorter", "--verify-cinematic-sha256", result.stdout.strip()).stderr)
        extra.unlink()
        with (self.output / "cinematic.glb").open("ab") as stream:
            stream.write(b"changed")
        self.assertIn("digest", self.invoke("hold-shorter", "--verify-cinematic-sha256", result.stdout.strip()).stderr)

    def test_same_duration_and_explicit_unequal_policy(self):
        self.make_package(1)
        result = self.invoke("same-duration")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads((self.output / "cinematic.json").read_bytes())["clock"]["length"], "24000")
        self.assertNotEqual(self.invoke("same-duration").returncode, 0)

    def test_different_duration_rejected_before_outputs(self):
        self.make_package(2)
        self.assertIn("aligned body and face endpoints", self.invoke("same-duration").stderr)
        self.assertFalse(self.output.exists())

    def test_conflicting_target_rejected_even_with_valid_body_signature(self):
        self.make_package(1, overlap=True)
        self.assertIn("overlapping", self.invoke("same-duration").stderr)
        self.assertFalse(self.output.exists())

    def test_changed_body_signature_rejected_even_with_valid_portable_inventory(self):
        self.make_package(1, stale_signature=True)
        self.assertIn("Body action bytes", self.invoke("same-duration").stderr)
        self.assertFalse(self.output.exists())

    def test_marker_ancestry_and_position(self):
        self.make_package(1)
        original = json.loads(self.markers.read_bytes())
        put(self.markers, {**original, "bodyClipSha256": "1" * 64})
        self.assertIn("same action and master clock", self.invoke("same-duration").stderr)
        put(self.markers, {**original, "markers": [{**original["markers"][0], "tick": "24001"}]})
        self.assertIn("out-of-range body marker", self.invoke("same-duration").stderr)
        self.assertFalse(self.output.exists())

    def test_fractional_fps_body_snaps_to_the_exact_tick_and_rejects_a_later_marker(self):
        self.make_package(2.002)
        original = json.loads(self.markers.read_bytes())
        marker = original["markers"][0]
        put(self.markers, {**original, "markers": [{**marker, "tick": "48048"}]})
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertGreater(receipt["timing"]["bodyGlbEndSeconds"], 2.002)
        self.assertEqual(receipt["timing"]["bodyEndTick"], "48048")
        self.assertEqual(receipt["clock"]["length"], "48048")

        self.output = self.root / "outside-body"
        put(self.markers, {**original, "markers": [{**marker, "tick": "48049"}]})
        rejected = self.invoke("hold-shorter")
        self.assertIn("out-of-range body marker", rejected.stderr)
        self.assertFalse(self.output.exists())

    def test_off_grid_body_ceil_for_duration_does_not_admit_a_later_marker(self):
        self.make_package(2.00202)
        original = json.loads(self.markers.read_bytes())
        marker = original["markers"][0]
        put(self.markers, {**original, "markers": [{**marker, "tick": "48049"}]})
        self.assertIn("out-of-range body marker", self.invoke("hold-shorter").stderr)
        self.assertFalse(self.output.exists())
        put(self.markers, {**original, "markers": [{**marker, "tick": "48048"}]})
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["timing"]["bodyEndTick"], "48049")
        self.assertEqual(receipt["clock"]["length"], "48049")

    def test_float32_predecessor_excludes_the_next_tick_from_body_markers(self):
        self.make_package(1 - 2 ** -24)
        inventory = json.loads(self.markers.read_bytes())
        inventory["markers"][0]["tick"] = "24000"
        put(self.markers, inventory)
        rejected = self.invoke("hold-shorter")
        self.assertIn("out-of-range body marker", rejected.stderr)
        self.assertNotEqual(rejected.returncode, 0)
        self.assertFalse(self.output.exists())

        inventory["markers"][0]["tick"] = "23999"
        put(self.markers, inventory)
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["timing"]["bodyEndTick"], "24000")
        self.assertEqual(receipt["markers"], inventory["markers"])

    def test_float32_successor_keeps_the_previous_marker_and_ceils_the_body_duration(self):
        self.make_package(1 + 2 ** -23)
        inventory = json.loads(self.markers.read_bytes())
        inventory["markers"][0]["tick"] = "24000"
        put(self.markers, inventory)
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["timing"]["bodyEndTick"], "24001")
        self.assertEqual(receipt["clock"]["length"], "24001")
        self.assertEqual(receipt["markers"], inventory["markers"])

    def test_invalid_body_endpoints_fail_before_writing_outputs(self):
        self.make_package(1)
        path = self.source / "performance.glb"
        model, original = read_glb(path)
        body = model["animations"][-1]
        input_index, output_index = [body["samplers"][0][key] for key in ("input", "output")]
        offset = model["bufferViews"][model["accessors"][input_index]["bufferView"]]["byteOffset"]
        model["accessors"][input_index]["count"] = model["accessors"][output_index]["count"] = 1
        for endpoint, error in [(-0.0, "Cinematic body duration"), (0.0, "Cinematic body duration"),
                                (-1.0, "Invalid animation times"), (600.5, "Cinematic body duration"),
                                (float("inf"), "Nonfinite animation value"), (float("nan"), "Nonfinite animation value")]:
            with self.subTest(endpoint=endpoint):
                binary = bytearray(original)
                struct.pack_into("<f", binary, offset, endpoint)
                path.unlink()
                write_glb(path, model, binary)
                self.package_digest = seal(self.source)
                result = self.invoke("hold-shorter")
                self.assertIn(error, result.stderr)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(self.output.exists())

    def reject_ambiguous_body(self, frame, expected, rounded):
        body_seconds = float(Fraction(frame * 1001, 30_000))
        self.assertEqual(Fraction(frame * 1001 * 24_000, 30_000), expected)
        self.assertEqual(Fraction(float32(body_seconds)) * 24_000, Fraction(rounded))
        self.make_package(body_seconds)
        inventory = json.loads(self.markers.read_bytes())
        inventory["markers"][0]["tick"] = str(expected)
        put(self.markers, inventory)
        result = self.invoke("hold-shorter")
        self.assertIn("adjacent master ticks share the same glTF float32 timestamp", result.stderr)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_long_body_rejects_indistinguishable_tick_after_rounded_up_timestamp(self):
        self.reject_ambiguous_body(15_360, 12_300_288, "12300288.57421875")

    def test_long_body_rejects_indistinguishable_tick_before_rounded_down_timestamp(self):
        self.reject_ambiguous_body(15_345, 12_288_276, "12288275.390625")

    def test_long_unambiguous_body_retains_its_terminal_marker(self):
        frame, expected = 15_390, 12_324_312
        self.make_package(float(Fraction(frame * 1001, 30_000)))
        inventory = json.loads(self.markers.read_bytes())
        inventory["markers"][0]["tick"] = str(expected)
        put(self.markers, inventory)
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["timing"]["bodyEndTick"], str(expected))
        self.assertEqual(receipt["markers"], inventory["markers"])

    def test_even_binary32_endpoint_includes_a_tied_adjacent_tick(self):
        rate = 131_072
        self.assertEqual(float32(128 + 1 / rate), 128)
        self.make_package(128, clock_rate=rate)
        result = self.invoke("hold-shorter")
        self.assertIn("adjacent master ticks share the same glTF float32 timestamp", result.stderr)
        self.assertFalse(self.output.exists())

    def test_odd_binary32_endpoint_excludes_both_tied_adjacent_ticks(self):
        rate = 131_072
        body_seconds = 128 + 2 / rate
        self.assertEqual(float32(body_seconds - 1 / rate), 128)
        self.assertEqual(float32(body_seconds + 1 / rate), 128 + 4 / rate)
        self.make_package(body_seconds, clock_rate=rate)
        result = self.invoke("hold-shorter")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = json.loads((self.output / "cinematic.json").read_bytes())
        self.assertEqual(receipt["timing"]["bodyEndTick"], str(128 * rate + 2))

    def put_supplementary_markers(self):
        markers = [{"id": f"marker-{index}", "name": "\U0001f528" * 127 + chr(0x1F300 + index),
                    "tick": str(index)} for index in range(1024)]
        inventory = json.loads(self.markers.read_bytes())
        self.markers.write_bytes(json.dumps({**inventory, "markers": markers},
                                           ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
        self.assertLess(self.markers.stat().st_size, 1024 * 1024)
        return markers

    def test_largest_marker_inventory_with_supplementary_names_can_verify_its_receipt(self):
        self.make_package(1)
        markers = self.put_supplementary_markers()
        result = self.invoke("same-duration")
        self.assertEqual(result.returncode, 0, result.stderr)
        receipt = (self.output / "cinematic.json").read_bytes()
        self.assertLessEqual(len(receipt), 1024 * 1024)
        self.assertEqual(json.loads(receipt)["markers"], markers)
        check = self.invoke("same-duration", "--verify-cinematic-sha256", result.stdout.strip())
        self.assertEqual(check.returncode, 0, check.stderr)

    def test_oversized_utf8_receipt_is_rejected_before_creating_outputs(self):
        self.make_package(1)
        self.put_supplementary_markers()
        package = self.source / "package.json"
        audio = {"assetId": "a" * 600_000, "playableStart": "0", "playableEnd": "24000"}
        put(package, {**json.loads(package.read_bytes()), "audio": audio})
        self.package_digest = sha256(package.read_bytes()).hexdigest()
        result = self.invoke("same-duration")
        self.assertIn("receipt exceeds the supported UTF-8 byte budget", result.stderr)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_rehashed_boolean_cannot_replace_the_numeric_body_endpoint(self):
        self.make_package(1)
        result = self.invoke("same-duration")
        self.assertEqual(result.returncode, 0, result.stderr)
        file = self.output / "cinematic.json"
        alternate = json.loads(file.read_bytes())
        self.assertEqual(alternate["timing"]["bodyGlbEndSeconds"], 1.0)
        alternate["timing"]["bodyGlbEndSeconds"] = True
        file.write_bytes((json.dumps(alternate, separators=(",", ":")) + "\n").encode("utf-8"))
        changed = sha256(file.read_bytes()).hexdigest()
        check = self.invoke("same-duration", "--verify-cinematic-sha256", changed)
        self.assertIn("timing, marker or source receipt changed", check.stderr)
        self.assertNotEqual(check.returncode, 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
