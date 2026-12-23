"""CPU-only staging checks for the opt-in Unity Editor receiver fixture."""

import hashlib
import importlib.util
import json
import os
import tempfile
import unittest
import wave
from pathlib import Path

spec = importlib.util.spec_from_file_location("unity_qualification", Path(__file__).with_name("test-performance-unity.py"))
unity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(unity)


def observed_output():
    return {"schemaVersion": "bubo-unity-imported-output/v1", "hierarchySha256": "1" * 64, "forgeIdleSha256": "2" * 64,
            "forgeIdlePresent": True, "forgeIdleBindings": 3, "forgeIdleKeys": 15, "renderers": [
                {"path": "Rig/Face", "kind": "UnityEngine.SkinnedMeshRenderer", "node": 3, "ordinal": 0, "vertices": 16,
                 "submeshes": 2, "geometrySha256": "3" * 64, "bindingSha256": "4" * 64},
                {"path": "Rig/Hand/Hammer", "kind": "UnityEngine.MeshRenderer", "node": 4, "ordinal": 0, "vertices": 24,
                 "submeshes": 1, "geometrySha256": "5" * 64, "bindingSha256": "6" * 64}]}


OBSERVED_SHA = hashlib.sha256(("bubo-unity-imported-output/v1\n" + "1" * 64 + "\n" + "2" * 64 + "\n1 3 15\n"
                              + "3" * 64 + " " + "4" * 64 + "\n" + "5" * 64 + " " + "6" * 64 + "\n").encode()).hexdigest()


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
        fingerprint, version, inventory = unity.stage_seed(self.seed, project)
        self.assertEqual(version, "6000.0.66f1")
        self.assertEqual(fingerprint, unity.stage_seed(self.seed, self.root / "replay")[0])
        self.assertFalse((project / "Library").exists())
        unity.verify_seed(project, inventory)
        (project / "Assets/Importer.cs").write_bytes(b"local change to disposable copy")
        self.assertNotEqual(unity.digest(project / "Assets/Importer.cs"), unity.digest(self.seed / "Assets/Importer.cs"))
        with self.assertRaisesRegex(RuntimeError, "actual staged seed changed"):
            unity.verify_seed(project, inventory)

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

    def test_reviewed_map_seals_the_exact_physical_import_basis(self):
        inspection_dir = self.root / "inspection"
        inspected_assets = inspection_dir / "project" / "Assets" / unity.FOLDER
        inspected_assets.mkdir(parents=True)
        meta = inspected_assets / "performance.glb.meta"
        meta.write_bytes(b"exact importer settings")
        inputs = {key: str(index) * 64 for index, key in enumerate(unity.COMMON_BASIS)}
        basis = {**inputs, "importerType": "Fixture.GlbImporter", "importerAssembly": "Fixture.Editor, Version=1.0.0.0",
                 "importerAsset": "Assets/GLB/Importer.cs", "importerAssetGuid": "a" * 32,
                 "importerSha256": "b" * 64, "glbMetaSha256": unity.digest(meta), "importedAssetDigest": "c" * 32,
                 "importedOutputSha256": OBSERVED_SHA}
        observed = observed_output()
        inspection = inspection_dir / "qualification.json"
        unity.write_json(inspection, {"observations": {"schemaVersion": "bubo-unity-performance-editor/v3",
            "status": "passed", "inputs": {"mode": "inspect"}, "checks": ["actual-glb-import"], "bindingBasis": basis,
            "importedOutput": observed}})
        routes = self.root / "routes.json"
        unity.write_json(routes, {"schemaVersion": "bubo-unity-performance-routes/v3", "bindingBasis": basis})
        args = (routes, unity.digest(routes), inspection, unity.digest(inspection))
        output = self.root / "good"
        output.mkdir()
        self.assertEqual(unity.stage_reviewed_routes(*args, output, inputs), (basis, observed))
        self.assertEqual(unity.digest(output / "performance.glb.meta"), basis["glbMetaSha256"])
        for key in unity.COMMON_BASIS:
            with self.subTest(key=key):
                with self.assertRaisesRegex(ValueError, "reviewed basis differs"):
                    unity.stage_reviewed_routes(*args, self.root / key, {**inputs, key: "replacement"})

        for index, key in enumerate(unity.IMPORT_BASIS):
            with self.subTest(key=key):
                altered = self.root / f"swapped-route-{index}.json"
                unity.write_json(altered, {"schemaVersion": "bubo-unity-performance-routes/v3",
                                           "bindingBasis": {**basis, key: "replacement"}})
                with self.assertRaisesRegex(ValueError, "same exact inspected import"):
                    unity.stage_reviewed_routes(altered, unity.digest(altered), inspection, unity.digest(inspection), output, inputs)

        meta.write_bytes(b"regenerated importer settings")
        changed = self.root / "changed-meta"
        changed.mkdir()
        with self.assertRaisesRegex(ValueError, "settings differ"):
            unity.stage_reviewed_routes(*args, changed, inputs)

    def test_equal_importer_input_digest_does_not_hide_changed_native_artifacts(self):
        original = observed_output()
        self.assertEqual(unity.verify_imported_output(original, OBSERVED_SHA, require_body=True), original)
        changes = [
            ("hierarchy", lambda value: value.update(hierarchySha256="8" * 64)),
            ("face geometry, skin weights or morph frames",
             lambda value: value["renderers"][0].update(geometrySha256="9" * 64)),
            ("face renderer bindings", lambda value: value["renderers"][0].update(bindingSha256="0" * 64)),
            ("equipment geometry", lambda value: value["renderers"][1].update(geometrySha256="b" * 64)),
            ("renderer omission", lambda value: value["renderers"].pop()),
            ("body keys or bindings", lambda value: value.update(forgeIdleSha256="7" * 64)),
            ("body key count", lambda value: value.update(forgeIdleKeys=16)),
        ]
        for name, change in changes:
            with self.subTest(name=name):
                altered = observed_output()
                change(altered)
                with self.assertRaisesRegex(ValueError, "fingerprints differ"):
                    unity.verify_imported_output(altered, OBSERVED_SHA, require_body=True)

    def test_result_requires_both_actual_right_lid_primitives_and_a_competing_body_write(self):
        report = {"advancingSamples": [2000, 3000, 4000], "audioSampleRate": 24000, "seekStart": 25200,
                  "seekPlaybackSample": 25600, "bodyClip": "ForgeIdle", "bodyJawClip": "SyntheticBodyJawCompetition",
                  "bodyJawDegrees": -11, "signedJawDegrees": 17.1887, "publishedEquipmentDelta": 0, "bakedMorphs": []}
        expected = [("blink.left", 0, 0, 0, 0), ("blink.left", 1, 0.004875, 0.053625, 0.04875),
                    ("blink.right", 0, 0, 0.0064, 0.0064), ("blink.right", 1, 0, 0.0064, 0.0064)]
        for channel, primitive, neutral, peak, change in expected:
            report["bakedMorphs"].append({"id": channel, "primitive": primitive, "path": "Skin", "submesh": primitive,
                                         "neutralDelta": neutral, "peakDelta": peak, "changeDelta": change})
        unity.validate_playback(report)
        with self.assertRaisesRegex(RuntimeError, "competing body"):
            unity.validate_playback({**report, "bodyJawDegrees": 0})
        with self.assertRaisesRegex(RuntimeError, "distinct actual submesh"):
            unity.validate_playback({**report, "bakedMorphs": [{**value, "submesh": 0} for value in report["bakedMorphs"]]})
        with self.assertRaisesRegex(RuntimeError, "independently measured baked morph"):
            altered = json.loads(json.dumps(report))
            altered["bakedMorphs"][3]["peakDelta"] *= 0.5
            unity.validate_playback(altered)


if __name__ == "__main__":
    unittest.main()
