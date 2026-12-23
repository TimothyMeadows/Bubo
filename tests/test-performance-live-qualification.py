"""Opt-in qualification of the published Bubo apphost's inferred live pipe.

The live client consumes PCM and presents at the corresponding sample ticks.
It uses a controlled cursor by default or the selected Windows device cursor.
The apphost runs with an existing protected request and host context only.
"""

import argparse
from contextlib import contextmanager, nullcontext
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
from threading import Event, Thread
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
MAX_RESULT = 4 * 1024 * 1024
MAX_CONTROL = 1_048_576
RETIRE_SECONDS = 35


def remaining(deadline):
    seconds = deadline - time.monotonic()
    native.require(seconds > 0, "The protected live qualification exceeded its finite observation window.")
    return seconds


@contextmanager
def local_pipe(endpoint, deadline):
    if os.name == "nt":
        address = r"\\.\pipe" + "\\" + endpoint
    else:
        address = str(Path(os.environ.get("TMPDIR") or "/tmp") / ("CoreFxPipe_" + endpoint))
    while True:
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
                yield stream, reader, connection
            return
        finally:
            if connection is not None:
                connection.close()


def exchange(stream, reader, deadline, operation, *, connection=None, **fields):
    def bound_io():
        seconds = remaining(deadline)
        if connection is not None:
            connection.settimeout(seconds)

    bound_io()
    command = (json.dumps({"schemaVersion": COMMAND, "operation": operation, **fields},
                          separators=(",", ":")) + "\n").encode("utf-8")
    native.require(stream.write(command) == len(command), "The local pipe did not accept the full command.")
    raw = bytearray()
    while b"\n" not in raw and len(raw) <= MAX_REPLY:
        bound_io()
        block = reader.read1(MAX_REPLY + 1 - len(raw))
        if not block:
            break
        raw.extend(block)
    native.require(0 < len(raw) <= MAX_REPLY + 1 and raw.count(b"\n") == 1 and raw.endswith(b"\n"),
                   "The local pipe returned no complete bounded reply.")
    reply = native.json_object(raw)
    native.require(reply.get("schemaVersion") == REPLY and reply.get("operation") == operation,
                   "The local pipe response does not bind the current command.")
    return reply


def exercise(send, open_ref, opened, rig, binding, events, terminal, deadline, device=None):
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
    queued = delivered = presented = sequence = 0
    flushed = False
    queue_limit = length if terminal == "close" else length - 1
    first_audio = first_face = None
    measured = {}
    rate = info["clock"]["rate"]
    step = max(1, rate // (120 if device is None else 40))
    device_started = device_first = None
    device_starved = False
    queue_empty_events = 0

    def request(operation, **fields):
        reply = send(operation, ticket=ticket, **fields)
        native.require(reply.get("status") in ({"accepted", "backpressure"} if operation == "push-audio" else {"accepted"})
                       and reply.get("data", {}).get("ticket") == ticket,
                       "The exact active generation did not accept " + operation + ".")
        return reply

    while presented < length:
        remaining(deadline)
        if queued < queue_limit:
            frames = min(block, queue_limit - queued)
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

        count = 0
        if delivered < queue_limit and (device is None or device.available):
            frames = min(block, step, queue_limit - delivered)
            block_data = request("read-audio", frames=frames)["data"]
            samples, count = block_data["samples"], block_data["frames"]
            native.require(type(count) is int and 0 <= count <= frames and count == len(samples)
                           and delivered + count <= queued and all(native.finite(item) and abs(item) <= 1 for item in samples),
                           "The session violated its authorized PCM range or finite sample bounds.")
            if count:
                if first_audio is None:
                    first_audio = mark()
                if device is not None:
                    device.submit(samples)
                delivered += count

        played = delivered
        if device is not None:
            # Prefill for scheduling jitter, then start even after a shorter
            # block if no more PCM can be handed off without presentation.
            if device_started is None and delivered and (
                    delivered >= min(rate // 25, queue_limit) or not count or not device.available):
                old_generation = ticket["generation"] - 1 if ticket["generation"] > 1 else 2
                stale = dict(ticket, generation=old_generation)
                stale_reply = send("present", ticket=stale, position="0")
                native.require(stale_reply.get("status") == "stale" and stale_reply.get("data") == {"ticket": stale},
                               "A stale actor generation could present against the new device session.")
                device.start()
                device_started = mark()
            played = device.position() if device_started is not None else 0
            native.require(type(played) is int and presented <= played <= delivered,
                           "The device cursor regressed or exceeded the PCM handed to it.")
            if played and device_first is None:
                device_first = mark()
            # This is a cursor observation of an empty submitted queue, not a
            # measured hardware underrun or acoustic playback latency.
            starved = device_started is not None and played == delivered < queue_limit
            queue_empty_events += int(starved and not device_starved)
            device_starved = starved

        if played == presented:
            if not count or device_started is not None:
                time.sleep(min(0.004 if device is not None else 0.01, remaining(deadline)))
            continue
        presented = played
        pose = request("present", position=str(presented))["data"]
        values = pose["values"]
        state = pose["pose"]
        native.require(state in {"Waiting", "Applied", "Held", "Released", "Pause", "Ended"}
                       and len(values) == len(channels) and all(native.finite(value) and abs(value) <= 1 for value in values),
                       "The live session returned an unknown pose state or invalid signed facial controls.")
        native.require(device is None or state != "Pause",
                       "The device observer cannot qualify a line that requests a playback pause.")
        if state == "Ended" or presented == length:
            native.require(state == "Ended" and presented == length
                           and all(abs(value - binding[channel]) <= 1e-6 for channel, value in zip(channels, values, strict=True)),
                           "Full-line playback must end at the exact sample with its calibrated neutral pose.")
        if state == "Applied":
            if first_face is None:
                first_face = mark()
            mapped = dict(zip(channels, values, strict=True))
            for label, (first, last, expected) in events.items():
                channel = expected["channel"]
                value = mapped[channel]
                if (label not in measured and first <= presented <= last and
                        expected["minimumValue"] <= value <= expected["maximumValue"] and
                        abs(value - binding[channel]) > 1e-4):
                    measured[label] = {"tick": str(presented), "value": value}
        if terminal == "cancel" and measured.keys() == events.keys() and (device is None or presented < delivered):
            break
        native.require(terminal != "cancel" or presented < queue_limit,
                       "The admitted cancellation prefix drained without an active interruption observation.")

    native.require(measured.keys() == events.keys(),
                   "The inferred pipe did not present visible, nonneutral movement in every marked window.")
    device_evidence = None
    if terminal == "cancel":
        native.require(0 < presented <= delivered <= queued < length and not flushed,
                       "A cancellation observation must leave admitted audio unqueued and unflushed.")
    if device is not None:
        native.require(device_first is not None and (terminal == "close" or presented < delivered),
                       "Device testing must observe real playback and cancel while PCM remains queued.")
        stop_started = time.monotonic()
        reset_position, device_pending = device.stop()
        native.require(type(reset_position) is int and presented <= reset_position <= delivered and (
                           terminal == "close" or (reset_position < delivered and device_pending is True)),
                       "Device cancellation must interrupt a queue with PCM still pending at reset.")
        device_evidence = {"endpoint": device.identity, "startedMs": device_started, "firstPositionMs": device_first,
                           "emptyQueueObservations": queue_empty_events, "queuedFramesAtLastPosition": delivered - presented,
                           "positionBeforeReset": str(reset_position), "queuedFramesBeforeReset": delivered - reset_position,
                           "queuedHeaderBeforeReset": device_pending,
                           "stopMs": round((time.monotonic() - stop_started) * 1000), "staleGenerationRejected": True}
    requested_at = time.monotonic()
    request(terminal)
    result = {"progress": {"queued": str(queued), "handedToPlayback": str(delivered), "presented": str(presented)},
              "events": measured, "firstAudioMs": first_audio, "firstFaceMs": first_face,
              "terminalReplyMs": round((time.monotonic() - requested_at) * 1000)}
    if device_evidence is not None:
        result["devicePlayback"] = device_evidence
    return result


def verify_device_playback(measured, device_index, rate, length, terminal):
    native.require(("devicePlayback" in measured) == (device_index is not None),
                   "Device evidence does not match the requested clock selection.")
    if device_index is None:
        return
    evidence = measured["devicePlayback"]
    endpoint = evidence["endpoint"]
    native.require(endpoint.get("api") == "winmm-waveout" and type(endpoint.get("endpointIndex")) is int
                   and endpoint["endpointIndex"] == device_index and type(endpoint.get("rate")) is int
                   and endpoint["rate"] == rate and isinstance(endpoint.get("endpointName"), str)
                   and bool(endpoint["endpointName"].strip()),
                   "The observed device does not match the selected WinMM endpoint and rate.")
    progress = measured["progress"]
    queued, delivered, presented = (native.tick(progress[key]) for key in ("queued", "handedToPlayback", "presented"))
    cursor = native.tick(evidence["positionBeforeReset"])
    native.require(0 < presented <= cursor <= delivered <= queued <= length
                   and all(type(evidence[key]) is int and evidence[key] >= 0 for key in (
                       "startedMs", "firstPositionMs", "stopMs", "emptyQueueObservations",
                       "queuedFramesAtLastPosition", "queuedFramesBeforeReset"))
                   and evidence["startedMs"] <= evidence["firstPositionMs"]
                   and evidence["queuedFramesAtLastPosition"] == delivered - presented
                   and evidence["queuedFramesBeforeReset"] == delivered - cursor
                   and type(evidence["queuedHeaderBeforeReset"]) is bool
                   and evidence["staleGenerationRejected"] is True,
                   "The device receipt does not bind progressive sample positions, queue bounds and cue ownership.")
    if terminal == "close":
        native.require(presented == length, "Device playback must drain the complete authorized interval.")
    else:
        native.require(cursor < delivered and queued < length and evidence["queuedHeaderBeforeReset"],
                       "Device interruption must retire an active driver queue before the complete line.")


class BoundedOutput:
    def __init__(self, stream):
        self.bytes = bytearray()
        self.done = Event()
        self.failure = None
        Thread(target=self.read, args=(stream,), daemon=True).start()

    def read(self, stream):
        try:
            with stream:
                while block := stream.read1(min(65_536, MAX_RESULT + 1 - len(self.bytes))):
                    self.bytes.extend(block)
                    native.require(len(self.bytes) <= MAX_RESULT, "Live qualification stdout exceeded its byte bound.")
        except (OSError, ValueError) as error:
            self.failure = error
        finally:
            self.done.set()

    def check(self):
        if self.done.is_set() and self.failure is not None:
            raise self.failure


def supervise(apphost, client, deadline):
    host_output, client_output = BoundedOutput(apphost.stdout), BoundedOutput(client.stdout)
    while True:
        remaining(deadline)
        host_output.check()
        client_output.check()
        if apphost.poll() not in (None, 0):
            raise ValueError("The protected live apphost failed. Inspect its private attempt records.")
        if client.poll() not in (None, 0) and client_output.done.is_set():
            client_output.check()
            message = native.json_object(client_output.bytes).get("error")
            raise ValueError(message if isinstance(message, str) else "The controlled local pipe client failed.")
        if apphost.poll() == client.poll() == 0 and host_output.done.is_set() and client_output.done.is_set():
            host_output.check()
            client_output.check()
            result = native.json_object(host_output.bytes), native.json_object(client_output.bytes)
            remaining(deadline)
            return result
        time.sleep(min(0.01, remaining(deadline)))


class LiveRunFailure(ValueError):
    def __init__(self, error, cleanup):
        super().__init__(str(error))
        self.cleanup = cleanup


def retire_failed_client(client, apphost, root, dispatch, before, guard):
    # EOF lets the apphost and guardian retire their own worker without
    # releasing the GPU lease early. The guardian may outlive the apphost.
    deadline = time.monotonic() + RETIRE_SECONDS
    observer_failure = None
    try:
        if client.poll() is None:
            client.kill()
        client.wait(timeout=min(2, remaining(deadline)))
    except native.QUALIFICATION_ERRORS as error:
        observer_failure = str(error)

    if apphost is None:
        cleanup = {"status": "no-guardian-job"}
    else:
        try:
            apphost.wait(timeout=max(0, remaining(deadline) - 2))
        except subprocess.TimeoutExpired:
            # Closing the direct apphost ends its guardian heartbeat. It
            # remains the guardian's responsibility to retire descendants.
            apphost.kill()
            apphost.wait(timeout=remaining(deadline))
        cleanup = await_guardian_retirement(root, dispatch, apphost.pid, before, guard, deadline)
    if observer_failure is not None:
        cleanup["observer"] = {"status": "unconfirmed", "reason": observer_failure}
    return cleanup


def pipe_client():
    try:
        raw = sys.stdin.buffer.read(MAX_CONTROL + 1)
        native.require(0 < len(raw) <= MAX_CONTROL, "Invalid bounded live observer request.")
        selection = native.json_object(raw)
        native.require(re.fullmatch(r"bubo-face-[a-f0-9]{32}", selection["endpoint"]) is not None,
                       "The observer requires a fresh local endpoint.")
        deadline = selection["deadline"]
        device = nullcontext()
        if selection.get("deviceIndex") is not None:
            from performance_waveout import WaveOut
            device = WaveOut(selection["opened"]["speech"]["clock"]["rate"], selection["deviceIndex"])
        with device as output, local_pipe(selection["endpoint"], deadline) as (stream, reader, connection):
            measured = exercise(lambda op, **fields: exchange(stream, reader, deadline, op, connection=connection, **fields),
                                selection["open"], selection["opened"], selection["rig"], selection["binding"],
                                selection["events"], selection["terminal"], deadline, device=output)
        print(json.dumps(measured))
        return 0
    except native.QUALIFICATION_ERRORS as error:
        print(json.dumps({"error": "\n".join([str(error), *getattr(error, "__notes__", [])])}))
        return 1


def execute(binary, root, dispatch, opened, rig, binding, events, terminal, seconds, before, guard, *, device_index=None):
    request, reference, _, context = dispatch
    deadline = time.monotonic() + seconds
    args = [str(binary), native.WORKFLOW, "stream", "--api-version", "2", "--root", str(root),
            "--request", reference["path"], "--host-context", context["path"]]
    control = json.dumps({"deadline": deadline, "endpoint": request["stream"]["endpoint"],
                          "open": request["stream"]["open"], "opened": opened, "rig": {"rigFingerprint": rig["rigFingerprint"]},
                          "binding": binding, "events": events, "terminal": terminal,
                          "deviceIndex": device_index}).encode("utf-8")
    native.require(len(control) <= MAX_CONTROL, "The live observer selection exceeds its byte bound.")
    # The observer has no descendants and can be stopped on an absolute
    # deadline even during a synchronous Windows pipe read. Keep the production
    # apphost separate so a timeout never kills its lease-owning guardian.
    with tempfile.TemporaryFile(dir=root) as input_file:
        input_file.write(control)
        input_file.seek(0)
        client = subprocess.Popen([sys.executable, "-B", str(Path(__file__).resolve()), "--pipe-client"],
                                  cwd=root, stdin=input_file, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        apphost = None
        try:
            apphost = subprocess.Popen(args, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
            envelope, measured = supervise(apphost, client, deadline)
            return envelope, measured, apphost.pid
        except BaseException as failure:
            try:
                cleanup = retire_failed_client(client, apphost, root, dispatch, before, guard)
            except native.QUALIFICATION_ERRORS as retirement:
                cleanup = {"status": "unconfirmed", "reason": str(retirement)}
            if isinstance(failure, Exception):
                raise LiveRunFailure(failure, cleanup) from failure
            failure.add_note("Live qualification cleanup: " + json.dumps(cleanup))
            raise


def admit(options):
    required = ("root", "bubo", "revision", "catalogue", "build_receipt_sha256", "request", "context", "expectations")
    missing = [field for field in required if not getattr(options, field)]
    if missing or not options.disposable_fixture:
        raise native.NotRun("Supply a disposable fixture and explicit protected inputs: " + ", ".join(
            ["--" + name.replace("_", "-") for name in missing] +
            ([] if options.disposable_fixture else ["--disposable-fixture"])))
    if options.device_index is not None and sys.platform != "win32":
        raise native.NotRun("The selected waveOut device observer requires Windows.")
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
    require_live_admission(root, context, opened, guard)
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
    native.require(all(event["channel"] in binding and -1 <= event["minimumValue"] <= event["maximumValue"] <= 1
                       for _, _, event in events.values()),
                   "Each live event must name an admitted articulation channel within the signed normalized range.")
    seconds = context["budgets"]["timeoutSeconds"]
    native.require(type(seconds) in (int, float) and 0 < seconds <= 900,
                   "Select a bounded protected live timeout of at most 900 seconds.")
    return binary, root, dispatch, opened, rig, binding, events, seconds, build, installation, expectation_ref, guard


def require_live_admission(root, context, opened, guard):
    native.require_provider_reference(context, opened["admission"], "rights")
    native.require_provider_reference(context, opened["rig"], "input")
    decision, _ = native.document(root, opened["admission"], 65_536, guard=guard)
    expires = datetime.fromisoformat(decision["expiresAt"])
    native.require(decision["schemaVersion"] == "bubo-audio2face-live-admission/v1" and decision["task"] == context["task"]
                   and decision["purpose"] == LIVE_PURPOSE and decision["authorized"] is True
                   and decision["speech"] == opened["speech"] and decision["rig"] == opened["rig"]
                   and expires.tzinfo is not None and datetime.now(timezone.utc) < expires,
                   "Qualification requires the current decision for the exact authorized WAV, inference selection and rig.")


def guardian_inventory(root, context):
    try:
        directory = native.project_path(root, context["roots"]["state"] + "/gpu-guardian")
        with os.scandir(directory) as entries:
            ids = set()
            for count, entry in enumerate(entries, 1):
                native.require(count <= 256, "The disposable guardian inventory exceeds its bound.")
                if re.fullmatch(r"[a-f0-9]{32}", entry.name):
                    native.require(entry.is_dir(follow_symlinks=False), "Invalid guardian attempt allocation.")
                    ids.add(entry.name)
            return ids
    except FileNotFoundError:
        return set()


def read_guardian_job(root, context, identity, guard, observe=None):
    directory = context["roots"]["state"] + "/gpu-guardian/" + identity
    document, reference = native.document(root, directory + "/job.json", 1_048_576, guard=guard, observe=observe)
    native.require(document["schemaVersion"] == "bubo-gpu-guardian/v1" and document["id"] == identity
                   and type(document["clientPid"]) is int and document["clientPid"] > 0,
                   "The guardian job does not bind its canonical allocation and client.")
    return directory, document, reference


def guardian_belongs(root, context_ref, apphost_pid, job):
    return (Path(job["root"]) == root and job["contextPath"] == context_ref["path"]
            and job["contextSha256"] == context_ref["sha256"] and job["clientPid"] == apphost_pid)


def await_guardian_retirement(root, dispatch, apphost_pid, before, guard, deadline):
    _, _, context, context_ref = dispatch
    last_error = "No terminal guardian record was observed."
    allocations, identities = set(), {}

    def remember(name, stamp):
        native.require(identities.setdefault(name, stamp) == stamp,
                       "The observed guardian job was replaced during cleanup.")

    while time.monotonic() < deadline:
        try:
            owned = []
            allocations.update(guardian_inventory(root, context) - before)
            for identity in allocations:
                directory, job, reference = read_guardian_job(root, context, identity, guard, remember)
                if job["clientPid"] == apphost_pid:
                    native.require(guardian_belongs(root, context_ref, apphost_pid, job),
                                   "A newly allocated guardian for the apphost has a different protected context.")
                    owned.append((identity, directory, reference))
            if not owned:
                remaining(deadline)
                return {"status": "no-guardian-job"}
            native.require(len(owned) == 1, "The failed apphost has ambiguous guardian allocations.")
            identity, directory, job_ref = owned[0]
            result, result_ref = native.document(root, directory + "/result.json", 65_536, guard=guard)
            native.require(result["schemaVersion"] == "bubo-gpu-guardian/v1" and result["id"] == identity
                           and result["status"] in {"succeeded", "failed", "canceled", "stop-timeout", "stopped-before-launch"}
                           and type(result["nativeRetired"]) is bool,
                           "The exact guardian terminal record is invalid.")
            native.document(root, job_ref, 1_048_576, guard=guard, observe=remember)
            remaining(deadline)
            if result["nativeRetired"]:
                return {"status": "retired", "guardian": result_ref}
            return {"status": "unconfirmed", "guardian": result_ref,
                    "reason": "The guardian reported that its native descendants were not confirmed retired."}
        except native.QUALIFICATION_ERRORS as error:
            # The guardian may still be publishing the terminal record. A
            # missing or inconsistent job/result can never certify retirement.
            last_error = str(error)
        delay = deadline - time.monotonic()
        if delay > 0:
            time.sleep(min(0.025, delay))
    return {"status": "unconfirmed", "reason": "Guardian retirement could not be verified within the cleanup bound. " + last_error}


def verify_guardian(root, dispatch, apphost_pid, before, worker, speech, installation, terminal, guard, native_stop=None):
    _, _, context, context_ref = dispatch
    created = guardian_inventory(root, context) - before
    native.require(len(created) == 1, "The exact live dispatch must own one new GPU guardian attempt.")
    identity = next(iter(created))
    directory, document, job_ref = read_guardian_job(root, context, identity, guard)
    native.require(guardian_belongs(root, context_ref, apphost_pid, document),
                   "The actual guardian job does not bind the exact apphost and protected context.")
    process = document["process"]
    arguments = process["arguments"]
    pcm = worker + "/audio.pcm"
    native.require(isinstance(arguments, list) and len(arguments) == 6
                   and arguments[0] == "--stream" and arguments[4] == "--pcm-sha256"
                   and Path(arguments[1]) == native.project_path(root, installation["model"]["path"])
                   and Path(arguments[2]) == native.project_path(root, pcm)
                   and Path(arguments[3]) == native.project_path(root, worker + "/packets")
                   and Path(process["executable"]) == native.project_path(root, installation["worker"]["path"])
                   and Path(process["log"]) == native.project_path(root, worker + "/worker.log")
                   and {"path": pcm, "sha256": native.digest(arguments[5])} in process["inputs"]
                   and process["parentVerifiedWave"] == speech["wav"],
                   "The actual guardian job does not bind the selected worker, PCM or authorized source.")
    installation_members = [installation["worker"], installation["model"], *installation["files"]]
    native.require(all(native.file_ref(member) in process["inputs"] for member in installation_members),
                   "The exact guardian did not bind the authorized worker and model inventory.")
    expected = "succeeded" if terminal == "closed" else "failed"
    if native_stop is not None:
        native.require(terminal == "canceled" and isinstance(native_stop, dict)
                       and set(native_stop) == {"guardianJobId", "disposition"}
                       and native_stop["guardianJobId"] == identity
                       and native_stop["disposition"] in ("cooperative", "forced-retirement")
                       and process.get("cooperativeStop") is True,
                       "Native stop evidence differs from the exact stopped guardian job.")
        expected = "canceled" if native_stop["disposition"] == "cooperative" else "stop-timeout"
    result, result_ref = native.document(root, directory + "/result.json", 65_536, guard=guard)
    native.require(result["schemaVersion"] == "bubo-gpu-guardian/v1" and result["id"] == identity
                   and result["nativeRetired"] is True
                   and result["status"] == expected and (expected == "failed" or result.get("error") is None),
                   "The exact live guardian did not confirm the required native terminal and retirement.")
    native.document(root, job_ref, 1_048_576, guard=guard)
    return result_ref


def qualify(options):
    try:
        binary, root, dispatch, opened, rig, binding, events, seconds, build, installation, expectation_ref, guard = admit(options)
    except FileNotFoundError as error:
        raise native.NotRun("A local apphost, selected authorization, provider artifact or fixture is missing: " +
                            str(error.filename)) from error
    before = guardian_inventory(root, dispatch[2])
    envelope, measured, apphost_pid = execute(binary, root, dispatch, opened, rig, binding, events,
                                              options.terminal, seconds, before, guard, device_index=options.device_index)
    terminal = "closed" if options.terminal == "close" else "canceled"
    try:
        clock = opened["speech"]["clock"] if options.device_index is not None else None
        verify_device_playback(measured, options.device_index, clock["rate"] if clock else None,
                               native.clock_length(clock) if clock else None, options.terminal)
        return verify_live_result(root, dispatch, opened, envelope, measured,
                                  terminal=terminal, build=build, installation=installation, expectation_ref=expectation_ref,
                                  guard=guard, before=before, apphost_pid=apphost_pid)
    except native.QUALIFICATION_ERRORS as failure:
        try:
            cleanup = await_guardian_retirement(root, dispatch, apphost_pid, before, guard, time.monotonic() + RETIRE_SECONDS)
        except native.QUALIFICATION_ERRORS as retirement:
            cleanup = {"status": "unconfirmed", "reason": str(retirement)}
        raise LiveRunFailure(failure, cleanup) from failure


def verify_live_result(root, dispatch, opened, envelope, measured, *, terminal, build, installation,
                       expectation_ref, guard, before, apphost_pid):
    request, reference, context, context_ref = dispatch
    speech, open_ref = opened["speech"], request["stream"]["open"]
    data = native.check_envelope(envelope, "stream", dispatch)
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
    native_stop = outcome.get("nativeStop")
    retirement = verify_guardian(root, dispatch, apphost_pid, before, worker, speech, installation, terminal, guard, native_stop)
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
    else:
        packet_root = worker + "/packets/"
        for filename, signature in (("open.bin", b"BUBOAFS1"), ("frames-00000000.bin", b"BUBOAFB1")):
            path = native.project_path(root, packet_root + filename)
            with native.held_file(path, 1_048_576, minimum=8,
                                  guard_identity=lambda identity: guard(path, identity=identity)) as packet:
                native.require(packet.read(8) == signature, "Cancellation lacks actual started provider callback evidence.")
        packet_directory = native.project_path(root, worker + "/packets")
        for filename in ("complete.bin", "complete.bin.pending"):
            native.require(not os.path.lexists(packet_directory / filename),
                           "The selected worker completed its callback stream before cancellation could be established.")
    for ref, limit in ((reference, 65_536), (context_ref, 1_048_576), (open_ref, 65_536), (expectation_ref, 65_536)):
        native.document(root, ref, limit, guard=guard)
    native.provider_authority(root, "speech", speech, context, installation, guard=guard)
    require_live_admission(root, context, opened, guard)
    result = {"terminal": terminal, "outcome": outcome_ref, "claim": claim, "guardianRetirement": retirement,
              "runtimeBuildSha256": build, "expectations": expectation_ref, **measured, **native_verdict(terminal, native_stop)}
    if native_stop is not None:
        result["nativeStop"] = native_stop
    return result


def native_verdict(terminal, native_stop=None):
    if terminal == "canceled":
        if native_stop is not None and native_stop["disposition"] == "cooperative":
            return {"status": "executed"}
        if native_stop is not None and native_stop["disposition"] == "forced-retirement":
            return {"status": "inconclusive",
                    "reason": "The worker did not finish a cooperative stop within the grace period and the guardian forced retirement."}
        return {"status": "inconclusive",
                "reason": "The protected pipe acknowledged cancellation and the incomplete worker retired, but the guardian's "
                          "generic failure record cannot attribute native termination to cancellation."}
    return {"status": "executed"}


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
    parser.add_argument("--device-index", type=int, help="Opt in to a numbered Windows waveOut output device.")
    options = parser.parse_args(argv)
    if options.device_index is not None and not 0 <= options.device_index < 2**31:
        parser.error("--device-index must be a nonnegative Windows output-device index")
    return options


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
        if "devicePlayback" in report["native"]:
            report["devicePlayback"] = "observed"
        if report["native"]["status"] == "inconclusive":
            code = 77
    except native.NotRun as error:
        report["native"]["reason"] = str(error)
        code = 77
    except LiveRunFailure as error:
        report["native"] = {"status": "failed", "reason": str(error), "cleanup": error.cleanup}
        if options.device_index is not None:
            report["devicePlayback"] = "unconfirmed"
        code = 1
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

    def test_fragmented_reply_cannot_reset_the_absolute_deadline(self):
        writer = io.BytesIO()
        reader = mock.Mock()
        reader.read1.side_effect = [b"{", b'"schemaVersion":', b"too late"]
        connection = mock.Mock()
        with mock.patch.object(time, "monotonic", side_effect=[0, .25, .75, 1.01]):
            with self.assertRaisesRegex(ValueError, "finite observation window"):
                exchange(writer, reader, 1, "open", connection=connection)
        self.assertEqual(reader.read1.call_count, 2)
        self.assertEqual([call.args[0] for call in connection.settimeout.call_args_list], [1, .75, .25])

    def test_stdout_stops_at_the_byte_ceiling(self):
        with mock.patch.object(sys.modules[__name__], "MAX_RESULT", 32):
            output = BoundedOutput(io.BytesIO(b"x" * 4096))
            self.assertTrue(output.done.wait(2))
            with self.assertRaisesRegex(ValueError, "stdout exceeded"):
                output.check()
            self.assertEqual(len(output.bytes), 33)

    def test_stdout_failure_published_during_final_poll_cannot_pass(self):
        for failed in ("host", "client"):
            with self.subTest(failed=failed):
                outputs = []
                for source in ("host", "client"):
                    output = BoundedOutput.__new__(BoundedOutput)
                    output.bytes = bytearray(b"{}" + b" " * (31 if source == failed else 0))
                    output.done = Event()
                    output.failure = None
                    if source != failed:
                        output.done.set()
                    else:
                        pending = output
                    outputs.append(output)

                def apphost_exit():
                    pending.failure = ValueError("Live qualification stdout exceeded its byte bound.")
                    pending.done.set()
                    return 0

                apphost = mock.Mock(stdout=io.BytesIO(), **{"poll.side_effect": apphost_exit})
                client = mock.Mock(stdout=io.BytesIO(), **{"poll.return_value": 0})
                with mock.patch.object(sys.modules[__name__], "BoundedOutput", side_effect=outputs):
                    with self.assertRaisesRegex(ValueError, "stdout exceeded"):
                        supervise(apphost, client, time.monotonic() + 1)

    def test_generic_worker_failure_cannot_qualify_native_cancellation(self):
        from contextlib import redirect_stdout
        evidence = {"terminal": "canceled", "guardianRetirement": {"path": "fixture/result.json"},
                    **native_verdict("canceled")}
        with mock.patch.object(sys.modules[__name__], "qualify", return_value=evidence), redirect_stdout(io.StringIO()) as stdout:
            self.assertEqual(main(["--terminal", "cancel"]), 77)
        report = json.loads(stdout.getvalue())
        self.assertEqual(report["native"], evidence)
        self.assertEqual(report["native"]["status"], "inconclusive")
        self.assertIn("cannot attribute", report["native"]["reason"])
        self.assertEqual(native_verdict("closed"), {"status": "executed"})

    def test_finished_observer_does_not_allow_an_unbounded_apphost_exit(self):
        apphost = mock.Mock(stdout=io.BytesIO(b'{}'))
        apphost.poll.return_value = None
        client = mock.Mock(stdout=io.BytesIO(b'{}'))
        client.poll.return_value = 0
        with self.assertRaisesRegex(ValueError, "finite observation window"):
            supervise(apphost, client, time.monotonic() + .03)

    @staticmethod
    def cleanup_fixture(directory):
        root = Path(directory).resolve()
        context_ref = {"path": "inputs/context.json", "sha256": "c" * 64}
        dispatch = ({}, {}, {"roots": {"state": "state"}}, context_ref)
        allocation = "a" * 32
        folder = root / "state" / "gpu-guardian" / allocation
        folder.mkdir(parents=True)
        job = {"schemaVersion": "bubo-gpu-guardian/v1", "id": allocation, "root": str(root),
               "contextPath": context_ref["path"], "contextSha256": context_ref["sha256"], "clientPid": 42}
        return root, dispatch, folder, job

    def test_failed_observer_cleanup_leaves_guardian_ownership_to_the_apphost(self):
        client = mock.Mock(**{"poll.return_value": None})
        apphost = mock.Mock(pid=42)
        now = [1.0]

        def wait(timeout):
            if timeout > 2:
                now[0] += timeout
                raise subprocess.TimeoutExpired("apphost", timeout)
            return 1

        apphost.wait.side_effect = wait
        verdict = {"status": "unconfirmed", "reason": "No exact retirement observed."}
        with mock.patch.object(time, "monotonic", side_effect=lambda: now[0]), \
             mock.patch.object(sys.modules[__name__], "await_guardian_retirement", return_value=verdict) as check:
            self.assertEqual(retire_failed_client(client, apphost, None, (), set(), None), verdict)
            check.assert_called_once_with(None, (), 42, set(), None, 1 + RETIRE_SECONDS)
        client.kill.assert_called_once_with()
        apphost.kill.assert_called_once_with()
        self.assertEqual([call.kwargs["timeout"] for call in apphost.wait.call_args_list], [RETIRE_SECONDS - 2, 2])

    def test_cleanup_waits_for_the_exact_retirement_after_apphost_exit(self):
        with tempfile.TemporaryDirectory() as directory:
            root, dispatch, folder, job = self.cleanup_fixture(directory)
            path = folder / "result.json"
            (folder / "job.json").write_text(json.dumps(job), encoding="utf-8")
            apphost = mock.Mock(pid=42, **{"wait.return_value": 1})
            client = mock.Mock(**{"poll.return_value": 0})
            now = [1.0]

            def publish_after_apphost_exit(seconds):
                apphost.wait.assert_called_once()
                now[0] += seconds
                path.write_text(json.dumps({"schemaVersion": job["schemaVersion"], "id": job["id"],
                                            "status": "failed", "nativeRetired": True}), encoding="utf-8")

            with mock.patch.object(time, "monotonic", side_effect=lambda: now[0]), \
                 mock.patch.object(time, "sleep", side_effect=publish_after_apphost_exit) as sleep:
                result = retire_failed_client(client, apphost, root, dispatch, set(), None)
            sleep.assert_called_once()
            self.assertEqual(result["status"], "retired")
            self.assertEqual(result["guardian"]["path"], path.relative_to(root).as_posix())
            apphost.kill.assert_not_called()

    def test_cleanup_distinguishes_no_guardian_from_unconfirmed_retirement(self):
        with tempfile.TemporaryDirectory() as directory:
            root, dispatch, folder, job = self.cleanup_fixture(directory)
            (folder / "job.json").write_text(json.dumps(job), encoding="utf-8")
            apphost = mock.Mock(pid=42, **{"wait.return_value": 1})
            client = mock.Mock(**{"poll.return_value": 0})

            self.assertEqual(retire_failed_client(client, None, root, dispatch, set(), None),
                             {"status": "no-guardian-job"})
            self.assertEqual(retire_failed_client(client, apphost, root, dispatch, {job["id"]}, None),
                             {"status": "no-guardian-job"})
            other = mock.Mock(pid=17, **{"wait.return_value": 1})
            self.assertEqual(retire_failed_client(client, other, root, dispatch, set(), None),
                             {"status": "no-guardian-job"})

            now = [1.0]
            with mock.patch.object(sys.modules[__name__], "RETIRE_SECONDS", .05), \
                 mock.patch.object(time, "monotonic", side_effect=lambda: now[0]), \
                 mock.patch.object(time, "sleep", side_effect=lambda seconds: now.__setitem__(0, now[0] + seconds)):
                missing = retire_failed_client(client, apphost, root, dispatch, set(), None)
            self.assertEqual(missing["status"], "unconfirmed")
            self.assertIn("within the cleanup bound", missing["reason"])
            terminal = {"schemaVersion": job["schemaVersion"], "id": job["id"], "status": "failed", "nativeRetired": False}
            (folder / "result.json").write_text(json.dumps(terminal), encoding="utf-8")
            result = retire_failed_client(client, apphost, root, dispatch, set(), None)
            self.assertEqual(result["status"], "unconfirmed")
            self.assertIn("not confirmed retired", result["reason"])

    def test_cleanup_cannot_forget_an_observed_allocation(self):
        with tempfile.TemporaryDirectory() as directory:
            root, dispatch, folder, job = self.cleanup_fixture(directory)
            job_path = folder / "job.json"
            job_path.write_text(json.dumps(job), encoding="utf-8")
            apphost = mock.Mock(pid=42, **{"wait.return_value": 1})
            client = mock.Mock(**{"poll.return_value": 0})
            now = [1.0]

            def remove_missing_attempt(seconds):
                now[0] += seconds
                if job_path.exists():
                    job_path.unlink()
                    folder.rmdir()

            with mock.patch.object(sys.modules[__name__], "RETIRE_SECONDS", .05), \
                 mock.patch.object(time, "monotonic", side_effect=lambda: now[0]), \
                 mock.patch.object(time, "sleep", side_effect=remove_missing_attempt):
                result = retire_failed_client(client, apphost, root, dispatch, set(), None)
            self.assertEqual(result["status"], "unconfirmed")

    def test_failed_run_reports_original_failure_alongside_cleanup(self):
        from contextlib import redirect_stdout
        cleanup = {"status": "unconfirmed", "reason": "Guardian result missing."}
        failure = LiveRunFailure(ValueError("Original protected pipe failure."), cleanup)
        with mock.patch.object(sys.modules[__name__], "qualify", side_effect=failure), redirect_stdout(io.StringIO()) as stdout:
            self.assertEqual(main([]), 1)
        self.assertEqual(json.loads(stdout.getvalue())["native"],
                         {"status": "failed", "reason": "Original protected pipe failure.", "cleanup": cleanup})

    def test_post_exit_verification_failure_retains_exact_guardian_disposition(self):
        from contextlib import redirect_stdout
        with tempfile.TemporaryDirectory() as directory:
            root, (_, _, context, context_ref), folder, job = self.cleanup_fixture(directory)
            folder.rmdir()
            open_ref = {"path": "inputs/open.json", "sha256": "d" * 64}
            request_ref = {"path": "inputs/request.json", "sha256": "e" * 64}
            dispatch = ({"requestId": "fixture", "stream": {"open": open_ref}}, request_ref, context, context_ref)
            opened = {"speech": {}}
            admitted = (root / "bubo", root, dispatch, opened, {}, {}, {}, 1, "f" * 64, {}, {}, None)
            retirement_path = folder / "result.json"

            def returned(*args, device_index=None):
                self.assertIsNone(device_index)
                self.assertEqual(args[-2], set(), "the guardian receipt is newly allocated by this apphost")
                folder.mkdir()
                (folder / "job.json").write_text(json.dumps(job), encoding="utf-8")
                retirement_path.write_text(json.dumps({"schemaVersion": job["schemaVersion"], "id": job["id"],
                                                       "status": "succeeded", "nativeRetired": True}), encoding="utf-8")
                # The processes exited cleanly but the apphost's envelope is not this request.
                return {"schemaVersion": "bubo-execution-result/v1", "operation": "unrelated"}, {}, job["clientPid"]

            with mock.patch.object(sys.modules[__name__], "admit", return_value=admitted), \
                 mock.patch.object(sys.modules[__name__], "execute", side_effect=returned), redirect_stdout(io.StringIO()) as stdout:
                self.assertEqual(main([]), 1)
            _, retirement = native.document(root, retirement_path.relative_to(root).as_posix())
            self.assertEqual(json.loads(stdout.getvalue())["native"], {
                "status": "failed", "reason": "API 2 result does not bind the exact workflow, request and context.",
                "cleanup": {"status": "retired", "guardian": retirement},
            })

    def test_cancellation_requires_the_exact_retired_guardian_job(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            key = "a" * 32
            location = root / "state" / "gpu-guardian" / key
            self.assertEqual(guardian_inventory(root, {"roots": {"state": "state"}}), set())
            location.mkdir(parents=True)
            worker = "state/audio2face/attempts/" + "b" * 32
            context_ref = {"path": "inputs/context.json", "sha256": "c" * 64}
            dispatch = ({}, {}, {"roots": {"state": "state"}}, context_ref)
            speech = {"wav": {"path": "inputs/source.wav", "sha256": "d" * 64}}
            install = {"model": {"path": "tools/model.json", "sha256": "1" * 64},
                       "worker": {"path": "tools/worker", "sha256": "2" * 64}, "files": []}
            pcm = {"path": worker + "/audio.pcm", "sha256": "e" * 64}
            (root / "tools").mkdir()
            (root / worker / "packets").mkdir(parents=True)
            for path in ("tools/model.json", "tools/worker", pcm["path"], worker + "/worker.log"):
                (root / path).touch()
            job = {"schemaVersion": "bubo-gpu-guardian/v1", "id": key, "root": str(root),
                   "contextPath": context_ref["path"], "contextSha256": context_ref["sha256"], "clientPid": 42,
                   "process": {"executable": str(root / "tools/worker"), "log": str(root / worker / "worker.log"),
                               "arguments": ["--stream", str(root / "tools/model.json"), str(root / pcm["path"]),
                                             str(root / worker / "packets"), "--pcm-sha256", pcm["sha256"]],
                               "inputs": [pcm, install["worker"], install["model"]], "parentVerifiedWave": speech["wav"]}}
            outcome = {"schemaVersion": "bubo-gpu-guardian/v1", "id": key, "status": "failed", "nativeRetired": True}
            (location / "job.json").write_text(json.dumps(job), encoding="utf-8")
            (location / "result.json").write_text(json.dumps(outcome), encoding="utf-8")
            verify = lambda pid: verify_guardian(root, dispatch, pid, set(), worker, speech, install, "canceled", None)
            self.assertTrue(verify(42)["path"].endswith("/result.json"))
            with self.assertRaisesRegex(ValueError, "exact apphost"):
                verify(43)
            for changed in ({"status": "succeeded"}, {"nativeRetired": False}):
                (location / "result.json").write_text(json.dumps(dict(outcome, **changed)), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "terminal and retirement"):
                    verify(42)
            job["process"]["cooperativeStop"] = True
            job["process"]["inputs"] = [pcm, dict(install["worker"], sha256="3" * 64), install["model"]]
            (location / "job.json").write_text(json.dumps(job), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "authorized worker and model inventory"):
                verify(42)
            job["process"]["inputs"] = [pcm, install["worker"], install["model"]]
            (location / "job.json").write_text(json.dumps(job), encoding="utf-8")
            for disposition, status, verdict in (
                ("cooperative", "canceled", "executed"),
                ("forced-retirement", "stop-timeout", "inconclusive"),
            ):
                (location / "result.json").write_text(json.dumps(dict(outcome, status=status)), encoding="utf-8")
                stop = {"guardianJobId": key, "disposition": disposition}
                verify_stop = lambda proof: verify_guardian(root, dispatch, 42, set(), worker, speech, install, "canceled", None, proof)
                self.assertTrue(verify_stop(stop)["path"].endswith("/result.json"))
                self.assertEqual(native_verdict("canceled", stop)["status"], verdict)
                with self.assertRaisesRegex(ValueError, "exact stopped guardian"):
                    verify_stop(dict(stop, guardianJobId="f" * 32))
                with self.assertRaisesRegex(ValueError, "terminal and retirement"):
                    verify(42)
                for change in ({"nativeRetired": False}, {"error": "contradictory failure"}):
                    (location / "result.json").write_text(json.dumps(dict(outcome, status=status, **change)), encoding="utf-8")
                    with self.assertRaisesRegex(ValueError, "terminal and retirement"):
                        verify_stop(stop)

    def test_live_decision_must_still_be_current_after_the_run(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            rig = {"path": "rig.json", "sha256": "d" * 64}
            opened = {"speech": {"wav": "fixture"}, "rig": rig}
            decision = {"schemaVersion": "bubo-audio2face-live-admission/v1", "task": "fixture",
                        "purpose": LIVE_PURPOSE, "authorized": True, "speech": opened["speech"], "rig": rig,
                        "expiresAt": "2030-01-01T00:00:00Z"}
            (root / "admission.json").write_text(json.dumps(decision), encoding="utf-8")
            _, opened["admission"] = native.document(root, "admission.json")
            context = {"task": "fixture", "references": [dict(opened["admission"], kind="rights"), dict(rig, kind="input")]}
            with mock.patch.object(sys.modules[__name__], "datetime", wraps=datetime) as clock:
                clock.now.side_effect = [datetime(2029, 12, 31, tzinfo=timezone.utc), datetime(2030, 1, 1, tzinfo=timezone.utc)]
                require_live_admission(root, context, opened, None)
                with self.assertRaisesRegex(ValueError, "requires the current decision"):
                    require_live_admission(root, context, opened, None)

    def test_controlled_pipe_needs_actual_measured_movement_and_exact_ranges(self):
        clock = {"rate": 24_000, "length": "4"}
        opened = {"speech": {"clock": clock}, "ticket": {"session": "fixture", "generation": 1}}
        rig = {"rigFingerprint": "rig"}
        open_ref = {"path": "open.json", "sha256": "unused"}
        events = {"motion": (2, 2, {"channel": "jaw", "minimumValue": -.8, "maximumValue": -.2})}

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
                final = fields["position"] == "4"
                data.update(pose="Ended" if final else "Applied", values=[0 if final else -.5])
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

        for state, value in (("Applied", -.5), ("Ended", -.5), ("unexpected", 0)):
            def sticky(operation, **fields):
                result = reply(operation, **fields)
                if operation == "present" and fields["position"] == "4":
                    result["data"].update(pose=state, values=[value])
                return result
            with self.subTest(state=state, value=value), self.assertRaisesRegex(ValueError, "neutral pose|unknown pose state"):
                run(sticky, "close")

    def test_device_clock_controls_exact_presentation_and_active_stop(self):
        clock = {"rate": 24_000, "length": "8"}
        ticket = {"session": "fixture", "generation": 2}
        opened = {"speech": {"clock": clock}, "ticket": ticket}
        rig = {"rigFingerprint": "rig"}
        events = {"motion": (2, 2, {"channel": "jaw", "minimumValue": .3, "maximumValue": .8})}

        class Device:
            identity = {"api": "winmm-waveout", "endpointIndex": 0, "endpointName": "Synthetic endpoint", "rate": 24_000}
            available = True

            def __init__(self, positions):
                self.positions = iter(positions)
                self.delivered = 0
                self.played = 0
                self.started = self.stopped = False

            def submit(self, samples):
                self.delivered += len(samples)

            def start(self):
                self.started = True

            def position(self):
                if not self.started or self.stopped:
                    raise AssertionError("Device cursor outside active playback")
                self.played = next(self.positions, 0)
                return self.played

            def stop(self):
                self.stopped = True
                position = next(self.positions, self.played)
                return position, position < self.delivered

        def run(positions, terminal):
            device = Device(positions)
            observed = []

            def reply(operation, **fields):
                if operation == "open":
                    return {"status": "accepted", "data": {"maximumWireFrames": 2, "info": {
                        "ticket": ticket, "clock": clock, "rigFingerprint": "rig", "channels": ["jaw"], "audioChannels": 1}}}
                if fields["ticket"] != ticket:
                    self.assertFalse(device.started)
                    return {"status": "stale", "data": {"ticket": fields["ticket"]}}
                data = {"ticket": ticket}
                if operation == "push-audio":
                    data.update(nextSequence=fields["sequence"] + 1, acceptedFrames=fields["frames"],
                                nextStart=str(int(fields["position"]) + fields["frames"]))
                if operation == "read-audio":
                    data.update(frames=fields["frames"], samples=[.01] * fields["frames"])
                if operation == "present":
                    observed.append(int(fields["position"]))
                    final = fields["position"] == "8"
                    data.update(pose="Ended" if final else "Applied", values=[0 if final else .5])
                if operation == "flush":
                    data["end"] = "8"
                if operation in ("cancel", "close"):
                    self.assertTrue(device.stopped)
                return {"status": "accepted", "data": data}

            report = exercise(reply, {}, opened, rig, {"jaw": 0}, events, terminal, time.monotonic() + 2, device=device)
            return report, observed

        report, ticks = run([0, 2, 5, 8], "close")
        self.assertEqual(ticks, [2, 5, 8])
        self.assertEqual(report["progress"], {"queued": "8", "handedToPlayback": "8", "presented": "8"})
        self.assertEqual(report["devicePlayback"]["queuedFramesAtLastPosition"], 0)
        verify_device_playback(report, 0, 24_000, 8, "close")
        report, ticks = run([2, 3], "cancel")
        self.assertEqual(ticks, [2])
        self.assertEqual(report["progress"], {"queued": "7", "handedToPlayback": "7", "presented": "2"})
        self.assertEqual(report["devicePlayback"]["queuedFramesAtLastPosition"], 5)
        self.assertEqual(report["devicePlayback"]["queuedFramesBeforeReset"], 4)
        self.assertTrue(report["devicePlayback"]["queuedHeaderBeforeReset"])
        self.assertTrue(report["devicePlayback"]["staleGenerationRejected"])
        verify_device_playback(report, 0, 24_000, 8, "cancel")
        with self.assertRaisesRegex(ValueError, "selected WinMM endpoint"):
            verify_device_playback(report, 1, 24_000, 8, "cancel")
        with self.assertRaisesRegex(ValueError, "clock selection"):
            verify_device_playback({"progress": report["progress"]}, 0, 24_000, 8, "cancel")
        with self.assertRaisesRegex(ValueError, "active driver queue"):
            verify_device_playback(dict(report, devicePlayback=dict(report["devicePlayback"], queuedHeaderBeforeReset=False)),
                                   0, 24_000, 8, "cancel")
        with self.assertRaisesRegex(ValueError, "PCM still pending at reset"):
            run([2, 7], "cancel")
        for positions in ([9], [1, 0]):
            with self.subTest(positions=positions), self.assertRaisesRegex(ValueError, "device cursor regressed or exceeded"):
                run(positions, "close")


if __name__ == "__main__":
    sys.exit(pipe_client() if sys.argv[1:] == ["--pipe-client"] else main())
