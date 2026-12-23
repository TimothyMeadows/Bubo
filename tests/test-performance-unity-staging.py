"""CPU-only staging and evidence checks for the opt-in Unity receiver fixtures."""

from contextlib import redirect_stderr
from copy import deepcopy
import hashlib
import importlib.util
import io
import json
import os
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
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


class UnityStandaloneTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory(prefix="bubo-unity-player-")
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name).resolve()
        self.project = self.root / "project"
        self.project.mkdir()
        self.player = self.project / "Player"
        self.executable = self.player / unity.PLAYER_EXE
        self.build_path = self.project / "player-build-result.json"
        self.result_path = self.project / "player-result.json"
        self.scene_data = self.player / "BuboPerformanceQualification_Data" / "globalgamemanagers"
        self.scene_data.parent.mkdir(parents=True)
        self.scene_data.write_bytes(b"synthetic scene marker")
        self.dll = self.player / "UnityPlayer.dll"
        self.executable.write_bytes(self.mock_pe(0x8664))
        self.dll.write_bytes(self.mock_pe(0x8664))
        self.nonce, self.build_guid = "c" * 32, "d" * 32
        self.inputs = {key: str(index) * 64 for index, key in enumerate(unity.COMMON_BASIS)}
        self.inputs.update(mode="standalone", editorVersion="6000.0.66f1")
        self.basis = {key: self.inputs[key] for key in unity.COMMON_BASIS}
        self.basis.update(importerType="Fixture.GlbImporter", importerAssembly="Fixture.Editor",
                          importerAsset="Assets/GLB/Importer.cs", importerAssetGuid="a" * 32, importerSha256="b" * 64,
                          importedAssetDigest="c" * 32, glbMetaSha256="d" * 64, importedOutputSha256=OBSERVED_SHA)
        self.output = observed_output()
        self.assets = self.project / "Assets" / unity.FOLDER
        self.assets.mkdir(parents=True)
        (self.project / "Packages").mkdir()
        self.routes_path = self.assets / "routes.json"
        self.routes = {"schemaVersion": "bubo-unity-performance-routes/v3", "bindingBasis": self.basis, "channels": [
            {"id": side, "primitive": index, "path": "Skin", "submesh": index, "morphScale": 100}
            for side in ("blink.left", "blink.right") for index in (0, 1)
        ] + [{"id": "jaw.open", "path": "Rig/Jaw"}]}
        unity.write_json(self.routes_path, self.routes)
        self.inputs["routesSha256"] = unity.digest(self.routes_path)

    @staticmethod
    def mock_pe(machine):
        """Minimal header for CPU shape validation only. This fixture is never executed."""
        header = bytearray(256)
        header[:2] = b"MZ"
        struct.pack_into("<I", header, 0x3C, 128)
        header[128:132] = b"PE\0\0"
        struct.pack_into("<H", header, 132, machine)
        struct.pack_into("<H", header, 152, 0x020B)
        return header

    def build(self):
        return {"schemaVersion": unity.BUILD_SCHEMA, "status": "passed", "nonce": self.nonce,
                "buildGuid": self.build_guid, "relativeExecutable": unity.PLAYER_PATH, "checks": ["actual-glb-import",
                "standalone-build"], "inputs": self.inputs, "bindingBasis": self.basis, "importedOutput": self.output,
                "editorVersion": self.inputs["editorVersion"]}

    def runtime(self):
        value = {key: item for key, item in self.build().items() if key not in ("nonce", "buildGuid", "relativeExecutable")}
        value.update(schemaVersion=unity.PLAYER_SCHEMA, checks=sorted(unity.PLAYBACK_CHECKS | {"packaged-scene"}),
                     advancingSamples=[2401, 3000, 4000], audioSampleRate=24000, outputSampleRate=48000,
                     trim=1200, playStart=2401, pauseSample=4030, resumedSample=4520, seekStart=25200,
                     seekPlaybackSample=25600, bodyClip="ForgeIdle", bodyJawClip="SyntheticBodyJawCompetition",
                     bodyJawDegrees=-11, signedJawDegrees=17.1887, publishedEquipmentDelta=0,
                     peakWeights=[0.825, 0.825, 0.16, 0.16],
                     player={"nonce": self.nonce, "buildGuid": self.build_guid,
                             "executableSha256": unity.digest(self.executable), "platform": "WindowsPlayer",
                             "graphicsDevice": "Fixture Direct3D11", "processorType": "Fixture CPU"})
        rows = [("blink.left", 0, 0, 0, 0), ("blink.left", 1, 0.004875, 0.053625, 0.04875),
                ("blink.right", 0, 0, 0.0064, 0.0064), ("blink.right", 1, 0, 0.0064, 0.0064)]
        value["bakedMorphs"] = [{"id": channel, "primitive": index, "path": "Skin", "submesh": index,
                                "neutralDelta": rest, "peakDelta": peak, "changeDelta": delta}
                               for channel, index, rest, peak, delta in rows]
        return value

    def qualify(self, verify_sources=lambda: None):
        return unity.qualify_standalone(self.project, self.root, self.inputs, self.basis, self.output, self.nonce,
                                        38, verify_sources)

    def test_editor_flags_require_explicit_mode_and_reviewed_input(self):
        command = unity.editor_command("Unity.exe", self.project, self.root / "editor.log", nonce=self.nonce)
        self.assertEqual(command[-3:], ["-buildTarget", "Win64", f"-buboQualificationNonce={self.nonce}"])
        self.assertNotIn("-buildTarget", unity.editor_command("Unity.exe", self.project, self.root / "editor.log"))
        base = ["test-performance-unity.py", "--unity", "Unity.exe", "--seed-project", "fixture",
                "--package", "synthetic", "--package-sha256", "a" * 64, "--evidence", "proof", "--standalone-player"]
        for argv, reason in ((base + ["--inspect-import"], "not allowed with argument"),
                             (base, "reviewed routes and inspection")):
            with self.subTest(reason=reason), patch.object(sys, "argv", argv), patch.object(unity, "run") as runner:
                with redirect_stderr(io.StringIO()) as stderr, self.assertRaises(SystemExit):
                    unity.main()
                self.assertIn(reason, stderr.getvalue())
                runner.assert_not_called()
        if os.name != "nt":
            review = ["--routes", "routes.json", "--inspection", "inspection.json",
                      "--routes-sha256", "c" * 64, "--inspection-sha256", "d" * 64]
            with patch.object(sys, "argv", base + review), redirect_stderr(io.StringIO()) as stderr, self.assertRaises(SystemExit):
                unity.main()
            self.assertIn("needs a Windows Editor", stderr.getvalue())

    def test_player_inventory_checks_architecture_complete_layout_and_bounds(self):
        self.assertEqual(unity.snapshot_player(self.player)[0]["architecture"], "x64")
        self.executable.write_bytes(self.mock_pe(0xAA64))
        with self.assertRaisesRegex(ValueError, "matching native executable"):
            unity.snapshot_player(self.player)
        self.dll.write_bytes(self.mock_pe(0xAA64))
        self.assertEqual(unity.snapshot_player(self.player)[0]["architecture"], "arm64")
        with patch.object(unity, "MAX_PLAYER_ENTRIES", 2), self.assertRaisesRegex(ValueError, "entry bound"):
            unity.snapshot_player(self.player)
        with patch.object(unity, "MAX_PLAYER_BYTES", 3), self.assertRaisesRegex(ValueError, "oversized"):
            unity.snapshot_player(self.player)
        self.scene_data.unlink()
        with self.assertRaisesRegex(ValueError, "scene data"):
            unity.snapshot_player(self.player)
        self.scene_data.write_bytes(b"scene")
        self.executable.write_bytes(b"plaintext masquerading as exe")
        with self.assertRaisesRegex(ValueError, "64-bit PE"):
            unity.snapshot_player(self.player)

    def test_player_inventory_rejects_file_alias_without_changing_original(self):
        external = self.root / "outside"
        external.write_bytes(b"unrelated fixture")
        try:
            os.link(external, self.player / "linked")
        except OSError as error:
            self.skipTest(f"Hard links unavailable: {error}")
        with self.assertRaisesRegex(ValueError, "Linked, incomplete or oversized"):
            unity.snapshot_player(self.player)
        self.assertEqual(external.read_bytes(), b"unrelated fixture")

    def test_build_receipt_rejects_wrong_nonce_target_exact_inputs_or_absent_native_check(self):
        verify = lambda value: unity.verify_player_build(value, self.inputs, self.basis, self.output, self.nonce)
        current = self.build()
        self.assertEqual(verify(current), self.build_guid)
        for key, wrong in (("nonce", "e" * 32), ("buildGuid", "D" * 32), ("buildGuid", "0" * 32),
                           ("relativeExecutable", "Other/BuboPerformanceQualification.exe"),
                           ("checks", ["actual-glb-import"]), ("inputs", {**self.inputs, "mode": "playback"}),
                           ("importedOutput", {**self.output, "forgeIdleKeys": 3})):
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                verify({**current, key: wrong})

    def test_player_report_rejects_substituted_executable_wrong_clock_and_editor_claims(self):
        verify = lambda value: unity.verify_player_runtime(value, self.inputs, self.basis, self.output, self.routes, self.nonce,
                                                            self.build_guid, unity.digest(self.executable))
        current = self.runtime()
        verify(current)
        for key, wrong in (("nonce", "e" * 32), ("buildGuid", "e" * 32), ("executableSha256", "e" * 64),
                           ("platform", "WindowsEditor"), ("graphicsDevice", "Null Device"), ("processorType", "")):
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, "active Windows graphics device"):
                verify({**current, "player": {**current["player"], key: wrong}})
        for key, wrong in (("pauseSample", 3800), ("resumedSample", 4020), ("outputSampleRate", 0), ("trim", 0),
                           ("playStart", 5000), ("seekPlaybackSample", 25600.4), ("seekStart", 25200.0),
                           ("checks", sorted(unity.PLAYBACK_CHECKS | {"actual-glb-import"})), ("publishedEquipmentDelta", False)):
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                verify({**current, key: wrong})
        changed = deepcopy(current)
        changed["bakedMorphs"][3]["peakDelta"] = 0.0
        with self.assertRaisesRegex(RuntimeError, "baked morph"):
            verify(changed)

    def test_player_report_requires_exact_route_surfaces_and_ordered_peak_weights(self):
        current = self.runtime()
        for key, wrong in (("path", "Submitted/OtherMesh"), ("primitive", True), ("submesh", False), ("peakDelta", True)):
            changed = deepcopy(current)
            changed["bakedMorphs"][1][key] = wrong
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, "exact reviewed morph surfaces"):
                unity.verify_player_surfaces(changed, self.routes)
        swapped = deepcopy(current)
        for row in swapped["bakedMorphs"]:
            row["submesh"] = 1 - row["submesh"]
        with self.assertRaisesRegex(RuntimeError, "exact reviewed morph surfaces"):
            unity.verify_player_surfaces(swapped, self.routes)
        for wrong in (None, [0.16, 0.825, 0.16, 0.825], [0.825, 0.825, 0.16, True]):
            with self.subTest(weights=wrong), self.assertRaisesRegex(RuntimeError, "peak weights"):
                unity.verify_player_surfaces({**current, "peakWeights": wrong}, self.routes)
        reindexed = deepcopy(self.routes)
        reindexed["channels"][0], reindexed["channels"][3] = reindexed["channels"][3], reindexed["channels"][0]
        unity.verify_player_surfaces({**current, "peakWeights": [0.16, 0.825, 0.16, 0.825]}, reindexed)

    def pretend_run(self, command, cwd, log, timeout):
        self.assertEqual(command, [str(self.executable), f"-buboQualificationNonce={self.nonce}",
                                   f"-buboQualificationPlayerSha256={unity.digest(self.executable)}",
                                   "-logFile", str(self.root / "player.log")])
        self.assertEqual(cwd, self.root / "player-work")
        self.assertEqual(list(cwd.iterdir()), [])
        self.assertEqual(log, self.root / "player-launcher.log")
        self.assertEqual(timeout, 38)
        unity.write_json(self.result_path, self.runtime())
        (self.root / "player.log").write_bytes(b"stub runtime log for CPU test only")

    def test_standalone_launch_binds_physical_install_and_embeds_independent_artifact_evidence(self):
        unity.write_json(self.build_path, self.build())
        checkpoints = []
        nested = self.scene_data.with_name("other-player-data")
        nested.write_bytes(b"additional owned runtime payload")
        with patch.object(unity, "run", side_effect=self.pretend_run) as runner:
            report, evidence = self.qualify(lambda: checkpoints.append("verified"))
        runner.assert_called_once()
        self.assertEqual(checkpoints, ["verified", "verified"])
        self.assertEqual(report["player"]["executableSha256"], unity.digest(self.executable))
        self.assertEqual(evidence["inventory"]["files"]["BuboPerformanceQualification_Data/other-player-data"]["sha256"],
                         unity.digest(nested))
        self.assertEqual(evidence["playerReport"]["sha256"], unity.digest(self.result_path))
        self.assertEqual(evidence["editorBuildReport"]["sha256"], unity.digest(self.build_path))
        self.assertEqual(evidence["playerLog"]["sha256"], unity.digest(self.root / "player.log"))
        self.assertFalse((self.root / "qualification.json").exists(), "A mocked launch is never published as qualification.")

    def test_no_player_launch_from_a_report_alone_and_no_pass_without_player_observations(self):
        unity.write_json(self.build_path, self.build())
        original = self.dll.read_bytes()
        self.dll.unlink()
        with patch.object(unity, "run") as runner, self.assertRaisesRegex(ValueError, "matching native executable"):
            self.qualify()
        runner.assert_not_called()
        self.dll.write_bytes(original)
        unity.write_json(self.result_path, self.runtime())
        with patch.object(unity, "run") as runner, self.assertRaisesRegex(ValueError, "fresh native output"):
            self.qualify()
        runner.assert_not_called()
        self.result_path.unlink()
        (self.root / "player-work").rmdir()
        with patch.object(unity, "run") as runner, self.assertRaises(FileNotFoundError):
            self.qualify()
        runner.assert_called_once()

    def test_same_byte_physical_replacement_after_launch_invalidates_the_closed_inventory(self):
        unity.write_json(self.build_path, self.build())

        def replaced(*args):
            self.pretend_run(*args)
            replacement = self.root / "replacement"
            replacement.write_bytes(self.scene_data.read_bytes())
            os.replace(replacement, self.scene_data)

        with patch.object(unity, "run", side_effect=replaced) as runner:
            with self.assertRaisesRegex(RuntimeError, "physical standalone player inventory changed"):
                self.qualify()
        runner.assert_called_once()

    def test_route_admission_is_rechecked_on_disk_and_rejects_same_byte_replacement(self):
        unity.write_json(self.build_path, self.build())
        original = self.routes_path.read_bytes()
        self.routes_path.write_bytes(original + b"\n")
        with patch.object(unity, "run") as runner, self.assertRaisesRegex(RuntimeError, "exact independently reviewed import"):
            self.qualify()
        runner.assert_not_called()
        self.routes_path.write_bytes(original)

        def replaced(*args):
            self.pretend_run(*args)
            replacement = self.root / "same-routes"
            replacement.write_bytes(original)
            os.replace(replacement, self.routes_path)

        with patch.object(unity, "run", side_effect=replaced):
            with self.assertRaisesRegex(RuntimeError, "routes changed during playback"):
                self.qualify()

    def test_staged_inputs_remain_closed_before_editor_after_build_and_player(self):
        importer = self.project / "Assets" / "Importer.cs"
        importer.write_bytes(b"reviewed fixture importer")
        manifest = self.project / "Packages" / "manifest.json"
        unity.write_json(manifest, {"dependencies": {}})
        authorized = (importer, manifest, self.routes_path)
        expected = {path.relative_to(self.project).as_posix(): unity.digest(path) for path in authorized}
        before = unity.check_standalone_assets(self.project, expected)
        for where in (self.project / "Assets", self.assets, self.project / "Packages"):
            added = where / "Extra.cs"
            added.write_bytes(b"never approved executable source")
            with self.subTest(directory=where), self.assertRaisesRegex(RuntimeError, "Unexpected staged standalone source"):
                unity.check_standalone_assets(self.project, expected)
            added.unlink()
        scene = self.assets / "Qualification.unity"
        scene.write_bytes(b"only the designated generated standalone scene")
        with self.assertRaisesRegex(RuntimeError, "Unexpected staged standalone source"):
            unity.check_standalone_assets(self.project, expected)
        for asset in (importer, self.assets, scene):
            asset.with_name(asset.name + ".meta").write_bytes(b"generated Unity metadata")
        after = unity.check_standalone_assets(self.project, expected, before)
        unity.write_json(self.build_path, self.build())

        def source_state():
            return unity.check_standalone_assets(self.project, expected, before)

        added = self.assets / "AddedAfterEditor.cs"
        added.write_bytes(b"unexpected source from Editor")
        with patch.object(unity, "run") as runner, self.assertRaisesRegex(RuntimeError, "Unexpected staged standalone source"):
            self.qualify(source_state)
        runner.assert_not_called()
        added.unlink()
        (self.root / "player-work").rmdir()
        self.assertEqual(source_state()[1], after[1])

        def added_during_player(*args):
            self.pretend_run(*args)
            (self.project / "Assets" / "LateRuntime.cs").write_bytes(b"unexpected source from Player")

        with patch.object(unity, "run", side_effect=added_during_player):
            with self.assertRaisesRegex(RuntimeError, "Unexpected staged standalone source"):
                self.qualify(source_state)


if __name__ == "__main__":
    unittest.main()
