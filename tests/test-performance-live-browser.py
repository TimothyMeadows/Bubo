"""Qualify prepared live playback through the protected apphost and a local browser."""

import argparse
from hashlib import sha256
from importlib.util import module_from_spec, spec_from_file_location
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import unittest


HERE = Path(__file__).resolve().parent
sys.dont_write_bytecode = True
spec = spec_from_file_location("browser_live_fixture", HERE / "test-performance-live-device.py")
device_fixture = module_from_spec(spec)
spec.loader.exec_module(device_fixture)
live = device_fixture.live
native = device_fixture.native
TASK = "buffered-browser-fixture"
PROFILE = device_fixture.PROFILE
LENGTH = device_fixture.LENGTH
RATE = device_fixture.RATE
RESULT_SCHEMA = "bubo-buffered-live-browser-qualification/v1"
OBSERVATION_SECONDS = 55


def stage_portable(source, destination, package_sha):
    source = source.absolute()
    native.require(source.resolve(strict=True) == source and source.is_dir() and
                   {item.name for item in source.iterdir()} == {"package.json", "bindings.json", "performance.glb"},
                   "Use a physical, sealed synthetic Blender package directory.")
    destination.mkdir()
    package_ref = {"path": "package.json", "sha256": package_sha}
    package, _ = native.document(source, package_ref, 262_144)
    native.require(package.get("schemaVersion") == "hephaera-performance-package/v1" and package.get("audio") is None and
                   package.get("clock") == {"rate": RATE, "length": "48000"},
                   "Select the standard two-second silent Blender actor fixture.")
    files = {"package.json": (package_sha, 262_144)}
    for key, name, limit in (("bindings", "bindings.json", 262_144), ("glb", "performance.glb", 16 * 1024 * 1024)):
        identity = package[key]
        native.require(identity.get("path") == name, "The runtime inventory does not name the expected fixture file.")
        files[name] = (native.digest(identity["sha256"]), limit)
    for name, (expected, limit) in files.items():
        path = native.project_path(source, name)
        with native.held_file(path, limit) as stream:
            data = stream.read(limit + 1)
            native.require(len(data) <= limit and sha256(data).hexdigest() == expected,
                           f"The sealed browser source changed: {name}.")
        with (destination / name).open("xb") as target:
            target.write(data)
    verify_portable(destination, files)
    return native.digest(package["rigFingerprint"]), files


def verify_portable(directory, files):
    native.require({item.name for item in directory.iterdir()} == set(files), "The staged portable inventory changed.")
    for name, (expected, limit) in files.items():
        native.hash_file(native.project_path(directory, name), expected, limit)


def retire_browser(process):
    if process is None or process.poll() is not None:
        return
    # The launched Node controller owns its browser descendants. Its normal timeout runs its own cleanup.
    taskkill = Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"
    try:
        subprocess.run([str(taskkill), "/pid", str(process.pid), "/t", "/f"],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=8, check=False)
    finally:
        device_fixture.stop_process(process, allow_exit=False)


def run_case(options, binary, root, portable, dispatch, control, terminal):
    client_script = HERE / "test-performance-live-browser.mjs"
    command = [str(options.node), str(client_script), "--playwright", str(options.playwright),
               "--browser", str(options.browser), "--three", str(options.three), "--package", str(portable),
               "--package-sha256", options.package_sha256, "--evidence", str(root / "browser")]
    request, request_ref, _, context_ref = dispatch
    host_command = [str(binary), native.WORKFLOW, "stream", "--api-version", "2", "--root", str(root),
                    "--request", request_ref["path"], "--host-context", context_ref["path"]]
    native.require(request["stream"]["endpoint"] == control["endpoint"], "The local apphost and browser endpoints differ.")
    body = json.dumps(dict(control, terminal=terminal), allow_nan=False).encode("utf-8")
    native.require(len(body) < live.MAX_CONTROL, "The synthetic browser control exceeds its private byte bound.")
    with tempfile.TemporaryFile(dir=root) as packet:
        packet.write(body)
        packet.seek(0)
        client = apphost = None
        client_log = apphost_log = None
        try:
            flags = subprocess.CREATE_NO_WINDOW
            client = subprocess.Popen(command, cwd=root, stdin=packet, stdout=subprocess.PIPE,
                                      stderr=subprocess.PIPE, creationflags=flags)
            client_log = live.BoundedOutput(client.stderr)
            apphost = subprocess.Popen(host_command, cwd=root, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                       stderr=subprocess.PIPE, creationflags=flags)
            apphost_log = live.BoundedOutput(apphost.stderr)
            return live.supervise(apphost, client, time.monotonic() + OBSERVATION_SECONDS)
        finally:
            try:
                retire_browser(client)
            finally:
                device_fixture.stop_process(apphost, allow_exit=True)
                for name, log in (("browser-stderr.log", client_log), ("bubo-stderr.log", apphost_log)):
                    if log is None:
                        continue
                    log.done.wait(1)
                    (root / name).write_bytes(log.bytes)


def validate_progress(browser, terminal):
    progress = browser["progress"]
    names = ("queued", "handedToPlayback", "presented")
    native.require(isinstance(progress, dict) and set(progress) == set(names) and
                   all(type(progress[name]) is str and re.fullmatch(r"0|[1-9][0-9]{0,4}", progress[name]) for name in names),
                   "The browser must report exact prepared-session frame counts.")
    queued, handed, played = (int(progress[name]) for name in names)
    native.require(0 < played <= handed <= queued <= LENGTH and
                   ((played == handed == queued == LENGTH) if terminal == "close" else (played < handed and queued < LENGTH)),
                   "The browser did not prove full drain or active buffered interruption.")
    expected = {"frames": str(handed), "sha256": sha256(device_fixture.pcm16_bytes(device_fixture.tone_samples()[:handed])).hexdigest()}
    native.require(browser["wirePcm16"] == expected, "The observed pipe PCM differs from the admitted synthetic sample prefix.")
    return progress


def verify_png(root, reference, filename):
    native.require(reference.get("file") == filename, "Invalid screenshot identity.")
    with native.held_file(native.project_path(root, f"browser/{filename}"), 4 * 1024 * 1024, minimum=24) as stream:
        image = stream.read()
    identity = native.digest(reference["sha256"])
    native.require(image[:16] == b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR" and
                   0 < int.from_bytes(image[16:20], "big") <= 1920 and 0 < int.from_bytes(image[20:24], "big") <= 1080 and
                   sha256(image).hexdigest() == identity, "The rendered browser screenshot changed.")
    return identity


def validate_browser(browser, control, root, terminal, portable_files):
    progress = validate_progress(browser, terminal)
    report = browser["report"]
    ticket = control["opened"]["ticket"]
    native.require(report.get("schemaVersion") == "bubo-live-browser-proof/v1" and report.get("status") == "passed" and
                   report.get("terminal") == terminal and report.get("profile") == PROFILE and report.get("progress") == progress and
                   report.get("ticket") == ticket and browser.get("ticket") == ticket,
                   "The browser and protected pipe report different sessions or frame counts.")
    played = int(progress["presented"])
    rendered = report["browser"]
    exact = device_fixture.tone_samples()[:played]
    native.require(rendered.get("muted") is True and type(rendered.get("sampleRate")) is int and rendered["sampleRate"] == RATE and
                   type(rendered.get("renderQuanta")) is int and 1 <= rendered["renderQuanta"] <= 16_000 and
                   type(rendered.get("nonzeroSamples")) is int and rendered["nonzeroSamples"] == sum(bool(value) for value in exact) and
                   rendered.get("pcmSha256") == sha256(device_fixture.pcm16_bytes(exact)).hexdigest(),
                   "The worklet did not render the exact reported PCM prefix at the admitted sample rate.")
    lag = rendered["poseSampleLag"]
    native.require(type(lag.get("count")) is int and 3 <= lag["count"] <= 16_000 and
                   type(lag.get("maximum")) is int and native.finite(lag.get("mean")) and
                   0 <= lag["mean"] <= lag["maximum"] <= played,
                   "The scene must record bounded pose lag against observed worklet samples.")
    event = report["events"]["jaw-sustain"]
    native.require(type(event.get("tick")) is str and re.fullmatch(r"[1-9][0-9]{0,4}", event["tick"]),
                   "The jaw measurement needs an exact rendered sample tick.")
    tick = int(event["tick"])
    native.require(device_fixture.WINDOW[0] <= tick <= device_fixture.WINDOW[1] and tick <= played and
                   native.finite(event["value"]) and 0.69 <= event["value"] <= 0.71 and
                   native.finite(event["signedJawRadians"]) and abs(event["signedJawRadians"] - 0.3) <= 0.001,
                   "The real actor did not present the calibrated jaw at a rendered utterance sample.")
    starvation = rendered["starvation"]
    native.require(all(type(starvation.get(name)) is int for name in ("tick", "outputFrames", "resumedAt")) and
                   4800 <= starvation["tick"] <= 14400 and starvation["tick"] < starvation["resumedAt"] <= played and
                   starvation["outputFrames"] >= 128 and
                   native.finite(starvation["heldJawRadians"]) and abs(starvation["heldJawRadians"] - 0.3) <= 0.001,
                   "The browser must observe silent starvation quanta, held pose and resumed consumption.")
    baseline = rendered["baseline"]
    native.require(baseline.get("rigFingerprint") == control["rig"]["rigFingerprint"] and baseline.get("bodyClip") == "ForgeIdle" and
                   native.finite(baseline.get("calibratedJawRadians")) and abs(baseline["calibratedJawRadians"] - 0.3) <= 0.001 and
                   all(native.finite(baseline.get(name)) and 0.00001 < baseline[name] < 100 for name in
                       ("bodyHandDisplacement", "bodyPropDisplacement")) and
                   native.finite(baseline.get("oppositeJawRadians")) and abs(baseline["oppositeJawRadians"]) <= 0.001 and
                   type(baseline.get("drawCalls")) is int and baseline["drawCalls"] > 0,
                   "The rendered scene lacks measured body, prop or independent actor evidence.")
    cancellation = rendered.get("cancellation")
    if terminal == "close":
        native.require(cancellation is None, "A normally closed browser session must finish its render drain.")
    else:
        native.require(isinstance(cancellation, dict) and all(type(cancellation.get(field)) is int for field in
                           ("consumed", "queued", "resetGeneration", "resetConsumed", "silentFrames")) and
                       cancellation["consumed"] == played and cancellation["queued"] == int(progress["handedToPlayback"]) - played and
                       cancellation["resetGeneration"] == ticket["generation"] + 1 and
                       cancellation["resetConsumed"] == 0 and cancellation["silentFrames"] >= 128 and
                       cancellation.get("stalePipeRejected") is True and cancellation.get("staleWorkletRejected") is True,
                       "The browser must interrupt queued audio, reset and reject the retired actor generation.")
    native.require(browser.get("packageSha256") == portable_files["package.json"][0] and
                   all(browser["served"].get(f"/asset/{name}") == expected for name, (expected, _) in portable_files.items()),
                   "The browser did not load the exact sealed asset inventory.")
    verify_png(root, browser["screenshot"], "playback.png")
    captures = browser["poseCaptures"]
    native.require(set(captures) == {"held", "neutral"} and
                   verify_png(root, captures["held"], "held.png") != verify_png(root, captures["neutral"], "neutral.png"),
                   "The held jaw and neutral render evidence must show distinct pixels.")
    return progress


def qualify(options):
    if os.name != "nt":
        raise native.NotRun("The live browser harness currently qualifies the protected Windows apphost and browser.")
    evidence = options.evidence.absolute()
    parent = evidence.parent
    native.require(parent.resolve(strict=True) == parent and parent.is_dir(), "Use a fresh output under a physical directory.")
    package = options.package.absolute()
    native.require(not evidence.is_relative_to(package), "Keep private browser evidence outside the sealed asset directory.")
    for name in ("node", "browser", "playwright", "three"):
        setattr(options, name, getattr(options, name).absolute().resolve(strict=True))
    bounds = (options.bubo.absolute().parent, options.node.parent, options.browser.parent,
              options.playwright.parent, options.three)
    native.require(not any(evidence.is_relative_to(directory) for directory in bounds),
                   "Keep browser evidence outside the selected runtime and tool installations.")
    evidence.mkdir()
    portable = evidence / "portable"
    rig, portable_files = stage_portable(package, portable, native.digest(options.package_sha256))
    binary, caps, build = native.check_runtime(options.bubo, evidence, options.revision, options.catalogue, options.build_receipt_sha256)
    native.require(caps.get("performance", {}).get("bufferedPlayback") ==
                   {"operation": "stream", "profile": PROFILE, "transport": "local-named-pipe",
                    "endpointPrefix": "bubo-face-", "providerInference": False},
                   "The exact apphost must advertise the protected prepared PCM profile.")
    cases = {}
    for generation, terminal in enumerate(("close", "cancel"), start=1):
        root = evidence / terminal
        root.mkdir()
        dispatch, control, sources = device_fixture.fixture(root, rig_fingerprint=rig, generation=generation, task=TASK)
        envelope, browser = run_case(options, binary, root, portable, dispatch, control, terminal)
        progress = validate_browser(browser, control, root, terminal, portable_files)
        native.hash_file(options.browser, native.digest(browser["browserBinarySha256"]), 256 * 1024 * 1024)
        result = device_fixture.verify_session_outcome(root, dispatch, control, envelope, progress, terminal, build)
        for source in sources.values():
            native.hash_file(native.project_path(root, source["path"]), source["sha256"], 1_048_576)
        verify_portable(portable, portable_files)
        cases[terminal] = {**result, "sources": sources, "browser": browser}
    for key in ("revision", "sourceDirty", "browserVersion", "browserBinarySha256", "threeVersion", "fixtureSha256"):
        native.require(cases["close"]["browser"][key] == cases["cancel"]["browser"][key],
                       "The browser or qualification source changed between the exact session cases.")
    _, _, rechecked = native.check_runtime(binary, evidence, options.revision, options.catalogue, options.build_receipt_sha256)
    native.require(rechecked == build, "Bubo changed during browser qualification.")
    report = {"schemaVersion": RESULT_SCHEMA, "scope": "synthetic prepared PCM and Three.js with muted Web Audio output",
              "packageSha256": options.package_sha256, "rigFingerprint": rig, "runtimeRevision": options.revision,
              "resourceCatalogSha256": options.catalogue, "runtimeBuildSha256": build, "cases": cases}
    return device_fixture.write_document(evidence, "qualification.json", report)


class Fixtures(unittest.TestCase):
    def test_exact_pcm_and_terminal_progress(self):
        for terminal, (queued, handed, played) in (("close", (LENGTH, LENGTH, LENGTH)), ("cancel", (9600, 9200, 8400))):
            progress = {"queued": str(queued), "handedToPlayback": str(handed), "presented": str(played)}
            identity = {"frames": str(handed),
                        "sha256": sha256(device_fixture.pcm16_bytes(device_fixture.tone_samples()[:handed])).hexdigest()}
            browser = {"progress": progress, "wirePcm16": identity}
            self.assertEqual(validate_progress(browser, terminal), progress)
            with self.assertRaisesRegex(ValueError, "sample prefix"):
                validate_progress(browser | {"wirePcm16": identity | {"sha256": "f" * 64}}, terminal)
            with self.assertRaisesRegex(ValueError, "full drain|active buffered interruption"):
                validate_progress(browser, "cancel" if terminal == "close" else "close")

    def test_staging_rejects_a_tampered_sealed_asset(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            source = root / "source"
            source.mkdir()
            manifest = {"schemaVersion": "hephaera-performance-package/v1", "clock": {"rate": RATE, "length": "48000"},
                        "audio": None, "rigFingerprint": "1" * 64}
            for key, name in (("glb", "performance.glb"), ("bindings", "bindings.json")):
                raw = name.encode("ascii")
                (source / name).write_bytes(raw)
                manifest[key] = {"path": name, "sha256": sha256(raw).hexdigest()}
            exact = device_fixture.write_document(source, "package.json", manifest)
            target = root / "portable"
            rig, files = stage_portable(source, target, exact["sha256"])
            self.assertEqual(rig, "1" * 64)
            (target / "performance.glb").write_bytes(b"different")
            with self.assertRaises(ValueError):
                verify_portable(target, files)

    def test_open_admits_the_staged_actor_identity_and_generation(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            rig = "e" * 64
            dispatch, control, sources = device_fixture.fixture(root, rig_fingerprint=rig, generation=2, task=TASK)
            face, _ = native.document(root, sources["face"])
            opened, _ = native.document(root, control["open"])
            admission, _ = native.document(root, opened["admission"])
            self.assertEqual(face["rigFingerprint"], rig)
            self.assertEqual(opened["ticket"]["generation"], 2)
            self.assertEqual(dispatch[2]["task"], TASK)
            self.assertEqual(admission["face"], sources["face"])
            self.assertEqual(admission["wav"], sources["wav"])


def main(argv=None):
    if (sys.argv[1:] if argv is None else argv) == ["--self-test"]:
        result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(Fixtures))
        return 0 if result.wasSuccessful() else 1
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("node", "bubo", "playwright", "three", "browser", "package", "evidence"):
        parser.add_argument("--" + name, type=Path, required=True)
    for name in ("revision", "catalogue", "build-receipt-sha256", "package-sha256"):
        parser.add_argument("--" + name, required=True)
    options = parser.parse_args(argv)
    try:
        result = qualify(options)
    except native.NotRun as error:
        print(f"NOT RUN: {error}", file=sys.stderr)
        return 77
    except native.QUALIFICATION_ERRORS as error:
        print(f"Live browser qualification incomplete: {error}", file=sys.stderr)
        return 1
    print(json.dumps(result, allow_nan=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
