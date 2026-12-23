"""CPU-only staging checks for the opt-in Unity Editor receiver fixture."""

import importlib.util
import os
import tempfile
import unittest
import wave
from pathlib import Path

spec = importlib.util.spec_from_file_location("unity_qualification", Path(__file__).with_name("test-performance-unity.py"))
unity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(unity)


class UnityStagingTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory(prefix="bubo-unity-staging-")
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name).resolve()
        self.seed = self.root / "seed"
        for name in ("Assets", "Packages", "ProjectSettings", "Library"):
            (self.seed / name).mkdir(parents=True, exist_ok=True)
        unity.write_json(self.seed / "Packages/manifest.json", {"dependencies": {"com.unity.modules.audio": "1.0.0"}})
        (self.seed / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.0.66f1\n", encoding="utf-8")
        (self.seed / "Assets/Importer.cs").write_text("// Synthetic seed marker, never run.\n", encoding="utf-8")
        (self.seed / "Library/not-staged").write_bytes(b"existing seed cache")

    def test_seed_has_stable_inventory_and_never_shares_existing_cache(self):
        project = self.root / "project"
        fingerprint, version = unity.stage_seed(self.seed, project)
        self.assertEqual(version, "6000.0.66f1")
        self.assertEqual(fingerprint, unity.stage_seed(self.seed, self.root / "replay")[0])
        self.assertFalse((project / "Library").exists())
        (project / "Assets/Importer.cs").write_bytes(b"local change to disposable copy")
        self.assertNotEqual(unity.digest(project / "Assets/Importer.cs"), unity.digest(self.seed / "Assets/Importer.cs"))

    def test_external_package_dependencies_and_asset_directory_aliases_fail(self):
        manifest = self.seed / "Packages/manifest.json"
        manifest.unlink()
        unity.write_json(manifest, {"dependencies": {"com.example.network-importer": "1.0.0"}})
        with self.assertRaisesRegex(ValueError, "only built-in"):
            unity.stage_seed(self.seed, self.root / "external")
        (self.seed / "Assets" / unity.FOLDER.lower()).mkdir()
        with self.assertRaisesRegex(ValueError, "reserved qualification asset directory"):
            unity.stage_seed(self.seed, self.root / "collision")

    def test_linked_inventory_file_is_rejected(self):
        original = self.root / "external"
        original.write_bytes(b"not an admitted asset")
        try:
            os.link(original, self.seed / "Assets/linked")
        except OSError as error:
            self.skipTest(f"Hard links unavailable: {error}")
        with self.assertRaisesRegex(ValueError, "Linked or oversized"):
            unity.stage_seed(self.seed, self.root / "linked")
        self.assertEqual(original.read_bytes(), b"not an admitted asset")

    def test_package_is_authenticated_and_payload_mutation_cannot_launch(self):
        package = self.root / "package"
        package.mkdir()
        (package / "performance.glb").write_bytes(b"only verifies staging")
        (package / "bindings.json").write_bytes(b"only verifies staging")
        manifest = package / "package.json"
        unity.write_json(manifest, {"clock": {"rate": 24000, "length": "48000"}, "glb": {
            "sha256": unity.digest(package / "performance.glb")}, "bindings": {
            "sha256": unity.digest(package / "bindings.json")}})
        expected = unity.digest(manifest)
        self.assertEqual(unity.stage_package(package, self.root / "good", expected)["clock"]["length"], "48000")
        (package / "performance.glb").write_bytes(b"replaced producer output")
        with self.assertRaisesRegex(ValueError, "differs from its authenticated package"):
            unity.stage_package(package, self.root / "changed", expected)
        manifest.write_bytes(b"not JSON")
        with self.assertRaisesRegex(ValueError, "exact package digest"):
            unity.stage_package(package, self.root / "invalid", expected)

    def test_diagnostic_wav_has_bounded_exact_decoded_clock(self):
        path = self.root / "fixture.wav"
        unity.stage_wav(path)
        with wave.open(str(path), "rb") as audio:
            self.assertEqual(audio.getparams()[:4], (1, 2, 24000, 50500))
            self.assertEqual(audio.readframes(1200), b"\0" * 2400)
            self.assertNotEqual(audio.readframes(48000), b"\0" * 96000)
            self.assertEqual(audio.readframes(1300), b"\0" * 2600)


if __name__ == "__main__":
    unittest.main()
