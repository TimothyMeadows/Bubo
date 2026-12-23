"""Focused fixture and evidence checks for the Godot qualification runner."""

import hashlib
import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

runner_path = Path(__file__).with_name("test-performance-godot.py")
spec = importlib.util.spec_from_file_location("godot_qualification", runner_path)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class GodotStagingTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="bubo-godot-staging-")
        self.addCleanup(temp.cleanup)
        self.source = Path(temp.name) / "source"
        self.source.mkdir()
        self.project = Path(temp.name) / "project"
        self.project.mkdir()
        (self.source / "performance.glb").write_bytes(b"original fixture glb")
        (self.source / "bindings.json").write_bytes(b"original bindings")
        self.manifest = {
            "clock": {"rate": 24000, "length": "48000"},
            "glb": {"sha256": runner.digest(self.source / "performance.glb")},
            "bindings": {"sha256": runner.digest(self.source / "bindings.json")},
        }
        raw = json.dumps(self.manifest).encode()
        (self.source / "package.json").write_bytes(raw)
        self.digest = hashlib.sha256(raw).hexdigest()

    def test_manifest_is_authenticated_before_parsing(self):
        (self.source / "package.json").write_bytes(b"invalid json")
        with self.assertRaisesRegex(ValueError, "staged package manifest differs"):
            runner.stage_package(self.source, self.project, self.digest)

    def test_parser_uses_the_authenticated_staged_snapshot(self):
        real_copy = shutil.copyfile

        def copy_and_replace_manifest(source, destination):
            real_copy(source, destination)
            if source.name == "package.json":
                source.write_bytes(b"source manifest changed after its staged copy")

        with patch.object(runner.shutil, "copyfile", side_effect=copy_and_replace_manifest):
            self.assertEqual(runner.stage_package(self.source, self.project, self.digest), self.manifest)

    def test_changed_dependencies_cannot_inherit_replacement_metadata(self):
        real_copy = shutil.copyfile

        def copy_and_replace_source(source, destination):
            real_copy(source, destination)
            if source.name == "package.json":
                changed = self.source / "performance.glb"
                changed.write_bytes(b"replacement fixture")
                replacement = {**self.manifest, "glb": {"sha256": runner.digest(changed)}}
                source.write_bytes(json.dumps(replacement).encode())

        with patch.object(runner.shutil, "copyfile", side_effect=copy_and_replace_source):
            with self.assertRaisesRegex(ValueError, "staged performance.glb differs from its authenticated manifest"):
                runner.stage_package(self.source, self.project, self.digest)

    def test_native_rejection_requires_deliberate_exit_and_evidence_in_actual_player_log(self):
        marker = "The diagnostic WAV differs from the admitted bytes."
        success = runner.REPORT_PREFIX + '{}\n'
        cases = (
            (1, "", marker, True),
            (1, success, marker, False),
            (1, "", marker + "\n" + success, False),
            (2, "", marker, False),
            (1, marker, "", False),
        )
        for index, (exit_code, captured, observed, accepted) in enumerate(cases):
            with self.subTest(index=index):
                capture_log = self.project / f"capture-{index}.log"
                player_log = self.project / f"player-{index}.log"
                player_log.write_text(observed, encoding="utf-8")

                def run_child(command, *, stdout, **_):
                    stdout.write(captured.encode("utf-8"))
                    return runner.subprocess.CompletedProcess(command, exit_code)

                with patch.object(runner.subprocess, "run", side_effect=run_child):
                    args = (["fixture-player"], self.project, capture_log)
                    if accepted:
                        self.assertEqual(runner.run(*args, expected_failure=marker, runtime_log=player_log), marker)
                    else:
                        with self.assertRaisesRegex(RuntimeError, "did not reject as expected"):
                            runner.run(*args, expected_failure=marker, runtime_log=player_log)


if __name__ == "__main__":
    unittest.main()
