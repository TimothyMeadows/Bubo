"""Run the original synthetic face fixture with an existing Godot 4 editor binary."""

import argparse
import hashlib
import json
import math
import re
import shutil
import struct
import subprocess
import sys
import wave
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ENGINES = ROOT / "resources/model-to-performance/engines"
SCRIPT = ROOT / "tests/performance-godot/qualification.gd"
PACKAGE = ("package.json", "bindings.json", "performance.glb")
REPORT_PREFIX = "BUBO_GODOT_PERFORMANCE "
PROJECT = '''config_version=5

[application]
config/name="Bubo synthetic performance qualification"

[display]
window/size/viewport_width=720
window/size/viewport_height=420

[rendering]
renderer/rendering_method="gl_compatibility"
renderer/rendering_method.mobile="gl_compatibility"
'''
EXPORT_PRESET = '''[preset.0]
name="Synthetic Windows ARM64"
platform="Windows Desktop"
runnable=true
export_filter="all_resources"
include_filter="*.json,fixture-glb.bin,diagnostic-wav.bin"
exclude_filter=""
script_export_mode=0

[preset.0.options]
binary_format/architecture="arm64"
'''


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            value.update(block)
    return value.hexdigest()


def stage_package(package, project, expected):
    entries = list(package.iterdir())
    if {entry.name for entry in entries} != set(PACKAGE) or any(entry.is_symlink() or not entry.is_file() for entry in entries):
        raise ValueError("Use the exact three-file portable fixture inventory.")
    for name in PACKAGE:
        shutil.copyfile(package / name, project / name)
    staged = (project / "package.json").read_bytes()
    if hashlib.sha256(staged).hexdigest() != expected:
        raise ValueError("The staged package manifest differs from the verified source digest.")
    sealed = json.loads(staged)
    if sealed["clock"] != {"rate": 24000, "length": "48000"} or sealed.get("audio") is not None:
        raise ValueError("Use the unvoiced two-second installed Blender fixture.")
    for name, key in (("performance.glb", "glb"), ("bindings.json", "bindings")):
        if digest(project / name) != sealed[key]["sha256"]:
            raise ValueError(f"The staged {name} differs from its authenticated manifest.")
    return sealed


def diagnostic_wav(path):
    rate, length, start, end = 24_000, 50_500, 1_200, 49_200
    pcm = bytearray(length * 2)
    for sample in range(start, end):
        value = math.floor(3000 * math.sin(2 * math.pi * 220 * sample / rate) + 0.5)
        struct.pack_into("<h", pcm, sample * 2, value)
    with wave.open(str(path), "wb") as audio:
        audio.setparams((1, 2, rate, 0, "NONE", "not compressed"))
        audio.writeframes(pcm)


def run(command, directory, log, timeout=75, expected_failure=None):
    with log.open("xb") as output:
        result = subprocess.run(command, cwd=directory, stdout=output, stderr=subprocess.STDOUT, timeout=timeout)
    text = log.read_text(encoding="utf-8", errors="replace")
    if expected_failure is not None:
        if result.returncode == 0 or expected_failure not in text or any(line.startswith(REPORT_PREFIX) for line in text.splitlines()):
            raise RuntimeError(f"{log.name} did not reject as expected. Inspect {log}.\n{text[-5000:]}")
        return text
    if result.returncode != 0 or "ERROR:" in text:
        raise RuntimeError(f"{log.name} failed. Inspect {log}.\n{text[-5000:]}")
    return text


def write_json(path, value):
    with path.open("x", encoding="utf-8") as out:
        json.dump(value, out, indent=2)
        out.write("\n")


def git(*arguments):
    return subprocess.check_output(["git", *arguments], cwd=ROOT, text=True, timeout=5).strip()


def playback(godot, project_args, workdir, evidence, options, engine, expected_engine_digest):
    evidence.mkdir()
    flags, script_args = [], []
    if options.audio_driver:
        flags += ["--audio-driver", options.audio_driver]
    if options.headless_display:
        flags += ["--display-driver", "headless"]
    else:
        script_args += ["--capture", str(evidence)]
    if options.require_hardware_audio:
        script_args += ["--require-hardware-audio"]
    command = godot + flags + project_args + ["--script", "res://" + SCRIPT.name,
        "--max-fps", "60", "--quit-after", "900", "--", *script_args]
    log = run(command, workdir, evidence / "playback.log")
    reports = [json.loads(line[len(REPORT_PREFIX):]) for line in log.splitlines() if line.startswith(REPORT_PREFIX)]
    if len(reports) != 1:
        raise RuntimeError(f"Missing complete Godot playback evidence. Inspect {evidence / 'playback.log'}.")
    observed = reports[0]
    if (not Path(observed["runtime_executable"]).samefile(engine)
            or observed["runtime_sha256"] != expected_engine_digest or digest(engine) != expected_engine_digest
            or (options.expect_architecture and observed["runtime_architecture"] != options.expect_architecture)):
        raise RuntimeError("The running Godot binary or architecture differs from the selected engine.")
    images = {name.name: digest(name) for name in evidence.glob("*.png")}
    if not options.headless_display and set(images) != {"two-actors.png", "paused.png", "held.png"}:
        raise RuntimeError("Godot did not produce each requested rendered frame.")
    if images and not observed["pause"]["rendered"]:
        raise RuntimeError("Godot did not compare its rendered pause and hold.")
    return {"images": images, "observed": observed}


def seek_negatives(godot, project, evidence, options):
    flags, script_args = ["--display-driver", "headless"], []
    if options.audio_driver:
        flags += ["--audio-driver", options.audio_driver]
    if options.require_hardware_audio:
        script_args.append("--require-hardware-audio")
    results = {}
    for name, action, direction in (("resume", "Resume", 1), ("playing", "Playing seek", -1)):
        log = evidence / f"wrong-{name}-trim.log"
        marker = f"{action} started at the wrong decoded offset"
        text = run(godot + flags + ["--path", str(project), "--script", "res://" + SCRIPT.name, "--max-fps", "60",
            "--quit-after", "240", "--", *script_args, f"--negative-{name}-trim"], project, log, expected_failure=marker)
        match = re.search(re.escape(marker) + r" \((-?\d+) samples\)", text)
        if match is None or direction * int(match[1]) <= 480:
            raise RuntimeError("Wrong-trim control did not measure the intended decoded offset error.")
        results[name] = {"log_sha256": digest(log), "diagnostic": marker, "offset_error_samples": int(match[1])}
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--godot", type=Path, required=True, help="Existing Godot 4 editor executable")
    parser.add_argument("--package", type=Path, required=True, help="Portable synthetic package directory")
    parser.add_argument("--package-sha256", required=True, help="Exact package digest from the fixture producer")
    parser.add_argument("--evidence", type=Path, required=True, help="Fresh evidence directory")
    parser.add_argument("--audio-driver", help="Selected Godot audio driver such as WASAPI")
    parser.add_argument("--require-hardware-audio", action="store_true", help="Require a non-Dummy output driver")
    parser.add_argument("--headless-display", action="store_true", help="Use a headless display while retaining the selected audio driver")
    parser.add_argument("--pack", action="store_true", help="Also export a Windows ARM64 PCK and play it from an empty directory")
    parser.add_argument("--expect-architecture", default="", help="Expected Godot binary architecture such as arm64")
    parser.add_argument("--check-seek-rejections", action="store_true", help="Verify both seek paths reject a full trim error")
    options = parser.parse_args()
    executable = options.godot.resolve(strict=True)
    engine = executable
    if executable.name.lower().endswith("_console.exe"):
        engine = executable.with_name(executable.name[:-len("_console.exe")] + ".exe").resolve(strict=True)
    engine_digest = digest(engine)
    package = options.package.resolve(strict=True)
    evidence = options.evidence.resolve()
    evidence.mkdir()
    project = evidence / "project"
    project.mkdir()

    sealed = stage_package(package, project, options.package_sha256)
    converted = evidence / "curves.json"
    run([sys.executable, str(ENGINES / "export-native-curves.py"), "--package", str(project),
         "--package-sha256", options.package_sha256, "--output", str(converted)], ROOT, evidence / "convert.log")
    shutil.copyfile(converted, project / converted.name)
    driver = project / "performance_face_driver.gd"
    shutil.copyfile(ENGINES / "godot/performance_face_driver.gd", driver)
    shutil.copyfile(SCRIPT, project / SCRIPT.name)
    (project / "project.godot").write_text(PROJECT, encoding="utf-8")
    diagnostic = evidence / "diagnostic.wav"
    diagnostic_wav(diagnostic)
    shutil.copyfile(diagnostic, project / "diagnostic-wav.bin")
    inputs = {"package_sha256": options.package_sha256, "glb_sha256": sealed["glb"]["sha256"],
              "bindings_sha256": sealed["bindings"]["sha256"],
              "engine_sha256": engine_digest, "expected_architecture": options.expect_architecture,
              "rig_fingerprint": sealed["rigFingerprint"], "curves_sha256": digest(converted),
              "audio_sha256": digest(diagnostic)}
    write_json(project / "fixture-inputs.json", inputs)
    godot = [str(executable)]
    run(godot + ["--headless", "--path", str(project), "--editor", "--import"], project, evidence / "import.log")
    report = {"revision": git("rev-parse", "HEAD"), "source_dirty": bool(git("status", "--porcelain")),
              "godot_launcher_sha256": digest(executable), "engine_sha256": engine_digest, "driver_sha256": digest(driver),
              "test_sha256": digest(SCRIPT), "project": playback(godot, ["--path", str(project)],
                  project, evidence / "project-playback", options, engine, engine_digest)}
    if options.pack:
        shutil.copyfile(project / "performance.glb", project / "fixture-glb.bin")
        (project / "export_presets.cfg").write_text(EXPORT_PRESET, encoding="utf-8")
        pack = evidence / "synthetic-performance.pck"
        run(godot + ["--headless", "--path", str(project), "--export-pack", "Synthetic Windows ARM64", str(pack)],
            project, evidence / "export-pack.log")
        clean = evidence / "empty-runtime"
        clean.mkdir()
        report["pack"] = {"sha256": digest(pack), "bytes": pack.stat().st_size,
                          **playback(godot, ["--main-pack", str(pack)], clean, evidence / "pack-playback", options, engine, engine_digest)}
    if options.check_seek_rejections:
        report["wrong_trim_rejected"] = seek_negatives(godot, project, evidence, options)
    write_json(evidence / "qualification.json", report)
    print(f"PASS: Godot synthetic playback in {evidence}")


if __name__ == "__main__":
    main()
