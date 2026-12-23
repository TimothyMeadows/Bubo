"""Play the protected buffered pipe on an explicitly selected Windows audio device.

This opt-in fixture uses an original quiet mono tone and authored face poses.
It is separate from SDK inference, speech quality and game-engine acceptance.
"""

import argparse
from contextlib import nullcontext
from datetime import datetime, timedelta, timezone
from hashlib import sha256
from importlib.util import module_from_spec, spec_from_file_location
import json
import math
import os
from pathlib import Path, PurePosixPath
import re
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from uuid import uuid4
import wave


here = Path(__file__).resolve()
spec = spec_from_file_location("buffered_live_checks", here.with_name("test-performance-live-qualification.py"))
live = module_from_spec(spec)
spec.loader.exec_module(live)
native = live.native
RATE = 24_000
LENGTH = 28_800
WINDOW = (7_200, 10_800)
TONE_PEAK = 0.015
DEADLINE_SECONDS = 25
PROFILE = "prepared-mono-pcm"
TASK = "buffered-device-fixture"
PURPOSE = "model-to-performance-buffered-live"
BINDING = {"jaw-open": 0.1}
EVENTS = {"jaw-sustain": (*WINDOW, {"channel": "jaw-open", "minimumValue": 0.69, "maximumValue": 0.71})}
REPORT = "bubo-buffered-live-device-fixture/v1"


def temporary_project(retain=False):
    parent = here.parents[1] / ".bubo" / "live-device-fixture"
    parent.mkdir(parents=True, exist_ok=True)
    native.require(parent.resolve() == parent, "The test workspace must be a physical repository-local directory.")
    if retain:
        return nullcontext(tempfile.mkdtemp(prefix="audio-", dir=parent))
    return tempfile.TemporaryDirectory(prefix="audio-", dir=parent)


def write_document(root, path, value):
    raw = (json.dumps(value, ensure_ascii=True, separators=(",", ":")) + "\n").encode("utf-8")
    (root / path).write_bytes(raw)
    return {"path": path, "sha256": sha256(raw).hexdigest()}


def tone_samples():
    fade = RATE // 100
    amplitude = 32767 * TONE_PEAK
    samples = []
    for tick in range(LENGTH):
        seconds = tick / RATE
        fade_gain = min(1, tick / fade, (LENGTH - 1 - tick) / fade)
        phase = math.tau * (440 * seconds + 25 * seconds * seconds)
        samples.append(round(amplitude * fade_gain * math.sin(phase)))
    return samples


def pcm16_bytes(samples):
    return struct.pack(f"<{len(samples)}h", *samples)


def write_tone(root):
    path = "inputs/fixture.wav"
    with wave.open(str(root / path), "wb") as output:
        output.setparams((1, 2, RATE, LENGTH, "NONE", "not compressed"))
        output.writeframes(pcm16_bytes(tone_samples()))
    return {"path": path, "sha256": sha256((root / path).read_bytes()).hexdigest()}


def fixture(root, *, rig_fingerprint=None, generation=1, task=TASK):
    (root / "inputs").mkdir()
    wav = write_tone(root)
    style = write_document(root, "inputs/style.json", {"fixture": task})
    rig = {"rigFingerprint": rig_fingerprint or sha256(b"Bubo buffered device synthetic jaw rig v1").hexdigest()}
    clock = {"rate": RATE, "length": str(LENGTH)}
    neutral = BINDING["jaw-open"]
    frames = [(0, neutral), (1200, neutral), (4800, 0.7), (14_400, 0.7), (24_000, neutral), (LENGTH, neutral)]
    face = write_document(root, "inputs/face.json", {
        "schemaVersion": "bubo-buffered-face-take/v1", **rig, "clock": clock,
        "channels": list(BINDING), "neutral": [neutral],
        "frames": [{"at": str(tick), "values": [value]} for tick, value in frames],
    })
    selected = {"wav": wav, "face": face, "playableStart": "0", "playableEnd": str(LENGTH)}
    expiry = datetime.now(timezone.utc) + timedelta(minutes=2)
    admission = write_document(root, "inputs/admission.json", {
        "schemaVersion": "bubo-buffered-live-admission/v1", "task": task, "purpose": PURPOSE,
        "authorized": True, "expiresAt": expiry.isoformat(), **selected,
    })
    ticket = {"session": str(uuid4()), "generation": generation}
    opened = {"schemaVersion": "bubo-buffered-live-open/v1", "optIn": True, "ticket": ticket,
              **selected, "admission": admission,
              "limits": {"rate": RATE, "audioChannels": 1, "capacity": 4_800, "maximumBlock": 1_200,
                         "facialCapacity": 16, "minimumFaceInterval": 400, "lookAhead": 1_200,
                         "hold": 240, "release": 480, "maximumFrames": LENGTH,
                         "lifetime": "00:00:30", "underrun": 0}}
    open_ref = write_document(root, "inputs/open.json", opened)
    endpoint = "bubo-face-" + uuid4().hex
    request = write_document(root, "inputs/request.json", {
        "schemaVersion": "bubo-performance-request/v1", "requestId": task,
        "operation": "stream", "stream": {"optIn": True, "open": open_ref, "endpoint": endpoint},
    })
    references = [dict(ref, kind="input") for ref in (wav, face, open_ref, request)]
    references.extend((dict(style, kind="policy"), dict(admission, kind="rights")))
    context = write_document(root, "host.json", {
        "schemaVersion": "bubo-host-context/v1", "projectRoot": str(root), "task": task,
        "roots": {"state": "state", "staging": "staging", "tools": [], "inputs": ["inputs"], "outputs": []},
        "policy": {"pipeline": "BLENDER", "styleSha256": style["sha256"], "libraries": [],
                   "engine": {"effectiveEngine": "THREEJS", "selectionSource": "default",
                              "definitionSha256": "b" * 64, "registrySha256": "c" * 64}},
        "references": references, "tools": [], "budgets": {"timeoutSeconds": 35, "maxLogBytes": 65_536},
        "permissions": {"promotion": False, "provisioning": False},
    })
    dispatch = native.prepare_dispatch(root, "stream", request["path"], context["path"])
    native.require(dispatch[1] == request and dispatch[3] == context, "The test request or context changed after writing.")
    control = {"endpoint": endpoint, "open": open_ref, "opened": {"ticket": ticket, "speech": {"clock": clock}},
               "rig": rig, "binding": BINDING, "events": EVENTS}
    return dispatch, control, {"wav": wav, "face": face}


def check_pcm(reply, expected, offset):
    block = reply["data"]
    frames, values = block["frames"], block["samples"]
    native.require(type(frames) is int and 0 <= frames <= len(expected) - offset and len(values) == frames,
                   "The pipe returned PCM outside the exact synthetic interval.")
    selection = expected[offset:offset + frames]
    native.require(all(native.finite(value) and abs(value - pcm / 32768) <= 1e-8
                       for value, pcm in zip(values, selection, strict=True)),
                   "The device would receive PCM different from the original fixture.")
    return [round(value * 32768) for value in values]


def device_child():
    from performance_waveout import WaveOut

    raw = sys.stdin.buffer.read(live.MAX_CONTROL + 1)
    native.require(0 < len(raw) <= live.MAX_CONTROL, "Invalid buffered device control packet.")
    control = native.json_object(raw)
    index, deadline = control["deviceIndex"], control["deadline"]
    native.require(type(index) is int and 0 <= index <= 65_535
                   and re.fullmatch(r"bubo-face-[a-f0-9]{32}", control["endpoint"])
                   and control["terminal"] in ("close", "cancel")
                   and control["opened"]["speech"]["clock"] == {"rate": RATE, "length": str(LENGTH)},
                   "The local device client requires the bounded synthetic selection and an explicit device.")
    expected = tone_samples()
    pcm_digest = sha256()
    handed = 0
    with live.local_pipe(control["endpoint"], deadline) as (stream, reader, connection):
        with WaveOut(RATE, index) as device:
            def send(operation, **fields):
                nonlocal handed
                reply = live.exchange(stream, reader, deadline, operation, connection=connection, **fields)
                if operation == "read-audio" and reply.get("status") == "accepted":
                    samples = check_pcm(reply, expected, handed)
                    handed += len(samples)
                    pcm_digest.update(pcm16_bytes(samples))
                return reply

            measured = live.exercise(send, control["open"], control["opened"], control["rig"], control["binding"],
                                     control["events"], control["terminal"], deadline, device=device)
    measured["wirePcm16"] = {"frames": str(handed), "sha256": pcm_digest.hexdigest()}
    print(json.dumps(measured, allow_nan=False))


def stop_process(process, *, allow_exit):
    if process is None or process.poll() is not None:
        return
    if allow_exit:
        try:
            process.wait(timeout=5)
            return
        except subprocess.TimeoutExpired:
            pass
    process.kill()
    process.wait(timeout=5)


def run_pipe(binary, root, dispatch, control, terminal, index):
    request, request_ref, _, context_ref = dispatch
    deadline = time.monotonic() + DEADLINE_SECONDS
    body = dict(control, deadline=deadline, terminal=terminal, deviceIndex=index)
    args = [str(binary), native.WORKFLOW, "stream", "--api-version", "2", "--root", str(root),
            "--request", request_ref["path"], "--host-context", context_ref["path"]]
    native.require(request["stream"]["endpoint"] == control["endpoint"], "The apphost and client endpoints differ.")
    with tempfile.TemporaryFile(dir=root) as packet:
        packet.write(json.dumps(body).encode("utf-8"))
        packet.seek(0)
        client = apphost = None
        try:
            detached = {"cwd": root, "stdout": subprocess.PIPE, "stderr": subprocess.DEVNULL,
                        "creationflags": subprocess.CREATE_NO_WINDOW}
            client = subprocess.Popen([sys.executable, "-B", str(here), "--device-client"], stdin=packet, **detached)
            apphost = subprocess.Popen(args, stdin=subprocess.DEVNULL, **detached)
            return live.supervise(apphost, client, deadline)
        finally:
            try:
                stop_process(client, allow_exit=False)
            finally:
                stop_process(apphost, allow_exit=True)


def verify_device(measured, terminal, index):
    live.verify_device_playback(measured, index, RATE, LENGTH, terminal)
    progress = measured["progress"]
    handed, presented = int(progress["handedToPlayback"]), int(progress["presented"])
    event = measured["events"]["jaw-sustain"]
    native.require(WINDOW[0] <= int(event["tick"]) <= WINDOW[1] and int(event["tick"]) <= presented
                   and 0.69 <= event["value"] <= 0.71, "The measured device cursor missed the authored jaw pose.")
    expected_pcm = {"frames": str(handed), "sha256": sha256(pcm16_bytes(tone_samples()[:handed])).hexdigest()}
    native.require(measured["wirePcm16"] == expected_pcm, "The observed device PCM digest differs from the exact fixture prefix.")
    return progress


def verify_outcome(root, dispatch, control, envelope, measured, terminal, build, index):
    progress = verify_device(measured, terminal, index)
    return {**verify_session_outcome(root, dispatch, control, envelope, progress, terminal, build), **measured}


def verify_session_outcome(root, dispatch, control, envelope, progress, terminal, build):
    request, request_ref, context, context_ref = dispatch
    data = native.check_envelope(envelope, "stream", dispatch)
    expected_terminal = {"close": "closed", "cancel": "canceled"}[terminal]
    native.require(data.get("stage") == "buffered-session-ended" and data.get("profile") == PROFILE
                   and data.get("ticket") == control["opened"]["ticket"]
                   and data.get("terminal") == expected_terminal and data.get("progress") == progress,
                   "The protected Bubo result does not match the playback observation.")
    outcome_ref = native.file_ref(data["evidence"])
    prefix = context["roots"]["state"] + "/buffered-live/"
    native.require(re.fullmatch(re.escape(prefix) + r"[a-f0-9]{32}/outcome\.json", outcome_ref["path"]),
                   "Buffered closure evidence escaped its exact private attempt.")
    outcome, _ = native.document(root, outcome_ref, 65_536)
    native.require(outcome.get("schemaVersion") == "bubo-buffered-live-outcome/v1"
                   and outcome.get("terminal") == expected_terminal
                   and outcome.get("outcome") == {"terminal": expected_terminal, "ticket": data["ticket"],
                                                 "progress": progress},
                   "Retained Bubo closure evidence does not match the acknowledged generation.")
    started_ref = native.file_ref(outcome["started"])
    native.require(started_ref["path"] == str(PurePosixPath(outcome_ref["path"]).with_name("started.json")),
                   "Buffered start and closure must belong to the same privately owned attempt.")
    started, _ = native.document(root, started_ref, 65_536)
    expected = {"schemaVersion": "bubo-buffered-live-attempt/v1", "request": request_ref,
                "open": request["stream"]["open"], "ticket": data["ticket"],
                "hostContextSha256": context_ref["sha256"], "runtimeBuildSha256": build}
    native.require(all(started.get(key) == value for key, value in expected.items()),
                   "Retained Bubo start does not bind the exact dispatch, generation and runtime.")
    for reference in (request_ref, context_ref, started["open"]):
        native.document(root, reference)
    return {"terminal": expected_terminal, "ticket": data["ticket"], "outcome": outcome_ref, "started": started_ref,
            "request": request_ref, "hostContext": context_ref, "runtimeBuildSha256": build}


def qualify(options):
    if os.name != "nt":
        raise native.NotRun("Select an existing Windows waveOut output device.")
    if any(getattr(options, field) is None for field in
           ("bubo", "revision", "catalogue", "build_receipt_sha256", "device_index")):
        raise native.NotRun("Supply --bubo, --revision, --catalogue, --build-receipt-sha256 and --device-index.")
    native.require(0 <= options.device_index <= 65_535, "Choose an explicit nonnegative waveOut device index.")
    cases = {}
    with temporary_project(options.retain_evidence) as scratch:
        directory = Path(scratch)
        binary, caps, build = native.check_runtime(options.bubo, directory, options.revision, options.catalogue,
                                                    options.build_receipt_sha256)
        capable = caps.get("performance", {}).get("bufferedPlayback", {})
        expected = {"operation": "stream", "profile": PROFILE, "transport": "local-named-pipe",
                    "endpointPrefix": "bubo-face-", "providerInference": False}
        native.require(capable == expected, "The exact apphost must advertise protected prepared PCM playback.")
        for terminal in ("close", "cancel"):
            root = directory / terminal
            root.mkdir()
            dispatch, control, sources = fixture(root)
            envelope, measured = run_pipe(binary, root, dispatch, control, terminal, options.device_index)
            cases[terminal] = dict(verify_outcome(root, dispatch, control, envelope, measured, terminal, build,
                                                options.device_index),
                                   sources=sources)
    endpoint = cases["close"]["devicePlayback"]["endpoint"]
    native.require(endpoint["endpointIndex"] == options.device_index
                   and endpoint == cases["cancel"]["devicePlayback"]["endpoint"],
                   "Both sequential sessions must use the same selected waveOut device.")
    result = {"cases": cases}
    if options.retain_evidence:
        result["evidenceDirectory"] = directory.relative_to(here.parents[1]).as_posix()
    return result


class Fixtures(unittest.TestCase):
    def test_scoped_source(self):
        with temporary_project() as scratch:
            dispatch, control, sources = fixture(Path(scratch))
            self.assertEqual(dispatch[0]["stream"]["open"], control["open"])
            self.assertNotIn("profile", dispatch[0]["stream"])
            self.assertFalse(dispatch[2]["permissions"]["provisioning"])
            self.assertEqual(control["opened"]["speech"]["clock"], {"rate": RATE, "length": str(LENGTH)})
            with wave.open(str(Path(scratch) / sources["wav"]["path"]), "rb") as wav:
                self.assertEqual((wav.getnchannels(), wav.getsampwidth(), wav.getframerate(), wav.getnframes()),
                                 (1, 2, RATE, LENGTH))
                values = struct.unpack(f"<{LENGTH}h", wav.readframes(LENGTH))
            self.assertEqual((values[0], values[-1]), (0, 0))
            self.assertTrue(0 < max(map(abs, values)) <= round(32767 * TONE_PEAK))

    def test_device_completion_and_active_reset(self):
        device = {"endpoint": {"api": "winmm-waveout", "endpointIndex": 0, "endpointName": "fixture", "rate": RATE},
                  "startedMs": 1, "firstPositionMs": 2, "emptyQueueObservations": 0, "queuedFramesAtLastPosition": 0,
                  "positionBeforeReset": str(LENGTH), "queuedFramesBeforeReset": 0, "queuedHeaderBeforeReset": False,
                  "stopMs": 1, "staleGenerationRejected": True}
        measured = {"progress": dict.fromkeys(("queued", "handedToPlayback", "presented"), str(LENGTH)),
                    "devicePlayback": device, "events": {"jaw-sustain": {"tick": str(WINDOW[0]), "value": 0.7}},
                    "wirePcm16": {"frames": str(LENGTH), "sha256": sha256(pcm16_bytes(tone_samples())).hexdigest()}}
        verify_device(measured, "close", 0)
        measured["progress"] = {"queued": "10000", "handedToPlayback": "9600", "presented": "8400"}
        measured["wirePcm16"] = {"frames": "9600", "sha256": sha256(pcm16_bytes(tone_samples()[:9600])).hexdigest()}
        device.update(queuedFramesAtLastPosition=1200, positionBeforeReset="8500", queuedFramesBeforeReset=1100,
                      queuedHeaderBeforeReset=True)
        verify_device(measured, "cancel", 0)
        for field, value in (("queuedFramesAtLastPosition", 0), ("staleGenerationRejected", False),
                             ("stopMs", None), ("firstPositionMs", 0), ("queuedFramesBeforeReset", 0),
                             ("queuedHeaderBeforeReset", False)):
            with self.subTest(field=field), self.assertRaises(ValueError):
                verify_device(dict(measured, devicePlayback=dict(device, **{field: value})), "cancel", 0)
        with self.assertRaises(ValueError):
            verify_device(dict(measured, progress=dict(measured["progress"], queued=str(LENGTH))), "cancel", 0)
        with self.assertRaises(ValueError):
            verify_device(dict(measured, devicePlayback=dict(device, positionBeforeReset="9600",
                                                             queuedFramesBeforeReset=0)), "cancel", 0)
        with self.assertRaisesRegex(ValueError, "PCM digest"):
            verify_device(dict(measured, wirePcm16={"frames": "9600", "sha256": "a" * 64}), "cancel", 0)

    def test_pcm_comparison_uses_original_sample_values_and_position(self):
        expected = tone_samples()
        values = expected[600:1200]
        reply = {"data": {"frames": len(values), "samples": [value / 32768 for value in values]}}
        self.assertEqual(check_pcm(reply, expected, 600), values)
        with self.assertRaisesRegex(ValueError, "different from"):
            check_pcm(reply, expected, 1200)
        with self.assertRaisesRegex(ValueError, "different from"):
            check_pcm({"data": {"frames": 2, "samples": [0, 0]}}, expected, 600)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true", help="Exercise the fixture without opening an audio device.")
    parser.add_argument("--device-client", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--bubo", type=Path, help="The exact published-platform Bubo apphost.")
    parser.add_argument("--revision", help="Expected clean Bubo commit.")
    parser.add_argument("--catalogue", help="Expected Bubo resource catalogue SHA-256.")
    parser.add_argument("--build-receipt-sha256", help="Expected published build-info.json SHA-256.")
    parser.add_argument("--device-index", type=int, help="Explicit Windows waveOut output index. No default is used.")
    parser.add_argument("--retain-evidence", action="store_true", help="Keep both synthetic fixture projects and exact receipts.")
    options = parser.parse_args(argv)
    if options.self_test:
        result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(Fixtures))
        return 0 if result.wasSuccessful() else 1
    if options.device_client:
        try:
            device_child()
            return 0
        except (native.QUALIFICATION_ERRORS + (ImportError, RuntimeError, BufferError)) as error:
            print(json.dumps({"error": "\n".join([str(error), *getattr(error, "__notes__", [])])}))
            return 1
    report = {"schemaVersion": REPORT, "status": "not-run", "profile": PROFILE, "revision": options.revision,
              "catalogueSha256": options.catalogue, "buildReceiptSha256": options.build_receipt_sha256,
              "scope": "Windows waveOut and protected synthetic buffered pipe", "providerInference": False,
              "assetAcceptance": False}
    code = 0
    try:
        report.update(status="executed", **qualify(options))
    except native.NotRun as error:
        report["reason"] = str(error)
        code = 77
    except (native.QUALIFICATION_ERRORS + (ImportError, RuntimeError, BufferError)) as error:
        report.update(status="failed", reason=str(error))
        code = 1
    print(json.dumps(report, indent=2, allow_nan=False))
    return code


if __name__ == "__main__":
    raise SystemExit(main())
