"""CPU controls for the opted-in Unreal packaged fixture. No engine is launched."""

import importlib.util
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import wave


SCRIPT = Path(__file__).with_name("test-performance-unreal-player.py").resolve()
spec = importlib.util.spec_from_file_location("unreal_cooked_qualification", SCRIPT)
cooked = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cooked)


class UnrealCookedStaging(unittest.TestCase):
    def setUp(self):
        local = cooked.unreal.ROOT / ".bubo/test-temp"
        local.mkdir(parents=True, exist_ok=True)
        scratch = tempfile.TemporaryDirectory(prefix="unreal-cooked-cpu-", dir=local)
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.basis = {"engineVersion": "5.6.1", "root": "Root", "hand": "HandR", "prop": "Hammer",
                      "audio": cooked.unreal.PLAYER_AUDIO_CLOCK | {"sha256": "a" * 64}}
        self.nonce, self.basis_sha, self.exe_sha = "d" * 32, "b" * 64, "c" * 64

    def report(self):
        observations = dict.fromkeys(("cookedActor", "morphSections", "twoActors", "bodyPreserved",
                                      "bodyPreservedAfterUnbind", "unbound", "audioPaused", "audioCancelled",
                                      "staleCallbacksRejected"), True)
        observations.update(leftPeak=0.825, rightPeak=0.16, otherLeft=0.075, otherRight=0.0,
                            leftMid=0.45, rightMid=0.08, leftReset=0.075, rightReset=0.0,
                            jawRadians=0.3, handMotionCm=2.0, propMotionCm=2.1, propAttachmentPath=["Hammer", "HandR"],
                            audioRate=24000, audioChannels=1, soundFrames=50500, playableStart=1200,
                            playableEnd=49200, seekStart=25200, advancingSamples=[1600, 2000, 2600], pauseSample=2600,
                            resumedSample=3100, seekFirstSample=25200, seekSample=25600, seekElapsedMs=40.5,
                            cancelSample=25900, callbackResolutionSamples=600)
        return {"schemaVersion": cooked.PLAYER_SCHEMA, "nonce": self.nonce, "basisSha256": self.basis_sha,
                "executableSha256": self.exe_sha, "engineVersion": self.basis["engineVersion"],
                "platform": "Win64", "observations": observations}

    @staticmethod
    def pe(machine=0x8664):
        # This is only a CPU preflight header, with no executable body.
        raw = bytearray(256)
        raw[:2] = b"MZ"
        struct.pack_into("<I", raw, 0x3C, 128)
        raw[128:132] = b"PE\0\0"
        struct.pack_into("<H", raw, 132, machine)
        struct.pack_into("<H", raw, 152, 0x020B)
        return raw

    def archive(self):
        archive = self.root / "archive"
        inner = archive / cooked.PLAYER_BINARY
        inner.parent.mkdir(parents=True)
        inner.write_bytes(self.pe())
        payload = archive / cooked.COOKED_PAYLOAD
        payload.mkdir(parents=True)
        (payload / "sample.pak").write_bytes(b"opaque CPU archive fixture")
        (archive / "Windows" / (cooked.NAME + ".exe")).write_bytes(b"bootstrap marker, never the tested executable")
        return archive, inner, payload

    def test_native_commands_use_only_fixed_options_and_quotes(self):
        cmd = r"C:\Windows\System32\cmd.exe"
        uat = r"C:\UE 5.6\Engine\Build\BatchFiles\RunUAT.bat"
        descriptor = r"C:\Disposable QA\project\BuboPerformanceFixture.uproject"
        archive = r"C:\Disposable QA\archive"
        command = cooked.uat_command(cmd, uat, descriptor, archive)
        self.assertTrue(command.startswith(f'{cmd} /d /s /v:off /c ""{uat}" BuildCookRun '))
        self.assertIn(f'"-project={descriptor}"', command)
        self.assertTrue(command.endswith(f'"-archivedirectory={archive}""'))
        self.assertIn("-targetplatform=Win64 -clientconfig=Development", command)
        self.assertIn("-build -cook -stage -pak -package -archive", command)
        for tail in ("&extra", "%ComSpec%", "!token!", '"-another', "^&late", "bad\narg", "bad;path", r"..\escape"):
            with self.subTest(tail=tail), self.assertRaisesRegex(ValueError, "without shell metacharacters"):
                cooked.uat_command(cmd, uat, descriptor, rf"C:\staging\{tail}")
        exe = archive + "\\" + cooked.PLAYER_BINARY.replace("/", "\\")
        handoff, receipt, log, user = (rf"C:\Disposable QA\{file}" for file in
                                      ("player-input", "player-result.json", "player.log", "player-user"))
        player = cooked.player_command(exe, handoff, receipt, log, user, self.nonce, self.basis_sha, self.exe_sha)
        self.assertTrue(player.startswith(f'"{exe}" '))
        self.assertIn(f'-BuboPlayerInput="{handoff}"', player)
        self.assertIn(f'-BuboResult="{receipt}"', player)
        self.assertIn(f'-UserDir="{user}"', player)
        self.assertNotIn("-nocompileeditor", command)
        self.assertNotIn("-NullRHI", player)
        self.assertNotIn("-NoSound", player)

    def test_exact_quiet_synthetic_source_is_exclusive(self):
        audio = self.root / "BuboFixtureTone.wav"
        identity = cooked.write_fixture_audio(audio)
        self.assertEqual(identity, self.basis["audio"] | {"sha256": cooked.staging.digest(audio)})
        with wave.open(str(audio), "rb") as stream:
            self.assertEqual(stream.getparams()[:4], (1, 2, 24000, 50500))
            self.assertEqual(stream.readframes(1200), bytes(2 * 1200))
            self.assertNotEqual(stream.readframes(48000), bytes(2 * 48000))
            self.assertEqual(stream.readframes(1300), bytes(2 * 1300))
        with self.assertRaises(FileExistsError):
            cooked.write_fixture_audio(audio)
        self.assertEqual(cooked.staging.digest(audio), identity["sha256"])

    def test_archive_requires_inner_x64_image_and_complete_cook(self):
        archive, inner, payload = self.archive()
        inventory, _ = cooked.snapshot_archive(archive)
        self.assertEqual(inventory["files"][cooked.PLAYER_BINARY]["sha256"], cooked.staging.digest(inner))
        other = payload / "secondary.utoc"
        other.write_bytes(b"example IoStore table")
        with self.assertRaisesRegex(ValueError, "incomplete IoStore"):
            cooked.snapshot_archive(archive)
        other.with_suffix(".ucas").write_bytes(b"example IoStore data")
        cooked.snapshot_archive(archive)
        inner.write_bytes(self.pe(0xAA64))
        with self.assertRaisesRegex(ValueError, "actual inner Win64 x64"):
            cooked.snapshot_archive(archive)
        inner.unlink()
        with self.assertRaisesRegex(ValueError, "No actual inner"):
            cooked.snapshot_archive(archive)

    def test_archive_detects_physical_replacement_extra_payload_and_links(self):
        archive, inner, payload = self.archive()
        captured = cooked.snapshot_archive(archive)
        replacement = self.root / "replacement"
        replacement.write_bytes(inner.read_bytes())
        os.replace(replacement, inner)
        replaced = cooked.snapshot_archive(archive)
        self.assertEqual(captured[0], replaced[0])
        self.assertNotEqual(captured, replaced)
        extra = payload / "added.pak"
        extra.write_bytes(b"different")
        self.assertNotEqual(replaced[0], cooked.snapshot_archive(archive)[0])
        extra.unlink()
        try:
            os.link(inner, payload / "alias")
        except OSError as error:
            self.skipTest(f"Hard links unavailable: {error}")
        with self.assertRaisesRegex(ValueError, "Linked, incomplete"):
            cooked.snapshot_archive(archive)

    def test_closed_cooked_source_rejects_an_unreviewed_plugin_or_source_file(self):
        project = self.root / "project"
        common = cooked.unreal.FIXTURE_FILES + tuple(f"Source/{cooked.NAME}/{name}" for name in cooked.unreal.RECEIVER_FILES)
        for name in common + cooked.PLAYER_FILES:
            source = project / name
            source.parent.mkdir(parents=True, exist_ok=True)
            source.write_text(name, encoding="ascii")
        cooked.source_inventory(project)
        for path in (project / "Source" / cooked.NAME / "Unexpected.cpp", project / "Config" / "Live.ini"):
            path.write_bytes(b"unreviewed fixture source")
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "Unexpected Unreal staged file"):
                cooked.source_inventory(project)
            path.unlink()
        (project / "Plugins").mkdir()
        with self.assertRaisesRegex(ValueError, "Unexpected Unreal project build input"):
            cooked.source_inventory(project)

    def test_second_editor_build_uses_the_disposable_game_source_before_cooking(self):
        project = self.root / "project"
        output = self.root / "evidence"
        ubt = self.root / "UnrealBuildTool.exe"
        steps = []

        def run(command, directory, log, timeout):
            if command == "fixed cook command":
                self.assertEqual((directory, log, timeout), (project, output / "cook.log", 321))
                self.archive()
                steps.append("cook")
                return
            self.assertEqual(command[:5], [str(ubt), cooked.NAME + "Editor", "Win64", "Development",
                                           f"-Project={project / (cooked.NAME + '.uproject')}"])
            self.assertEqual((directory, log, timeout), (project, output / "cook-editor-build.log", 99))
            steps.append("editor compile")

        with patch.object(cooked.staging, "run", side_effect=run):
            archive = cooked.build_cooked_archive(ubt, "fixed cook command", project, output, self.root / "archive",
                                                  SimpleNamespace(timeout=99, cook_timeout=321),
                                                  lambda: steps.append("source verification"))
        self.assertEqual(steps, ["source verification", "editor compile", "source verification", "cook", "source verification"])
        self.assertIn(cooked.PLAYER_BINARY, archive[0]["files"])

    def test_only_fixed_system_command_allows_an_existing_hardlink(self):
        command = self.root / "cmd.exe"
        command.write_bytes(b"CPU system executable stub")
        alias = self.root / "alternate.exe"
        try:
            os.link(command, alias)
        except OSError as error:
            self.skipTest(f"Hard links unavailable: {error}")
        with patch.object(cooked, "system_command_processor", return_value=command):
            identity, _ = cooked.system_command_identity(command)
            self.assertEqual(identity["sha256"], cooked.staging.digest(command))
            with self.assertRaisesRegex(ValueError, "only the Windows system"):
                cooked.system_command_identity(alias)
            with self.assertRaisesRegex(ValueError, "Linked, incomplete"):
                cooked.file_identity(command, 1024)

    @unittest.skipUnless(os.name == "nt", "Windows provides the system command processor.")
    def test_actual_fixed_system_command_can_be_measured(self):
        command = cooked.system_command_processor()
        identity, _ = cooked.system_command_identity(command)
        self.assertEqual(identity["sha256"], cooked.staging.digest(command))
        with_spaces = self.root / "fixture path"
        with_spaces.mkdir()
        tool = with_spaces / "RunUAT.bat"
        tool.write_bytes(b"@echo off\r\necho %~1\r\necho %~2\r\n")
        descriptor = with_spaces / "fixture.uproject"
        launched = subprocess.run(cooked.uat_command(command, tool, descriptor, with_spaces / "new archive"),
                                  cwd=self.root, capture_output=True, text=True, timeout=15)
        self.assertEqual(launched.returncode, 0, launched.stderr)
        self.assertEqual(launched.stdout.splitlines(), ["BuildCookRun", "-project=" + str(descriptor)])

    def test_report_admission_rejects_partial_editor_or_mocked_clock_claims(self):
        verify = lambda chosen: cooked.validate_player(chosen, self.basis, self.nonce, self.basis_sha, self.exe_sha)
        accepted = self.report()
        verify(accepted)
        for key, value in (("nonce", "0" * 32), ("basisSha256", "0" * 64), ("executableSha256", "0" * 64),
                           ("platform", "Editor"), ("engineVersion", "5.5.1"), ("observations", {"twoActors": True})):
            with self.subTest(key=key), self.assertRaises(ValueError):
                verify(accepted | {key: value})
        for key, value in (("audioCancelled", 1), ("pauseSample", 2599), ("seekSample", 25200),
                           ("seekFirstSample", 0), ("seekFirstSample", 25198), ("seekFirstSample", 25601),
                           ("seekElapsedMs", 0), ("seekElapsedMs", 1050), ("seekElapsedMs", True),
                           ("advancingSamples", [1600, 2000, 2600.0]), ("cancelSample", 49200),
                           ("callbackResolutionSamples", 4801), ("propAttachmentPath", ["Hammer", "Root", "HandR"]),
                           ("propMotionCm", False), ("rightPeak", 0.03)):
            with self.subTest(key=key), self.assertRaises(ValueError):
                verify(accepted | {"observations": accepted["observations"] | {key: value}})

    def test_report_resolution_must_cover_measured_callback_gaps_and_start_bound(self):
        accepted = self.report()
        observed = accepted["observations"]
        verify = lambda measures: cooked.validate_player(accepted | {"observations": measures}, self.basis,
                                                          self.nonce, self.basis_sha, self.exe_sha)
        verify(observed)
        for changed in ({"callbackResolutionSamples": 599},
                        {"advancingSamples": [6001, 6400, 6900], "pauseSample": 6900, "resumedSample": 7400}):
            with self.subTest(changed=changed), self.assertRaisesRegex(ValueError, "cooked audio clock"):
                verify(observed | changed)

    def test_editor_soundwave_proof_is_bound_to_the_original_waveform(self):
        project = self.root / "project"
        pickup = project / cooked.unreal.INPUTS
        pickup.mkdir(parents=True)
        audio = pickup / "BuboFixtureTone.wav"
        reviewed = cooked.write_fixture_audio(audio)
        basis = self.basis | {"audio": reviewed}
        receipt = {"schemaVersion": "bubo-unreal-editor-qualification/v1", "basis": basis,
                   "observations": {"audioImportVerified": True}}
        cooked.verify_editor_audio(receipt, basis, project)
        with self.assertRaisesRegex(ValueError, "SoundWave"):
            cooked.verify_editor_audio(receipt | {"observations": {"audioImportVerified": 1}}, basis, project)
        original = audio.read_bytes()
        audio.write_bytes(original[:-1] + bytes((original[-1] ^ 1,)))
        with self.assertRaisesRegex(ValueError, "SoundWave"):
            cooked.verify_editor_audio(receipt, basis, project)

    def test_run_does_not_accept_success_exit_without_report_or_changed_archive(self):
        archive, _, payload = self.archive()
        expected = cooked.snapshot_archive(archive)
        project = self.root / "project"
        input_base = project / cooked.unreal.INPUTS
        input_base.mkdir(parents=True)
        for file in ("curves.json", "routes.json"):
            (input_base / file).write_text("{}", encoding="ascii")
        selected = self.basis | {"routesSha256": cooked.staging.digest(input_base / "routes.json"),
                                 "curvesSha256": cooked.staging.digest(input_base / "curves.json")}
        folder, handoff = cooked.stage_handoff(self.root, project, selected)

        def invoke(run):
            with patch.object(cooked, "player_command", return_value="cpu test command"), patch.object(cooked.staging, "run", side_effect=run):
                return cooked.run_player(self.root, archive, expected, folder, handoff, selected, 70, lambda: None)

        with self.assertRaises(FileNotFoundError):
            invoke(lambda *_: None)
        (self.root / "player-work").rmdir()
        (self.root / "player-user").rmdir()
        with self.assertRaisesRegex(ValueError, "changed during playback"):
            invoke(lambda *_: (payload / "late.pak").write_bytes(b"changed during fake launcher"))
        self.assertFalse((self.root / "qualification.json").exists())

    def test_real_sealed_blender_package_stages_without_native_acceptance(self):
        selected = os.environ.get("BUBO_UNREAL_CPU_FIXTURE_PACKAGE")
        if not selected:
            self.skipTest("Supply the verified existing synthetic Blender package to exercise actual GLB conversion.")
        package = Path(selected).resolve()
        alias = SCRIPT.with_name("test-performance-unreal-staging.py")
        spec = importlib.util.spec_from_file_location("unreal_editor_staging_fixture", alias)
        editor_tests = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(editor_tests)
        content = self.root / "Content"
        forge = content / "Forge"
        forge.mkdir(parents=True)
        for name in ("Smith", "ForgeIdle"):
            (forge / f"{name}.uasset").write_bytes(b"opaque staging-only asset")
        (content / "BuboFixtureTone.uasset").write_bytes(b"opaque staging-only audio asset")
        inventory = cooked.unreal.inspect_content(content)
        content_sha = cooked.unreal.sha(cooked.unreal.canonical(inventory))
        package_sha = cooked.staging.digest(package / "package.json")
        sealed = cooked.unreal.strict_json(package / "package.json")
        routes, _, _ = editor_tests.route_case(inventory, content_sha, package_sha, sealed["glb"]["sha256"])
        routes_file = self.root / "routes.json"
        routes_file.write_bytes(cooked.unreal.canonical(routes))
        output = self.root / "prepared"
        result = subprocess.run([sys.executable, "-B", str(SCRIPT), "--prepare-only", "--content", str(content),
                                 "--content-sha256", content_sha, "--package", str(package), "--package-sha256",
                                 package_sha, "--routes", str(routes_file), "--routes-sha256", cooked.staging.digest(routes_file),
                                 "--output", str(output)], cwd=cooked.unreal.ROOT, timeout=65, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        prepared = json.loads((output / "preparation.json").read_bytes())
        self.assertEqual([prepared[key] for key in ("editor", "cook", "player")], ["not-run"] * 3)
        self.assertRegex(prepared["basis"]["audio"]["sha256"], re.compile("[0-9a-f]{64}"))
        self.assertFalse((output / "qualification.json").exists())
        self.assertFalse((output / "archive").exists())


if __name__ == "__main__":
    unittest.main()
