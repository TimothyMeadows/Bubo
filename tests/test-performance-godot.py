"""Run the synthetic face fixture with an existing Godot 4 editor or Windows export template."""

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
run/main_loop_type="BuboGodotPerformanceQualification"
run/main_scene="res://main.tscn"

[display]
window/size/viewport_width=720
window/size/viewport_height=420

[rendering]
renderer/rendering_method="gl_compatibility"
renderer/rendering_method.mobile="gl_compatibility"
'''
MAIN_SCENE = '''[gd_scene format=3]

[node name="Qualification" type="Node"]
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


def run(command, directory, log, timeout=75, expected_failure=None, runtime_log=None):
    with log.open("xb") as output:
        result = subprocess.run(command, cwd=directory, stdout=output, stderr=subprocess.STDOUT, timeout=timeout)
    captured = log.read_text(encoding="utf-8", errors="replace")
    text = captured
    if runtime_log is not None:
        if not runtime_log.is_file():
            raise RuntimeError(f"The exported player did not produce its own log. Inspect {log}.")
        text = runtime_log.read_text(encoding="utf-8", errors="replace")
    if expected_failure is not None:
        has_report = any(line.startswith(REPORT_PREFIX) for source in (captured, text) for line in source.splitlines())
        if result.returncode != 1 or expected_failure not in text or has_report:
            raise RuntimeError(f"{log.name} did not reject as expected. Inspect {log}.\n{text[-5000:]}")
        return text
    if result.returncode != 0 or "ERROR:" in captured or "ERROR:" in text:
        raise RuntimeError(f"{log.name} failed. Inspect {log}.\n{text[-5000:]}")
    return text


def write_json(path, value):
    with path.open("x", encoding="utf-8") as out:
        json.dump(value, out, indent=2)
        out.write("\n")


def git(*arguments):
    return subprocess.check_output(["git", *arguments], cwd=ROOT, text=True, timeout=5).strip()


def playback(godot, project_args, workdir, evidence, options, engine, expected_engine_digest, *, export_mode=None):
    standalone = export_mode is not None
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
    runtime_log = evidence / "player.log" if standalone else None
    entry = ["--log-file", str(runtime_log)] if standalone else ["--script", "res://" + SCRIPT.name]
    command = godot + flags + project_args + entry + ["--max-fps", "60", "--quit-after", "900", "--", *script_args]
    log = run(command, workdir, evidence / "playback.log", runtime_log=runtime_log)
    reports = [json.loads(line[len(REPORT_PREFIX):]) for line in log.splitlines() if line.startswith(REPORT_PREFIX)]
    if len(reports) != 1:
        raise RuntimeError(f"Missing complete Godot playback evidence. Inspect {evidence / 'playback.log'}.")
    observed = reports[0]
    architecture = "arm64" if standalone else options.expect_architecture
    if (not Path(observed["runtime_executable"]).samefile(engine)
            or observed["runtime_sha256"] != expected_engine_digest or digest(engine) != expected_engine_digest
            or (architecture and observed["runtime_architecture"] != architecture)
            or observed["export_template"] is not standalone or observed["debug_build"] is not (export_mode != "release")):
        raise RuntimeError("The running Godot binary, architecture or build mode differs from the selection.")
    images = {name.name: digest(name) for name in evidence.glob("*.png")}
    if not options.headless_display and set(images) != {"two-actors.png", "paused.png", "held.png"}:
        raise RuntimeError("Godot did not produce each requested rendered frame.")
    if images and not observed["pause"]["rendered"]:
        raise RuntimeError("Godot did not compare its rendered pause and hold.")
    return {"images": images, "log_sha256": digest(runtime_log or evidence / "playback.log"), "observed": observed}


def standalone_player(godot, project, evidence, options, inputs, template, export_mode, editor_version):
    runtime = evidence / "windows-arm64-game"
    runtime.mkdir()
    empty = evidence / "standalone-empty-cwd"
    empty.mkdir()
    player = runtime / "synthetic-performance.exe"
    pack = player.with_suffix(".pck")
    staged_template = evidence / f"windows_{export_mode}_arm64.exe"
    shutil.copyfile(template, staged_template)
    if digest(staged_template) != options.template_sha256:
        raise ValueError("The staged Godot export template differs from the selected digest.")
    source = evidence / "standalone-project"
    shutil.copytree(project, source, ignore=shutil.ignore_patterns(".godot", "*.import", "export_presets.cfg"))
    shutil.copyfile(source / "performance.glb", source / "fixture-glb.bin")
    standalone_inputs = {**inputs, "engine_sha256": options.template_sha256, "expected_architecture": "arm64"}
    (source / "fixture-inputs.json").write_text(json.dumps(standalone_inputs, indent=2) + "\n", encoding="utf-8")
    (source / "export_presets.cfg").write_text(EXPORT_PRESET + '\n' + '\n'.join([
        f'custom_template/{export_mode}={json.dumps(staged_template.as_posix(), ensure_ascii=False)}',
        'application/modify_resources=false',
        'binary_format/embed_pck=false',
        'debug/export_console_wrapper=0',
        '']), encoding="utf-8")
    run(godot + ["--headless", "--path", str(source), "--editor", "--import"], source, evidence / "import-player.log")
    run(godot + ["--headless", "--path", str(source), f"--export-{export_mode}", "Synthetic Windows ARM64", str(player)],
        source, evidence / "export-player.log")
    if set(runtime.iterdir()) != {player, pack} or digest(player) != options.template_sha256:
        raise RuntimeError("Expected exactly the verified template executable and its separate exported PCK.")
    pack_sha256 = digest(pack)
    result = playback([str(player)], [], empty, evidence / "standalone-playback", options, player,
        options.template_sha256, export_mode=export_mode)
    if export_mode == "release":
        runtime_log = evidence / "release-wrong-audio-player.log"
        marker = "The diagnostic WAV differs from the admitted bytes."
        run([str(player), "--display-driver", "headless", "--audio-driver", "Dummy", "--log-file", str(runtime_log),
            "--quit-after", "240", "--", "--negative-audio-identity"], empty, evidence / "release-wrong-audio.log",
            expected_failure=marker, runtime_log=runtime_log)
        result["wrong_audio_identity_rejected"] = {"log_sha256": digest(runtime_log), "diagnostic": marker}
    if options.check_seek_rejections:
        negatives = evidence / "standalone-negative-controls"
        negatives.mkdir()
        result["wrong_trim_rejected"] = seek_negatives([str(player)], [], empty, negatives, options, standalone=True)
    if result["observed"]["engine"] != editor_version or digest(pack) != pack_sha256 or digest(player) != options.template_sha256:
        raise RuntimeError("The exported pack, executable or Godot build identity changed.")
    return {"export_mode": export_mode, "executable_sha256": options.template_sha256, "pack_sha256": pack_sha256,
        "pack_bytes": pack.stat().st_size, **result}


def seek_negatives(godot, project_args, workdir, evidence, options, *, standalone=False):
    flags, script_args = ["--display-driver", "headless"], []
    if options.audio_driver:
        flags += ["--audio-driver", options.audio_driver]
    if options.require_hardware_audio:
        script_args.append("--require-hardware-audio")
    results = {}
    for name, action, direction in (("resume", "Resume", 1), ("playing", "Playing seek", -1)):
        log = evidence / f"wrong-{name}-trim.log"
        runtime_log = evidence / f"wrong-{name}-trim-player.log" if standalone else None
        entry = ["--log-file", str(runtime_log)] if standalone else ["--script", "res://" + SCRIPT.name]
        marker = f"{action} started at the wrong decoded offset"
        text = run(godot + flags + project_args + entry + ["--max-fps", "60", "--quit-after", "240", "--", *script_args,
            f"--negative-{name}-trim"], workdir, log, expected_failure=marker, runtime_log=runtime_log)
        match = re.search(re.escape(marker) + r" \((-?\d+) samples\)", text)
        if match is None or direction * int(match[1]) <= 480:
            raise RuntimeError("Wrong-trim control did not measure the intended decoded offset error.")
        results[name] = {"log_sha256": digest(runtime_log or log), "diagnostic": marker, "offset_error_samples": int(match[1])}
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
    templates = parser.add_mutually_exclusive_group()
    templates.add_argument("--windows-arm64-debug-template", type=Path, help="Also run a full Windows ARM64 debug export")
    templates.add_argument("--windows-arm64-release-template", type=Path, help="Also run a full Windows ARM64 release export")
    parser.add_argument("--template-sha256", help="Exact SHA-256 of the selected Windows ARM64 export template")
    parser.add_argument("--expect-architecture", default="", help="Expected Godot binary architecture such as arm64")
    parser.add_argument("--check-seek-rejections", action="store_true", help="Verify both seek paths reject a full trim error")
    options = parser.parse_args()
    template = None
    selected_template = options.windows_arm64_release_template or options.windows_arm64_debug_template
    export_mode = "release" if options.windows_arm64_release_template is not None else "debug"
    if selected_template is not None:
        if sys.platform != "win32" or not re.fullmatch(r"[0-9a-f]{64}", options.template_sha256 or ""):
            parser.error("A standalone export requires Windows and an exact --template-sha256.")
        template = selected_template.resolve(strict=True)
        if not template.is_file() or digest(template) != options.template_sha256:
            parser.error("The selected Godot export template differs from its digest.")
    elif options.template_sha256 is not None:
        parser.error("--template-sha256 requires a Windows ARM64 export template.")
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
    (project / "main.tscn").write_text(MAIN_SCENE, encoding="utf-8")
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
              "test_sha256": digest(project / SCRIPT.name), "project": playback(godot, ["--path", str(project)],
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
        report["wrong_trim_rejected"] = seek_negatives(godot, ["--path", str(project)], project, evidence, options)
    if template is not None:
        report["standalone"] = standalone_player(godot, project, evidence, options, inputs, template, export_mode,
            report["project"]["observed"]["engine"])
    for lane in ("project", "pack", "standalone"):
        if lane in report and any(report[lane]["observed"][key] != inputs[key]
                for key in ("package_sha256", "curves_sha256", "audio_sha256")):
            raise RuntimeError(f"The {lane} player observed a different fixture identity.")
    write_json(evidence / "qualification.json", report)
    print(f"PASS: Godot synthetic playback in {evidence}")


if __name__ == "__main__":
    main()
