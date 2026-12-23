"""CPU custody and result checks. Unreal is never started by this suite."""
import copy
import importlib.util
import os
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

SCRIPT = Path(__file__).with_name("test-performance-unreal.py").resolve()
sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("unreal_qualification", SCRIPT)
unreal = importlib.util.module_from_spec(spec)
spec.loader.exec_module(unreal)


def route_case(content, asset_hash, package_hash="1" * 64, glb_hash="2" * 64):
    channels = []
    routes = []
    for label, node, node_name, name, primitive, index in sorted(unreal.EXPECTED_ROUTES):
        route = {"id": label, "node": node, "nodeName": node_name, "name": name}
        if primitive is not None:
            route.update(primitive=primitive, targetIndex=index)
            channels.append(route | {"kind": "shapeKeyWeight"})
            routes.append(route | {"section": primitive, "importedTarget": name})
        else:
            channels.append(route | {"kind": "boneRotation"})
            routes.append(route | {"importedTarget": "Jaw", "importedBoneRest": [0, 0, 0, 1],
                                   "axialBasis": [0, 0, 0, 1], "jawAxis": [1, 0, 0]})
    return {
        "schemaVersion": "bubo-unreal-routes/v1", "engineVersion": "5.6.1", "contentSha256": asset_hash,
        "packageSha256": package_hash, "glbSha256": glb_hash, "mesh": "/Game/Forge/Smith.Smith",
        "body": "/Game/Forge/ForgeIdle.ForgeIdle", "root": "Root", "hand": "HandR", "prop": "Hammer",
        "routes": routes,
    }, {"channels": channels}, (package_hash, glb_hash, asset_hash, {"channels": channels}, content)


class UnrealQualificationStaging(unittest.TestCase):
    def setUp(self):
        local = unreal.ROOT / ".bubo/test-temp"
        local.mkdir(parents=True, exist_ok=True)
        temporary = tempfile.TemporaryDirectory(prefix="unreal-cpu-", dir=local)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.content = self.root / "Content"
        assets = self.content / "Forge"
        assets.mkdir(parents=True)
        # Opaque test-only bytes for inventory checks; no native asset or qualification is claimed.
        (assets / "Smith.uasset").write_bytes(b"opaque mesh")
        (assets / "ForgeIdle.uasset").write_bytes(b"opaque animation")
        self.inventory = unreal.inspect_content(self.content)
        self.digest = unreal.sha(unreal.canonical(self.inventory))

    def test_deterministic_closed_copy(self):
        result = unreal.stage_content(self.content, self.root / "copy", self.digest)
        self.assertEqual(result, self.inventory)
        self.assertEqual(unreal.inspect_content(self.root / "copy"), self.inventory)
        self.assertEqual(unreal.inspect_content(self.content), self.inventory)
        (self.content / "Forge/Smith.uasset").write_bytes(b"changed mesh")
        with self.assertRaisesRegex(ValueError, "reviewed inventory"):
            unreal.stage_content(self.content, self.root / "stale", self.digest)
        self.assertFalse((self.root / "stale").exists())

    def test_rejects_non_assets_and_linked_content(self):
        extra = self.content / "Forge/private.wav"
        extra.write_bytes(b"forbidden")
        with self.assertRaisesRegex(ValueError, "Unexpected imported Content"):
            unreal.inspect_content(self.content)
        extra.unlink()
        alias = self.content / "Forge/Alias.uasset"
        try:
            os.link(self.content / "Forge/Smith.uasset", alias)
        except OSError as error:
            self.skipTest(f"Hard links unavailable on this fixture filesystem: {error}")
        with self.assertRaisesRegex(ValueError, "Unexpected imported Content"):
            unreal.inspect_content(self.content)

    def test_routes_cross_bind_exact_package_assets_and_sections(self):
        receipt, _, inputs = route_case(self.inventory, self.digest)
        unreal.validate_routes(receipt, *inputs)
        for mutator in (
            lambda r: r.update(packageSha256="0" * 64),
            lambda r: r.update(mesh="/Game/Forge/../Smith.Smith"),
            lambda r: r.update(mesh="/Game/Forge/NotPresent.NotPresent"),
            lambda r: r["routes"][0].update(node=9),
            lambda r: r["routes"][0].update(primitive=True),
            lambda r: r["routes"][0].update(name="BlinkRight"),
            lambda r: r["routes"][0].update(section=1),
            lambda r: r["routes"][0].update(importedTarget="BlinkRight"),
            lambda r: r["routes"][-1].update(importedTarget="HandR"),
            lambda r: r["routes"][-1].update(axialBasis=[0, 0, 0, 10]),
            lambda r: r["routes"][-1].update(jawAxis=[0, 0, 0]),
        ):
            edited = copy.deepcopy(receipt)
            mutator(edited)
            with self.assertRaises((ValueError, TypeError)):
                unreal.validate_routes(edited, *inputs)

    def test_staged_source_inventory_rejects_unlisted_cpp(self):
        project = self.root / "project"
        expected = unreal.FIXTURE_FILES + tuple(f"Source/{unreal.NAME}/{name}" for name in unreal.RECEIVER_FILES)
        for name in expected:
            file = project / name
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(name.encode("ascii"))
        identity = unreal.fixture_source_digest(project)
        unexpected = project / "Source" / unreal.NAME / "Extra.cpp"
        unexpected.write_text("// UBT discovers this file", encoding="ascii")
        with self.assertRaisesRegex(ValueError, "Unexpected staged Unreal Source inventory"):
            unreal.fixture_source_digest(project)
        unexpected.unlink()
        self.assertEqual(unreal.fixture_source_digest(project), identity)
        unexpected.parent.with_name("ExtraModule").mkdir()
        with self.assertRaisesRegex(ValueError, "Unexpected staged Unreal Source inventory"):
            unreal.fixture_source_digest(project)

    def test_converter_and_reader_drift_before_receipt_are_rejected(self):
        engines = self.root / "converter" / "engines"
        for relative in unreal.CONVERTER_FILES.values():
            file = engines.parent / relative
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(b"fixture source")
        with patch.object(unreal, "ENGINES", engines):
            identity = unreal.converter_digests()
            for relative in unreal.CONVERTER_FILES.values():
                with self.subTest(relative=relative):
                    changed = engines.parent / relative
                    with patch.object(unreal.staging, "run", side_effect=lambda *_: changed.write_bytes(b"mutated")):
                        with self.assertRaisesRegex(ValueError, "converter or its GLB reader changed"):
                            unreal.convert_package(self.root, "1" * 64, self.root / "curves", self.root / "log")
                    with self.assertRaisesRegex(ValueError, "converter or its GLB reader changed"):
                        unreal.verify_converter_digests(identity)
                    changed.write_bytes(b"fixture source")
                    unreal.verify_converter_digests(identity)

    def test_duplicate_json_is_rejected(self):
        file = self.root / "duplicate.json"
        file.write_text('{"a": 0, "a": 1}', encoding="ascii")
        with self.assertRaisesRegex(ValueError, "Duplicate JSON field"):
            unreal.strict_json(file)

    def editor_report(self):
        basis = {"packageSha256": "1" * 64, "editorSha256": "9" * 64,
                 "root": "Root", "hand": "HandR", "prop": "Hammer"}
        nonce = "a" * 32
        observed = {
            "sourceImportVerified": True, "twoActors": True, "sectionDeltas": True,
            "bodyPreserved": True, "unbound": True, "bodyPreservedAfterUnbind": True,
            "leftPeak": 0.825, "rightPeak": 0.16, "otherLeft": 0.075, "otherRight": 0,
            "leftMid": 0.45, "rightMid": 0.08, "leftReset": 0.075, "rightReset": 0,
            "jawRadians": 0.3, "handMotionCm": 4.2, "propMotionCm": 4.2,
            "propAttachmentPath": ["Hammer", "HandR"],
        }
        receipt = {"schemaVersion": "bubo-unreal-editor-qualification/v1", "nonce": nonce,
                   "basis": basis, "observations": observed}
        automation = {
            "succeeded": 1, "succeededWithWarnings": 0, "failed": 0, "notRun": 0, "inProcess": 0,
            "tests": [{"fullTestPath": unreal.TEST_NAME, "state": "Success", "errors": 0, "warnings": 0,
                       "entries": [{"event": {"type": "Info", "message": "fixture finished"}}]}],
        }
        return automation, receipt, basis, nonce

    def test_requires_fresh_named_native_result_with_observations(self):
        automation, receipt, basis, nonce = self.editor_report()
        unreal.verify_editor_report(automation, receipt, basis, nonce)
        observed = receipt["observations"]
        for edited in (
            receipt | {"nonce": "b" * 32},
            receipt | {"basis": basis | {"editorSha256": "f" * 64}},
            receipt | {"observations": observed | {"sectionDeltas": False}},
            receipt | {"observations": observed | {"leftPeak": 0.16, "rightPeak": 0.825}},
            receipt | {"observations": observed | {"jawRadians": -0.3}},
            receipt | {"observations": observed | {"handMotionCm": 0}},
        ):
            with self.assertRaises(ValueError):
                unreal.verify_editor_report(automation, edited, basis, nonce)

    def test_cooked_handoff_requires_exact_imported_audio_evidence(self):
        automation, receipt, basis, nonce = self.editor_report()
        basis["audio"] = unreal.PLAYER_AUDIO_CLOCK | {"sha256": "7" * 64}
        with self.assertRaisesRegex(ValueError, "exact source PCM"):
            unreal.verify_editor_report(automation, receipt, basis, nonce)
        receipt["observations"]["audioImportVerified"] = 1
        with self.assertRaisesRegex(ValueError, "exact source PCM"):
            unreal.verify_editor_report(automation, receipt, basis, nonce)
        receipt["observations"]["audioImportVerified"] = True
        unreal.verify_editor_report(automation, receipt, basis, nonce)
        stale_basis = basis | {"audio": basis["audio"] | {"playableStart": 0}}
        with self.assertRaisesRegex(ValueError, "different launch or source"):
            unreal.verify_editor_report(automation, receipt, stale_basis, nonce)

    def test_rejects_contradictory_unreal_automation_outcomes(self):
        automation, receipt, basis, nonce = self.editor_report()
        case = automation["tests"][0]
        for mutation in (
            {"tests": []}, {"failed": 1}, {"notRun": 1}, {"inProcess": 1},
            {"failed": False}, {"notRun": "0"}, {"inProcess": 0.0},
            {"succeeded": True}, {"succeeded": 0}, {"succeeded": 2}, {"succeededWithWarnings": 1},
            {"tests": [case | {"fullTestPath": "Other.Test"}]},
            {"tests": [case | {"state": "InProcess"}]},
            {"tests": [case | {"errors": 1}]},
            {"tests": [case | {"warnings": 1}]},
            {"tests": [case | {"errors": False}]},
        ):
            with self.subTest(mutation=mutation), self.assertRaisesRegex(ValueError, "did not complete successfully"):
                unreal.verify_editor_report(automation | mutation, receipt, basis, nonce)
        missing = copy.deepcopy(automation)
        del missing["inProcess"]
        with self.assertRaisesRegex(ValueError, "did not complete successfully"):
            unreal.verify_editor_report(missing, receipt, basis, nonce)
        for events in (None, [{"event": {"type": "Error"}}], [{"event": {"type": "Warning"}}],
                       [{"event": {"type": "Unknown"}}], [{"event": {}}], [{"type": "Error"}]):
            modified = automation | {"tests": [case | {"entries": events}]}
            with self.subTest(events=events), self.assertRaisesRegex(ValueError, "malformed events"):
                unreal.verify_editor_report(modified, receipt, basis, nonce)

    def test_requires_measured_prop_ownership_motion_and_teardown(self):
        automation, receipt, basis, nonce = self.editor_report()
        observed = receipt["observations"]
        for mutation in (
            {"propAttachmentPath": ["Hammer", "Spine"]}, {"propAttachmentPath": ["Helmet", "HandR"]},
            {"propAttachmentPath": ["Hammer", "Root", "HandR"]}, {"propAttachmentPath": ["Hammer", "Hammer", "HandR"]},
            {"propAttachmentPath": []}, {"propMotionCm": 0}, {"propMotionCm": True}, {"propMotionCm": float("inf")},
            {"bodyPreservedAfterUnbind": False},
        ):
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                unreal.verify_editor_report(automation, receipt | {"observations": observed | mutation}, basis, nonce)

    def test_windows_editor_uses_quoted_unreal_parameter_values(self):
        editor = r"C:\UE 5.6\Engine\Binaries\Win64\UnrealEditor-Cmd.exe"
        project = r"C:\Synthetic Actor\project.uproject"
        report = r"C:\Synthetic Actor\test report"
        digests = {"editorSha256": "a" * 64, "ubtSha256": "b" * 64}
        command = unreal.editor_command(editor, project, report, "c" * 32, "d" * 64, digests)
        self.assertTrue(command.startswith(f'"{editor}" "{project}" '))
        self.assertIn(f'-ExecCmds="Automation RunTests {unreal.TEST_NAME}"', command)
        self.assertIn('-TestExit="Automation Test Queue Empty"', command)
        self.assertIn(f'-ReportExportPath="{report}"', command)
        with self.assertRaisesRegex(ValueError, "cannot be quoted"):
            unreal.editor_command(editor, project, report + '"', "c" * 32, "d" * 64, digests)

    def test_prepares_existing_blender_package_without_native_evidence(self):
        selected = os.environ.get("BUBO_UNREAL_CPU_FIXTURE_PACKAGE")
        if not selected:
            self.skipTest("Set BUBO_UNREAL_CPU_FIXTURE_PACKAGE to the generated synthetic sealed Blender package.")
        package = unreal.staging.checked_path(Path(selected), directory=True)
        manifest = unreal.strict_json(package / "package.json")
        package_hash = unreal.staging.digest(package / "package.json")
        receipt, _, _ = route_case(self.inventory, self.digest, package_hash, manifest["glb"]["sha256"])
        route_file = self.root / "routes.json"
        route_file.write_bytes(unreal.canonical(receipt))
        common = [sys.executable, "-B", str(SCRIPT), "--prepare-only", "--content", str(self.content),
                  "--content-sha256", self.digest, "--package", str(package), "--package-sha256", package_hash,
                  "--routes", str(route_file), "--routes-sha256", unreal.staging.digest(route_file)]
        for name in ("first", "second"):
            evidence = self.root / name
            result = subprocess.run([*common, "--output", str(evidence)], cwd=unreal.ROOT, timeout=60,
                                    capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("PREPARED", result.stdout)
            self.assertFalse((evidence / "qualification.json").exists())
            self.assertFalse((evidence / "automation").exists())
        for name in ("basis.json", "curves.json", "performance.glb", "routes.json"):
            rel = Path("project") / unreal.INPUTS / name
            self.assertEqual((self.root / "first" / rel).read_bytes(), (self.root / "second" / rel).read_bytes())
        self.assertEqual(unreal.inspect_content(self.content), self.inventory)
        valid_digest = unreal.staging.digest(route_file)
        result = subprocess.run([*common[:-1], "0" * 64, "--output", str(self.root / "rejected")],
                                cwd=unreal.ROOT, timeout=60, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("receipt differs from its reviewed digest", result.stderr)
        self.assertEqual(unreal.staging.digest(route_file), valid_digest)


if __name__ == "__main__":
    unittest.main()
