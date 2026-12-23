"""Opt-in qualification of the published Bubo apphost's inferred live pipe.

The live client consumes PCM and presents at the corresponding sample ticks.
It supplies a controlled cursor, not an engine or audio-device measurement.
The apphost runs with an existing protected request and host context only.
"""

import argparse
from contextlib import contextmanager
from datetime import datetime, timezone
from importlib.util import module_from_spec, spec_from_file_location
import io
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import socket
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

_spec = spec_from_file_location("performance_native_checks",
                                Path(__file__).with_name("test-performance-native-integration.py"))
native = module_from_spec(_spec)
_spec.loader.exec_module(native)

REPORT = "bubo-performance-live-qualification/v1"
EXPECTATIONS = "bubo-performance-live-qualification-expectations/v1"
PROFILE = "audio2face-3d-regression"
LIVE_PURPOSE = "model-to-performance-audio2face-live"
COMMAND = "bubo-buffered-live-command/v1"
REPLY = "bubo-buffered-live-response/v1"
MAX_REPLY = 98_304


def remaining(deadline):
    seconds = deadline - time.monotonic()
    native.require(seconds > 0, "The protected live qualification exceeded its finite observation window.")
    return seconds


@contextmanager
def local_pipe(endpoint, process, deadline):
    if os.name == "nt":
        address = r"\\.\pipe" + "\\" + endpoint
    else:
        address = str(Path(os.environ.get("TMPDIR") or "/tmp") / ("CoreFxPipe_" + endpoint))
    while process.poll() is None:
        remaining(deadline)
        try:
            if os.name == "nt":
                stream = open(address, "r+b", buffering=0)
                connection = None
            else:
                connection = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                try:
                    connection.settimeout(remaining(deadline))
                    connection.connect(address)
                    stream = connection.makefile("rwb", buffering=0)
                except BaseException:
                    connection.close()
                    raise
        except (FileNotFoundError, ConnectionRefusedError):
            time.sleep(min(0.02, remaining(deadline)))
            continue
        try:
            with stream, io.BufferedReader(stream) as reader:
                yield stream, reader
            return
        finally:
            if connection is not None:
                connection.close()
    raise ValueError("The protected Bubo apphost exited before opening the inferred live pipe.")


def exchange(stream, reader, deadline, operation, **fields):
    remaining(deadline)
    command = (json.dumps({"schemaVersion": COMMAND, "operation": operation, **fields},
                          separators=(",", ":")) + "\n").encode("utf-8")
    native.require(stream.write(command) == len(command), "The local pipe did not accept the full command.")
    raw = reader.readline(MAX_REPLY + 2)
    native.require(0 < len(raw) <= MAX_REPLY + 1 and raw.endswith(b"\n"),
                   "The local pipe returned no complete bounded reply.")
    reply = native.json_object(raw)
    native.require(reply.get("schemaVersion") == REPLY and reply.get("operation") == operation,
                   "The local pipe response does not bind the current command.")
    return reply


def exercise(send, open_ref, opened, rig, binding, events, terminal, deadline):
    start = time.monotonic()
    mark = lambda: round((time.monotonic() - start) * 1000)
    length = native.clock_length(opened["speech"]["clock"])
    ticket = opened["ticket"]
    connected = send("open", request=open_ref)
    native.require(connected.get("status") == "accepted", "The exact authorized live selection was not opened.")
    session = connected["data"]
    info, block = session["info"], session["maximumWireFrames"]
    channels = info["channels"]
    native.require(info["ticket"] == ticket and info["clock"] == opened["speech"]["clock"]
                   and info["rigFingerprint"] == rig["rigFingerprint"] and info["audioChannels"] == 1
                   and channels == sorted(binding) and type(block) is int and 0 < block <= 4096,
                   "The negotiated live rig, clock, channels or audio block does not match the selected configuration.")
    queued = delivered = sequence = 0
    flushed = False
    first_audio = first_face = None
    measured = {}
    step = max(1, info["clock"]["rate"] // 120)

    def request(operation, **fields):
        reply = send(operation, ticket=ticket, **fields)
        native.require(reply.get("status") in ({"accepted", "backpressure"} if operation == "push-audio" else {"accepted"})
                       and reply.get("data", {}).get("ticket") == ticket,
                       "The exact active generation did not accept " + operation + ".")
        return reply

    while delivered < length:
        remaining(deadline)
        if queued < length:
            frames = min(block, length - queued)
            reply = request("push-audio", sequence=sequence, position=str(queued), frames=frames)
            ack = reply["data"]
            accepted = reply["status"] == "accepted"
            native.require((ack["nextSequence"], ack["nextStart"], ack["acceptedFrames"])
                           == (sequence + int(accepted), str(queued + (frames if accepted else 0)), frames if accepted else 0),
                           "The live audio acknowledgement does not bind its exact ordered source range.")
            if accepted:
                queued += frames
                sequence += 1
        if queued == length and not flushed:
            native.require(request("flush")["data"]["end"] == str(length),
                           "The live session did not acknowledge the complete authorized line.")
            flushed = True

        frames = min(block, step, length - delivered)
        block_data = request("read-audio", frames=frames)["data"]
        samples, count = block_data["samples"], block_data["frames"]
        native.require(type(count) is int and 0 <= count <= frames and count == len(samples)
                       and delivered + count <= queued and all(native.finite(item) and abs(item) <= 1 for item in samples),
                       "The session violated its authorized PCM range or finite sample bounds.")
        if not count:
            time.sleep(min(0.01, remaining(deadline)))
            continue
        if first_audio is None:
            first_audio = mark()
        delivered += count
        pose = request("present", position=str(delivered))["data"]
        values = pose["values"]
        native.require(len(values) == len(channels) and all(native.finite(value) and 0 <= value <= 1 for value in values),
                       "The live session returned invalid normalized facial controls.")
        if pose["pose"] == "Applied":
            if first_face is None:
                first_face = mark()
            mapped = dict(zip(channels, values, strict=True))
            for label, (first, last, expected) in events.items():
                channel = expected["channel"]
                value = mapped[channel]
                if (label not in measured and first <= delivered <= last and
                        expected["minimumValue"] <= value <= expected["maximumValue"] and
                        abs(value - binding[channel]) > 1e-4):
                    measured[label] = {"tick": str(delivered), "value": value}
        if terminal == "cancel" and measured.keys() == events.keys():
            break

    native.require(measured.keys() == events.keys(),
                   "The inferred pipe did not present visible, nonneutral movement in every marked window.")
    if terminal == "cancel":
        native.require(0 < delivered < length, "A cancellation observation must interrupt before the entire line was delivered.")
    requested_at = time.monotonic()
    request(terminal)
    return {"progress": {"queued": str(queued), "handedToPlayback": str(delivered), "presented": str(delivered)},
            "events": measured, "firstAudioMs": first_audio, "firstFaceMs": first_face,
            "terminalReplyMs": round((time.monotonic() - requested_at) * 1000)}


def execute(binary, root, dispatch, opened, rig, binding, events, terminal, seconds):
    request, reference, _, context = dispatch
    deadline = time.monotonic() + seconds
    args = [str(binary), native.WORKFLOW, "stream", "--api-version", "2", "--root", str(root),
            "--request", reference["path"], "--host-context", context["path"]]
    # The protected apphost owns the GPU process. Closing its pipe on any
    # client failure lets its normal disconnect path drain the owned worker.
    # Do not kill the apphost on a Python subprocess timeout.
    with subprocess.Popen(args, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as process:
        try:
            with local_pipe(request["stream"]["endpoint"], process, deadline) as (stream, reader):
                measured = exercise(lambda op, **fields: exchange(stream, reader, deadline, op, **fields),
                                    request["stream"]["open"], opened, rig, binding, events, terminal, deadline)
        finally:
            output, _ = process.communicate()
        native.require(process.returncode == 0, "The protected live apphost failed. Inspect its private attempt records.")
        native.require(len(output) <= 4 * 1024 * 1024, "The live apphost exceeded its machine-readable result bound.")
        return native.json_object(output), measured


def admit(options):
    required = ("root", "bubo", "revision", "catalogue", "build_receipt_sha256", "request", "context", "expectations")
    missing = [field for field in required if not getattr(options, field)]
    if missing or not options.disposable_fixture:
        raise native.NotRun("Supply a disposable fixture and explicit protected inputs: " + ", ".join(
            ["--" + name.replace("_", "-") for name in missing] +
            ([] if options.disposable_fixture else ["--disposable-fixture"])))
    machine = platform.machine().lower()
    if machine not in {"amd64", "x86_64"} or sys.platform not in {"win32", "linux"}:
        raise native.NotRun("The selected host has no supported x64 Audio2Face live target.")

    root = options.root.resolve(strict=True)
    native.require(root == options.root.absolute() and root != Path(__file__).resolve().parents[1] and root.is_dir(),
                   "Use a separate physical disposable game root.")
    binary, capabilities, build = native.check_runtime(options.bubo, root, options.revision, options.catalogue,
                                                       options.build_receipt_sha256)
    live = capabilities["performance"].get("audio2FaceLive", {})
    if ((live.get("operation"), live.get("profile"), live.get("transport"), live.get("input"), live.get("platformSupported"))
            != ("stream", PROFILE, "local-named-pipe", "authorized-completed-mono-wav", True)
            or live.get("terminalClaim") is not True):
        raise native.NotRun("The verified apphost does not advertise the protected regression pipe and terminal claim.")
    native.require(all(not name.lower().endswith(".wav") for name in (options.request, options.context, options.expectations)),
                   "A WAV cannot act as live control or qualification evidence.")
    dispatch = native.prepare_dispatch(root, "stream", options.request, options.context)
    request, reference, context, context_ref = dispatch
    registered_wavs = [{key: ref[key] for key in ("path", "sha256")} for ref in context["references"]
                       if ref.get("kind") == "input" and ref["path"].lower().endswith(".wav")]
    guard = native.private_media_guard(root, registered_wavs)
    stream = request["stream"]
    native.require(stream.get("profile") == PROFILE and stream.get("optIn") is True and
                   re.fullmatch(r"bubo-face-[a-f0-9]{32}", stream["endpoint"]) is not None,
                   "Use an explicit installed regression live profile and a fresh local endpoint.")
    native.require_provider_reference(context, stream["open"], "input")
    opened, open_ref = native.document(root, stream["open"], 65_536, guard=guard)
    speech = opened["speech"]
    native.require(speech["wav"] in registered_wavs, "The exact approved WAV must be registered as a protected input.")
    native.document(root, reference, 65_536, guard=guard)
    native.document(root, context_ref, 1_048_576, guard=guard)
    native.document(root, open_ref, 65_536, guard=guard)
    native.require(opened.get("schemaVersion") == "bubo-audio2face-live-open/v1" and opened.get("optIn") is True
                   and speech.get("backend", PROFILE) == PROFILE and speech.get("conditioning") is None,
                   "Only an opted-in neutral regression selection is eligible for live qualification.")
    native.require_provider_reference(context, opened["admission"], "rights")
    native.require_provider_reference(context, opened["rig"], "input")
    decision, _ = native.document(root, opened["admission"], 65_536, guard=guard)
    expires = datetime.fromisoformat(decision["expiresAt"])
    native.require(decision["schemaVersion"] == "bubo-audio2face-live-admission/v1" and decision["task"] == context["task"]
                   and decision["purpose"] == LIVE_PURPOSE and decision["authorized"] is True
                   and decision["speech"] == speech and decision["rig"] == opened["rig"]
                   and expires.tzinfo is not None and datetime.now(timezone.utc) < expires,
                   "Qualification requires the current decision for the exact authorized WAV, inference selection and rig.")
    for ref in native.provider_policies(context):
        native.hash_file(native.project_path(root, ref["path"]), ref["sha256"], 4_194_304, guard=guard)
    inputs, _ = native.provider_inputs(root, "speech", speech, context["roots"], rehash=False, context=context, guard=guard)
    installation, _ = inputs
    target = "win-x64" if sys.platform == "win32" else "linux-x64"
    native.require(installation["profile"] == "regression" and installation["sdkRevision"] == native.AUDIO2FACE_SDK
                   and installation["target"] == target, "The exact native Audio2Face regression SDK or target differs.")
    for ref in installation["files"]:
        native.project_path(root, native.file_ref(ref)["path"]).stat()
    rig, _ = native.document(root, opened["rig"], 1_048_576, guard=guard)
    mapping, _ = native.document(root, speech["map"], 262_144, guard=guard)
    binding = {item["channel"]: item["neutral"] for item in mapping["bindings"]}
    native.require(0 < len(binding) <= 512 and len(binding) == len(mapping["bindings"]),
                   "Supply an exact bounded map with distinct live channels.")
    expected, expectation_ref = native.document(root, options.expectations, 65_536, guard=guard)
    native.require(expected.get("schemaVersion") == EXPECTATIONS and expected.get("request") == reference,
                   "Supply independent named live event windows for this exact protected request.")
    events = native.named_events(expected["events"], native.clock_length(speech["clock"]), source=True)
    native.require(all(event["channel"] in binding for _, _, event in events.values()),
                   "Each live event must name an admitted articulation channel.")
    seconds = context["budgets"]["timeoutSeconds"]
    native.require(type(seconds) in (int, float) and 0 < seconds <= 900,
                   "Select a bounded protected live timeout of at most 900 seconds.")
    return binary, root, dispatch, opened, rig, binding, events, seconds, build, installation, expectation_ref, guard


def qualify(options):
    try:
        binary, root, dispatch, opened, rig, binding, events, seconds, build, installation, expectation_ref, guard = admit(options)
    except FileNotFoundError as error:
        raise native.NotRun("A local apphost, selected authorization, provider artifact or fixture is missing: " +
                            str(error.filename)) from error
    request, reference, context, context_ref = dispatch
    speech, open_ref = opened["speech"], request["stream"]["open"]
    envelope, measured = execute(binary, root, dispatch, opened, rig, binding, events, options.terminal, seconds)
    data = native.check_envelope(envelope, "stream", dispatch)
    terminal = "closed" if options.terminal == "close" else "canceled"
    native.require(data.get("stage") == "inferred-session-ended" and data.get("profile") == PROFILE
                   and data.get("terminal") == terminal and data.get("ticket") == opened["ticket"]
                   and data.get("progress") == measured["progress"] and data.get("qualified") is False,
                   "The native apphost outcome differs from the controlled pipe observation.")
    outcome_ref = native.file_ref(data["evidence"])
    outcome_prefix = context["roots"]["state"] + "/audio2face/live/"
    native.require(re.fullmatch(re.escape(outcome_prefix) + r"[a-f0-9]{32}/outcome\.json", outcome_ref["path"]),
                   "The outcome escaped the exact protected live attempt.")
    outcome, _ = native.document(root, outcome_ref, 65_536, guard=guard)
    native.require(outcome["schemaVersion"] == "bubo-audio2face-live-outcome/v1" and outcome["terminal"] == terminal
                   and outcome["ticket"] == data["ticket"] and outcome["progress"] == measured["progress"],
                   "The retained outcome differs from the observed pipe closure.")
    started_ref = native.file_ref(outcome["started"])
    native.require(started_ref["path"] == str(PurePosixPath(outcome_ref["path"]).with_name("started.json")),
                   "The live start escaped the same closed attempt.")
    started, _ = native.document(root, started_ref, 65_536, guard=guard)
    native.require(started["schemaVersion"] == "bubo-audio2face-live-attempt/v1" and started["request"] == reference
                   and started["open"] == open_ref and started["ticket"] == data["ticket"]
                   and started["hostContextSha256"] == context_ref["sha256"] and started["runtimeBuildSha256"] == build,
                   "The live start does not bind the protected request, context, ticket and runtime.")
    worker = outcome["workerAttempt"]
    worker_prefix = context["roots"]["state"] + "/audio2face/attempts/"
    native.require(re.fullmatch(re.escape(worker_prefix) + r"[a-f0-9]{32}", worker),
                   "The live outcome did not identify the exact owned Audio2Face worker attempt.")
    claim = native.provider_claim(root, "speech", worker, (dict(request, speech=speech), reference, context, context_ref),
                                  build, speech, native.file_ref(outcome["claim"]), guard=guard)
    if terminal == "closed":
        complete = native.project_path(root, worker + "/packets/complete.bin")
        with native.held_file(complete, 20, minimum=20,
                              guard_identity=lambda identity: guard(complete, identity=identity)) as packet:
            raw = packet.read(21)
            native.require(len(raw) == 20, "The live callback completion packet changed during verification.")
            magic, batches, frames, source_samples = struct.unpack("<8sIII", raw)
        expected_samples = (native.clock_length(speech["clock"]) * installation["samplingRate"] +
                            speech["clock"]["rate"] - 1) // speech["clock"]["rate"]
        native.require(magic == b"BUBOAFC1" and 0 < batches <= frames and source_samples == expected_samples,
                       "The retired live worker did not publish complete callback coverage for the selected source.")
    for ref, limit in ((reference, 65_536), (context_ref, 1_048_576), (open_ref, 65_536),
                       (expectation_ref, 65_536), (opened["admission"], 65_536)):
        native.document(root, ref, limit, guard=guard)
    native.provider_authority(root, "speech", speech, context, installation, guard=guard)
    return {"status": "executed", "terminal": terminal, "outcome": outcome_ref, "claim": claim,
            "runtimeBuildSha256": build, "expectations": expectation_ref, **measured}


def arguments(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--disposable-fixture", action="store_true")
    parser.add_argument("--root", type=Path)
    parser.add_argument("--bubo", type=Path)
    parser.add_argument("--revision")
    parser.add_argument("--catalogue")
    parser.add_argument("--build-receipt-sha256")
    parser.add_argument("--request")
    parser.add_argument("--context")
    parser.add_argument("--expectations")
    parser.add_argument("--terminal", choices=("close", "cancel"), default="close")
    return parser.parse_args(argv)


def main(argv=None):
    options = arguments(argv)
    if options.self_test:
        result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(Fixtures))
        return 0 if result.wasSuccessful() else 1
    report = {"schemaVersion": REPORT, "revision": options.revision, "catalogueSha256": options.catalogue,
              "assetAcceptance": False, "devicePlayback": "not-run", "native": {"status": "not-run"}}
    code = 0
    try:
        report["native"] = qualify(options)
    except native.NotRun as error:
        report["native"]["reason"] = str(error)
        code = 77
    except native.QUALIFICATION_ERRORS as error:
        report["native"] = {"status": "failed", "reason": str(error)}
        code = 1
    print(json.dumps(report, indent=2))
    return code


class Fixtures(unittest.TestCase):
    def test_explicit_inputs_and_disposable_scope(self):
        from contextlib import redirect_stdout
        with mock.patch.object(native, "check_runtime") as runtime, redirect_stdout(io.StringIO()) as stdout:
            self.assertEqual(main([]), 77)
            report = json.loads(stdout.getvalue())
            self.assertEqual(report["native"]["status"], "not-run")
            self.assertIn("--disposable-fixture", report["native"]["reason"])
            runtime.assert_not_called()

    @staticmethod
    def options(root):
        binary = root / ("bubo.exe" if os.name == "nt" else "bubo")
        return arguments(["--disposable-fixture", "--root", str(root), "--bubo", str(binary), "--revision", "a" * 40,
                          "--catalogue", "b" * 64, "--build-receipt-sha256", "c" * 64, "--request", "request.json",
                          "--context", "context.json", "--expectations", "expectations.json"])

    def test_unsupported_host_never_starts_provider(self):
        options = self.options(Path("unused"))
        with mock.patch.object(platform, "machine", return_value="aarch64"), mock.patch.object(sys.modules[__name__], "execute") as run:
            with self.assertRaisesRegex(native.NotRun, "supported x64"):
                qualify(options)
            run.assert_not_called()

    def test_missing_build_or_capability_is_not_run_without_opening_a_pipe(self):
        with tempfile.TemporaryDirectory() as directory:
            options = self.options(Path(directory).resolve())
            with mock.patch.object(platform, "machine", return_value="x86_64"), \
                 mock.patch.object(sys.modules[__name__], "execute") as run:
                with self.assertRaisesRegex(native.NotRun, "published|apphost"):
                    qualify(options)
                with mock.patch.object(native, "check_runtime", return_value=(options.bubo, {"performance": {}}, "unused")):
                    with self.assertRaisesRegex(native.NotRun, "does not advertise"):
                        qualify(options)
                run.assert_not_called()

    def test_controlled_pipe_needs_actual_measured_movement_and_exact_ranges(self):
        clock = {"rate": 24_000, "length": "4"}
        opened = {"speech": {"clock": clock}, "ticket": {"session": "fixture", "generation": 1}}
        rig = {"rigFingerprint": "rig"}
        open_ref = {"path": "open.json", "sha256": "unused"}
        events = {"motion": (2, 2, {"channel": "jaw", "minimumValue": .2, "maximumValue": .8})}

        def reply(operation, **fields):
            if operation == "open":
                return {"status": "accepted", "data": {"maximumWireFrames": 2, "info": {
                    "ticket": opened["ticket"], "clock": clock, "rigFingerprint": "rig", "channels": ["jaw"], "audioChannels": 1}}}
            data = {"ticket": opened["ticket"]}
            if operation == "push-audio":
                data.update(nextSequence=fields["sequence"] + 1, acceptedFrames=fields["frames"],
                            nextStart=str(int(fields["position"]) + fields["frames"]))
            if operation == "read-audio":
                data.update(frames=2, samples=[.01, .02])
            if operation == "present":
                data.update(pose="Applied", values=[.5])
            if operation == "flush":
                data["end"] = "4"
            return {"status": "accepted", "data": data}

        run = lambda send, terminal: exercise(send, open_ref, opened, rig, {"jaw": 0}, events, terminal, time.monotonic() + 2)
        self.assertEqual(run(reply, "close")["progress"], {"queued": "4", "handedToPlayback": "4", "presented": "4"})
        self.assertEqual(run(reply, "cancel")["progress"], {"queued": "2", "handedToPlayback": "2", "presented": "2"})

        def static(operation, **fields):
            result = reply(operation, **fields)
            if operation == "present":
                result["data"]["values"] = [0.0]
            return result

        with self.assertRaisesRegex(ValueError, "did not present visible, nonneutral"):
            run(static, "close")


if __name__ == "__main__":
    sys.exit(main())
