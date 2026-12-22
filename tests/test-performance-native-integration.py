"""Opt-in MODEL_TO_PERFORMANCE qualification against a disposable local fixture.

Run one case per invocation. --expectations is a project-relative JSON document
with schemaVersion bubo-performance-native-expectations/v1, case (speech, poses
or capture), the exact request {path, sha256}, and events. Each track event
specifies id, channel, earliestTick, latestTick, minimumValue and maximumValue.
Ticks are decimal strings on the source clock. Require at least one measured
key in each window and one event with measurable movement from neutral.

Save the first invocation's report privately if authoring the package later.
Use --retained-report plus its independent digest to recheck the provider
envelope and verify a baked package that consumes the exact returned track.
For visible checks, expectations may also contain visibleEvents (id,
earliestTick, latestTick) on the package clock. Supply --observations and its
digest after inspecting that exact clip. The observation document uses
bubo-performance-native-visible-observations/v1 and contains track, package,
clip, clock, observer, artifacts (exact project file references), and events
(id, tick). The harness verifies bytes and named event coverage. Observer
authenticity and creative/runtime asset acceptance remain outside the harness.
"""

import argparse
from contextlib import contextmanager
from hashlib import sha256
import json
import math
import os
from pathlib import Path, PurePosixPath
import platform
import re
import stat
import subprocess
import sys
import tempfile
import unittest


CASES = {"speech": ("audio2face-3d-regression", "speech"),
         "poses": ("gnm-head", "authored"), "capture": ("gnm-prediction", "capture")}
WORKFLOW = "model-to-performance"
EXPECTED = "bubo-performance-native-expectations/v1"
OBSERVED = "bubo-performance-native-visible-observations/v1"
REPORT = "bubo-performance-native-integration/v1"
REF_FIELDS = {"path", "sha256"}
MAX_JSON = 64 * 1024 * 1024
MAX_ASSET = 8 * 1024 * 1024 * 1024


class NotRun(ValueError):
    """A local prerequisite is absent."""


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(value, size=64):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{" + str(size) + "}", value),
            "Expected an exact lowercase hexadecimal digest or revision.")
    return value


def file_ref(value):
    require(isinstance(value, dict) and value.keys() == REF_FIELDS, "Expected an exact {path, sha256} reference.")
    require(isinstance(value["path"], str), "Expected a project-relative reference path.")
    digest(value["sha256"])
    return value


def project_path(root, name):
    require(isinstance(name, str) and not any(character in name for character in "\\:\0"),
            "Expected a portable project-relative path.")
    relative = PurePosixPath(name)
    require(relative.parts and not relative.is_absolute() and relative.as_posix() == name
            and not any(part in (".", "..") or part.casefold() == ".git" for part in relative.parts),
            "Path must stay in the supplied project or runtime bundle.")
    current = root
    for part in relative.parts:
        current /= part
        info = current.lstat()
        require(not stat.S_ISLNK(info.st_mode) and not getattr(info, "st_file_attributes", 0) & 0x400,
                "Symbolic links and reparse points are ineligible fixture references.")
    return current


def stamp(info):
    # Windows lstat and fstat may expose different ctime meanings. Birth time is
    # stable across both, while ctime can still be compared on the open descriptor.
    time = getattr(info, "st_birthtime_ns", info.st_ctime_ns) if os.name == "nt" else info.st_ctime_ns
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, time, info.st_nlink)


@contextmanager
def held_file(path, maximum):
    before = path.lstat()
    require(stat.S_ISREG(before.st_mode) and not getattr(before, "st_file_attributes", 0) & 0x400
            and before.st_nlink == 1 and 0 < before.st_size <= maximum, "Expected a bounded single-link physical file.")
    with path.open("rb") as stream:
        opened = os.fstat(stream.fileno())
        require(stamp(opened) == stamp(before), "File changed during qualification admission.")
        yield stream
        current = os.fstat(stream.fileno())
        require(current.st_ctime_ns == opened.st_ctime_ns and stamp(current) == stamp(path.lstat()) == stamp(before),
                "File changed during qualification verification.")


def json_object(raw):
    def unique(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), "Duplicate JSON fields are ineligible.")
        return result

    def bad_constant(_value):
        raise ValueError("Nonfinite JSON numbers are ineligible.")

    value = json.loads(raw, object_pairs_hook=unique, parse_constant=bad_constant)
    require(isinstance(value, dict), "Expected a JSON object.")
    return value


def document(root, reference, limit=MAX_JSON):
    name = file_ref(reference)["path"] if isinstance(reference, dict) else reference
    with held_file(project_path(root, name), limit) as stream:
        raw = stream.read(limit + 1)
    require(len(raw) <= limit, "JSON exceeds its qualification byte bound.")
    identity = {"path": name, "sha256": sha256(raw).hexdigest()}
    require(not isinstance(reference, dict) or reference == identity, "JSON artifact identity changed.")
    return json_object(raw), identity


def hash_file(path, expected, maximum=MAX_ASSET):
    with held_file(path, maximum) as stream:
        identity = sha256()
        size = 0
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            size += len(block)
            require(size <= maximum, "Artifact exceeds its qualification byte bound.")
            identity.update(block)
    require(identity.hexdigest() == digest(expected), "Artifact digest differs from its pinned identity.")
    return size


def invoke(binary, root, args, timeout=None):
    # The native CLI enforces its admitted finite budget and retires owned descendants.
    # A Python subprocess timeout would kill the CLI before that cleanup path runs.
    proc = subprocess.run([str(binary), *args], cwd=root, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, timeout=timeout, check=False)
    require(len(proc.stdout) <= 4 * 1024 * 1024, "The audited CLI exceeded its result bound.")
    if proc.returncode:
        try:
            message = json_object(proc.stdout).get("error")
        except ValueError:
            message = None
        raise ValueError("Audited CLI failed: " + (message if isinstance(message, str) else str(proc.returncode)))
    return json_object(proc.stdout)


def check_runtime(binary, root, revision, catalogue, build_digest):
    binary = binary.absolute()
    require(binary.name == ("bubo.exe" if os.name == "nt" else "bubo"), "Specify the published Bubo apphost.")
    bundle = binary.parent.resolve(strict=True)
    require(bundle == binary.parent, "The runtime bundle must use its physical directory.")
    receipt, _ = document(bundle, {"path": "build-info.json", "sha256": build_digest})
    require(receipt.get("schemaVersion") == "bubo-build/v1" and receipt["sourceRevision"] == digest(revision, 40)
            and receipt["sourceDirty"] is False, "The trusted build receipt must report the exact clean source revision.")
    caps = receipt["capabilities"]
    build = caps["build"]
    require(caps["schemaVersion"] == "bubo-capabilities/v1" and caps["apiVersions"] == [2]
            and build["resourceCatalogSha256"] == digest(catalogue), "The build receipt must bind the exact API and catalogue.")
    require(set(build["launch"]) == {binary.name, "bubo.deps.json", "bubo.runtimeconfig.json"}
            and {path.name for path in bundle.glob("*.dll")} == set(build["assemblies"])
            and build["cliSha256"] == build["assemblies"]["bubo.dll"], "The runtime launch and assembly inventory differs.")
    for name, value in {**build["launch"], **build["assemblies"], "resources/catalog.json": catalogue}.items():
        hash_file(project_path(bundle, name), value)
    require(invoke(binary, root, ["capabilities", "--api-version", "2"], timeout=30) == caps,
            "Audited CLI capabilities differ from the trusted build receipt.")
    build_id = sha256(json.dumps(build, separators=(",", ":"), ensure_ascii=True).encode("utf-8")).hexdigest()
    return binary, caps, build_id


def prepare_dispatch(root, operation, request_path, context_path):
    request, reference = document(root, request_path, 65_536)
    context, context_ref = document(root, context_path, 1_048_576)
    require(request["schemaVersion"] == "bubo-performance-request/v1" and request["operation"] == operation
            and request_path != context_path, "The selected operation must match the registered request.")
    require(context["schemaVersion"] == "bubo-host-context/v1" and Path(context["projectRoot"]) == root
            and context.get("permissions", {}).get("promotion", False) is False
            and context.get("permissions", {}).get("provisioning", False) is False,
            "Use an exact disposable fixture context with neither promotion nor provisioning permission.")
    registered = [item for item in context["references"] if item.get("path") == request_path]
    require(registered == [dict(reference, kind="input")], "The exact request must be registered once as a protected input.")
    return request, reference, context, context_ref


def check_envelope(envelope, operation, dispatch):
    request, reference, _, context = dispatch
    expected = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                "operation": operation, "status": "succeeded", "requestId": request["requestId"],
                "requestSha256": reference["sha256"], "hostContextSha256": context["sha256"]}
    require(all(envelope.get(key) == value for key, value in expected.items())
            and isinstance(envelope.get("data"), dict), "API 2 result does not bind the exact workflow, request and context.")
    return envelope["data"]


def dispatch_cli(binary, root, operation, dispatch):
    _, request, _, context = dispatch
    envelope = invoke(binary, root, [WORKFLOW, operation, "--api-version", "2", "--root", str(root),
                                     "--request", request["path"], "--host-context", context["path"]])
    document(root, request, 65_536)
    document(root, context, 1_048_576)
    check_envelope(envelope, operation, dispatch)
    return envelope


def tick(text, *, allow_preroll=False):
    pattern = r"0|-?[1-9][0-9]{0,18}" if allow_preroll else r"0|[1-9][0-9]{0,18}"
    require(isinstance(text, str) and re.fullmatch(pattern, text)
            and -(2**63) <= int(text) <= 2**63 - 1, "Expected a canonical bounded signed-64-bit tick.")
    return int(text)


def clock_length(clock):
    require(type(clock["rate"]) is int and clock["rate"] > 0 and tick(clock["length"]) > 0,
            "Expected a positive master sample clock.")
    return tick(clock["length"])


def finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def named_events(expectations, length, source):
    require(isinstance(expectations, list) and 0 < len(expectations) <= 128, "Supply bounded independent named event windows.")
    events = {}
    for event in expectations:
        label = event["id"]
        require(isinstance(label, str) and re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_.-]{0,79}", label)
                and label not in events, "Event names must be exact and unique.")
        first, last = tick(event["earliestTick"]), tick(event["latestTick"])
        require(first <= last <= length, "An event window falls outside its master clock.")
        if source:
            low, high = event["minimumValue"], event["maximumValue"]
            require(finite(low) and finite(high) and low <= high, "Expected bounded finite event values.")
        events[label] = (first, last, event)
    return events


def check_track(track, kind, clock, expected_events):
    require(track["schemaVersion"] == "bubo-face-track/v1" and track["kind"] == kind and track["clock"] == clock,
            "The canonical track does not bind the exact source kind and clock.")
    length = clock_length(clock)
    events = named_events(expected_events, length, source=True)
    controls = {}
    for channel in track["channels"]:
        name, neutral = channel["id"], channel["neutral"]
        require(name not in controls and finite(neutral) and bool(channel["keys"]), "Track controls must be unique and bounded.")
        keys = [(tick(key["tick"], allow_preroll=kind == "speech"), key["value"]) for key in channel["keys"]]
        first_allowed = -30 * clock["rate"] if kind == "speech" else 0
        require(first_allowed <= keys[0][0] and keys[-1][0] <= length and all(a[0] < b[0] for a, b in zip(keys, keys[1:]))
                and all(value is None or finite(value) for _, value in keys), "Track keys contain invalid timing or values.")
        controls[name] = (neutral, keys)
    moved = False
    for first, last, event in events.values():
        require(event["channel"] in controls, "A named event has no exact mapped control: " + event["id"])
        neutral, keys = controls[event["channel"]]
        matched = [value for position, value in keys if first <= position <= last and value is not None
                   and event["minimumValue"] <= value <= event["maximumValue"]]
        require(matched, "No actual mapped key satisfies event " + event["id"])
        moved |= any(abs(value - neutral) > 0.00001 for value in matched)
    require(moved, "The selected event windows do not demonstrate movement from neutral.")
    return list(events)


def check_reserved_claim(root, name, expected_fields, retained_ref=None):
    if retained_ref is not None:
        require(file_ref(retained_ref)["path"] == name, "The retained claim escaped its exact protected attempt.")
    claim, reference = document(root, retained_ref if retained_ref is not None else name, 65_536)
    require(all(claim.get(key) == value for key, value in expected_fields.items()),
            "The exact protected source, installation and terms were never reserved for this attempt.")
    return reference


def check_provider(root, case, data, dispatch, build_id, expectations, retained_claim=None):
    request, _, context, _ = dispatch
    backend, kind = CASES[case]
    require(data["operation"] == case and data["stage"] == "inferred-track" and data["qualified"] is False,
            "The provider output must be the exact unqualified native inference stage.")
    track, track_ref = document(root, data["track"])
    receipt, receipt_ref = document(root, data["evidence"], 2_097_152)
    selection = request["speech" if case == "speech" else "gnm"]
    source = document(root, selection["source"], 1_048_576)[0] if case != "speech" else selection
    original = selection["wav"] if case == "speech" else (source.get("capture") or {}).get("original", selection["source"])
    clock = source["clock"]
    family, filename, schema = (
        ("audio2face", "speech-track.json", "bubo-performance-speech/v1") if case == "speech"
        else ("gnm", "track.json", "bubo-performance-gnm/v1"))
    prefix = context["roots"]["state"] + "/" + family + "/attempts/"
    match = re.fullmatch(re.escape(prefix) + r"([a-f0-9]{32})/receipt\.json", receipt_ref["path"])
    require(match is not None and track_ref["path"] == prefix + match[1] + "/" + filename,
            "Canonical outputs must belong to the exact native-owned attempt.")
    require(receipt["schemaVersion"] == schema and receipt["backend"] == backend and receipt["runtimeBuildSha256"] == build_id
            and receipt["track"] == track_ref and receipt["original"] == original and receipt["clock"] == clock
            and all(receipt[key] == selection[key] for key in ("installation", "authorization", "terms")),
            "The provider receipt does not bind the exact selection, backend, build and output.")
    if case == "speech":
        require(all(receipt[key] == selection[key] for key in ("map", "playableStart", "playableEnd"))
                and receipt["frameCount"] > 0 and receipt["providerRate"] > 0
                and receipt["timingQualification"] == "needs-reviewed-visible-event-measurement",
                "The speech receipt lacks exact playable interval or callback evidence.")
        claim_source = {"wav": original}
    else:
        require(receipt["operation"] == case and receipt["source"] == selection["source"]
                and receipt["qualification"] == "needs-native-and-runtime-qualification", "The GNM receipt has invalid source ancestry.")
        observed, _ = document(root, receipt["observations"], 2_097_152)
        worker_track, worker_track_ref = document(root, receipt["workerTrack"])
        _, worker_request = document(root, receipt["workerRequest"], 2_097_152)
        require(worker_track == track and observed["workerRequestSha256"] == worker_request["sha256"]
                and observed["workerTrackSha256"] == worker_track_ref["sha256"] and observed["producer"] == receipt["producer"],
                "The GNM producer, worker packet or canonical track identity changed.")
        if case == "poses":
            require(observed["label"] == source["pose"]["label"] and observed["seed"] == source["pose"]["seed"],
                    "The GNM pose does not bind the selected semantic label and seed.")
        else:
            require(observed["capturesAudio"] is False and observed["preset"] == source["capture"]["preset"]
                    and observed["accelerator"] == source["capture"]["accelerator"],
                    "The GNM capture does not bind the selected local visual-only profile.")
        claim_source = {"backend": backend, "original": original, "source": selection["source"], "authorization": selection["authorization"]}
    claim_name = (context["roots"]["mediaState"] + "/model-to-performance/" + family
                  + ("" if case == "speech" else "/" + backend) + "/" + original["sha256"]
                  + "/claim-" + match[1] + ".json")
    claim_ref = check_reserved_claim(root, claim_name, {
        "attempt": prefix + match[1], "requestId": request["requestId"], "runtimeBuildSha256": build_id,
        "task": context["task"], "installation": selection["installation"], "terms": selection["terms"], **claim_source
    }, retained_claim)
    events = check_track(track, kind, clock, expectations["events"])
    return {"track": track_ref, "receipt": receipt_ref, "claim": claim_ref, "matchedTrackEvents": events}


def check_package(root, data, dispatch, track_ref, build_id):
    request = dispatch[0]
    require(data["stage"] == "baked" and data["valid"] is True and data["manifest"] == request["manifest"]
            and data["bakeReceipt"] == request["bakeReceipt"], "Native package verification did not bind the exact baked candidate.")
    manifest, _ = document(root, data["manifest"], 65_536)
    recipe, _ = document(root, manifest["recipe"], 262_144)
    require(manifest["runtimeBuildSha256"] == build_id and track_ref in [source["track"] for source in recipe["sources"]],
            "The verified portable recipe does not consume the exact provider output.")
    bake, _ = document(root, data["bakeReceipt"], 65_536)
    verification, _ = document(root, data["verification"], 1_048_576)
    package, ref = document(root, data["package"], 1_048_576)
    require(package["schemaVersion"] == "hephaera-performance-package/v1" and bake["package"] == ref
            and bake["manifest"] == data["manifest"] and bake["verification"] == data["verification"]
            and verification["schemaVersion"] == "bubo-performance-blender-verification/v1"
            and verification["freshImport"] is True, "Portable and fresh-process verification receipts differ.")
    folder = project_path(root, ref["path"]).parent
    require({item.name for item in folder.iterdir()} == {"performance.glb", "bindings.json", "package.json"},
            "The portable package inventory differs from its sealed artifacts.")
    for key, name, authored in (("glb", "performance.glb", "authoredGlb"), ("bindings", "bindings.json", "authoredBindings")):
        member = package[key]
        require(member["path"] == name and member["sha256"] == bake[authored]["sha256"]
                and verification[key] == bake[authored]
                and hash_file(project_path(folder, name), member["sha256"]) == member["bytes"],
                "A sealed package member differs from the independently loaded artifact.")
    return package, ref


def check_visible(root, observation, package, package_ref, track_ref, expected):
    require(observation["schemaVersion"] == OBSERVED and observation["track"] == track_ref
            and observation["package"] == package_ref and observation["clip"] == package["clip"]
            and observation["clock"] == package["clock"] and bool(observation["observer"].strip()),
            "Visible observations do not bind the exact provider track and portable clip.")
    events = named_events(expected, clock_length(package["clock"]), source=False)
    recorded = {}
    for event in observation["events"]:
        require(event["id"] not in recorded, "An independently observed event was duplicated.")
        recorded[event["id"]] = tick(event["tick"])
    require(recorded.keys() == events.keys(), "Visible event coverage differs from the independent expectations.")
    for label, (first, last, _) in events.items():
        require(first <= recorded[label] <= last, "Visible event missed the expected sample window: " + label)
    artifacts = observation["artifacts"]
    require(1 <= len(artifacts) <= 8 and len({item["path"] for item in artifacts}) == len(artifacts),
            "Supply unique exact visible observation artifacts.")
    for item in artifacts:
        file_ref(item)
        hash_file(project_path(root, item["path"]), item["sha256"])
    return list(events)


def check_contact(root, data, dispatch, package_ref, package, expected):
    request = dispatch[0]
    choice = request["contactTiming"]
    receipt, ref = document(root, data["evidence"], 2_097_152)
    annotations, _ = document(root, choice["annotations"], 65_536)
    events = named_events(expected, clock_length(package["clock"]), source=False)
    require(data["stage"] == "contact-timing-scored" and data["package"] == package_ref
            and data["manifest"] == request["manifest"] and data["bakeReceipt"] == request["bakeReceipt"]
            and data["passed"] is True and data["matchedEvents"] == len(events)
            and data["missedEvents"] == 0 and data["ambiguousEvents"] == 0
            and receipt["schemaVersion"] == "bubo-performance-contact-timing/v1"
            and receipt["package"] == package_ref and receipt["clock"] == package["clock"] and receipt["clip"] == package["clip"]
            and all(receipt[key] == choice[key] for key in ("annotations", "probes"))
            and receipt["contactReport"] == choice["report"], "Measured native lip-contact timing did not pass.")
    metrics = receipt["metrics"]
    require(metrics["passed"] is True and metrics["annotatedEvents"] == metrics["matchedEvents"] == len(events)
            and metrics["missedEvents"] == metrics["ambiguousEvents"] == 0,
            "The exact contact timing receipt has incomplete or ambiguous event coverage.")
    measured = {event["id"]: event for event in metrics["events"]}
    declared = named_events(annotations["events"], clock_length(package["clock"]), source=False)
    require(measured.keys() == declared.keys() == events.keys() and len(metrics["events"]) == len(events),
            "Measured contact-event names differ from the independently expected windows.")
    for name, (first, last, _) in events.items():
        event = measured[name]
        require(declared[name][:2] == (first, last) and tick(event["earliestTick"]) == first
                and tick(event["latestTick"]) == last and event.get("bracket") is not None,
                "A measured contact bracket is missing or uses a different event window.")
    median = metrics["medianAbsoluteError"]["maximumMilliseconds"]
    p95 = metrics["p95AbsoluteError"]["maximumMilliseconds"]
    require(len(events) >= 20 and 0 <= median <= 40 and 0 <= p95 <= 80,
            "Measured contact timing did not meet the bounded median and p95 targets.")
    return {"receipt": ref, "matchedEvents": list(events), "medianUpperMs": median, "p95UpperMs": p95}


def qualify(options, report):
    prerequisites = ("root", "bubo", "revision", "catalogue", "build_receipt_sha256", "request", "context", "expectations")
    missing = [name for name in prerequisites if not getattr(options, name)]
    if missing or not options.disposable_fixture:
        raise NotRun("Supply explicit disposable fixture and pinned local inputs; missing " + ", ".join(
            ["--" + name.replace("_", "-") for name in missing] + ([] if options.disposable_fixture else ["--disposable-fixture"])))
    try:
        root = options.root.resolve(strict=True)
        require(root.is_dir() and root == options.root.absolute() and root != Path(__file__).resolve().parents[1],
                "Use a separate physical disposable game root.")
        for relative in (options.request, options.context, options.expectations):
            project_path(root, relative)
        options.bubo.stat()
        (options.bubo.parent / "build-info.json").stat()
    except FileNotFoundError as error:
        raise NotRun("Missing disposable fixture, registered request/context, expectations or published runtime: " + str(error.filename)) from error

    for first, second in (("retained_report", "retained_report_sha256"), ("package_request", "package_context"),
                          ("observations", "observations_sha256"), ("timing_request", "timing_context")):
        require(bool(getattr(options, first)) == bool(getattr(options, second)),
                "Supply both --" + first.replace("_", "-") + " and --" + second.replace("_", "-") + ".")
    require(not (options.observations or options.timing_request) or options.package_request,
            "Visible observation or contact timing checks require an exact verify-package dispatch.")
    require(not options.timing_request or options.case == "speech", "The contact timing profile measures Audio2Face speech.")
    if options.require_runtime and not (options.package_request and options.observations
                                       and (options.case != "speech" or options.timing_request)):
        raise NotRun("--require-runtime needs a package, independent observations and, for speech, measured contact timing inputs.")

    machine = platform.machine().lower()
    if machine not in {"amd64", "x86_64"} or sys.platform not in ({"win32", "linux"} if options.case == "speech" else {"win32"}):
        raise NotRun("This host has no supported native target for the selected provider (" + sys.platform + "/" + machine + ").")
    binary, caps, build_id = check_runtime(options.bubo, root, options.revision, options.catalogue,
                                          options.build_receipt_sha256)
    performance = caps["performance"]
    available = [item for item in performance["backends"] if item["operation"] == options.case and item["id"] == CASES[options.case][0]]
    if performance["schemaVersions"]["request"] != "bubo-performance-request/v1" or not available:
        raise NotRun("The pinned runtime does not advertise the selected native provider.")
    delivery = prepare_dispatch(root, options.case, options.request, options.context)
    expectations, expectations_ref = document(root, options.expectations, 65_536)
    require(expectations["schemaVersion"] == EXPECTED and expectations["case"] == options.case
            and expectations["request"] == delivery[1] and expectations_ref not in (delivery[1], delivery[3]),
            "Supply separate independent expectations for the exact registered native request.")
    speech = options.case == "speech"
    selection = delivery[0]["speech" if speech else "gnm"]
    try:
        install, _ = document(root, selection["installation"], 8_388_608)
        source = selection if speech else document(root, selection["source"], 1_048_576)[0]
        linked = [selection["terms"], selection["authorization"], *install["files"]]
        if speech:
            linked.extend((selection["wav"], selection["map"]))
        elif options.case == "capture":
            linked.extend(source["capture"][key] for key in ("original", "rgb", "timeline"))
        for item in linked:
            project_path(root, file_ref(item)["path"])
    except FileNotFoundError as error:
        raise NotRun("A selected local provider, model, terms, authority or fixture input is unavailable: " + str(error.filename)) from error
    named_events(expectations["events"], clock_length(source["clock"]), source=True)

    retained_claim = None
    if options.retained_report:
        retained, _ = document(root, {"path": options.retained_report, "sha256": options.retained_report_sha256})
        require(retained["schemaVersion"] == REPORT and retained["case"] == options.case
                and retained["runtimeBuildSha256"] == build_id and retained["revision"] == options.revision
                and retained["catalogueSha256"] == options.catalogue and retained["expectations"] == expectations_ref
                and retained["native"]["status"] == "executed",
                "A retained report must refer to an actual execution on this exact request and build.")
        envelope = retained["native"]["envelope"]
        retained_claim = file_ref(retained["native"]["claim"])
        native_state = "retained-evidence-checked"
    else:
        envelope = dispatch_cli(binary, root, options.case, delivery)
        native_state = "executed"
    data = check_envelope(envelope, options.case, delivery)
    artifacts = check_provider(root, options.case, data, delivery, build_id, expectations, retained_claim)
    report.update(revision=options.revision, catalogueSha256=options.catalogue, runtimeBuildSha256=build_id,
                  expectations=expectations_ref, native={"status": native_state, "envelope": envelope, **artifacts})

    if options.package_request:
        package_dispatch = prepare_dispatch(root, "verify-package", options.package_request, options.package_context)
        baked = dispatch_cli(binary, root, "verify-package", package_dispatch)
        package, package_ref = check_package(root, baked["data"], package_dispatch, artifacts["track"], build_id)
        report["package"] = {"status": "verified", "reference": package_ref, "bakeReceipt": baked["data"]["bakeReceipt"]}
        if options.observations:
            observed, observed_ref = document(root, {"path": options.observations, "sha256": options.observations_sha256})
            require(observed_ref not in (expectations_ref, package_ref, artifacts["track"], artifacts["receipt"]),
                    "Independent visual observations must be supplied as separate evidence.")
            events = check_visible(root, observed, package, package_ref, artifacts["track"], expectations["visibleEvents"])
            report["visible"] = {"status": "supplied-evidence-checked", "reference": observed_ref, "matchedEvents": events}
        if options.timing_request:
            timing_dispatch = prepare_dispatch(root, "contact-timing", options.timing_request, options.timing_context)
            timing = dispatch_cli(binary, root, "contact-timing", timing_dispatch)
            contact = check_contact(root, timing["data"], timing_dispatch, package_ref, package, expectations["visibleEvents"])
            report["contactTiming"] = {"status": "measured", **contact}


def arguments():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--self-test", action="store_true", help="Run deterministic evidence tests without an apphost.")
    parser.add_argument("--case", choices=CASES)
    parser.add_argument("--disposable-fixture", action="store_true",
                        help="Confirm explicitly authorized nonproduction fixture inputs and an isolated game root.")
    parser.add_argument("--root", type=Path)
    parser.add_argument("--bubo", type=Path, help="Published apphost from an independently obtained clean build.")
    parser.add_argument("--revision", help="Exact expected source revision.")
    parser.add_argument("--catalogue", help="Expected SHA-256 of resources/catalog.json.")
    parser.add_argument("--build-receipt-sha256", help="Trusted SHA-256 of the build-info.json adjacent to the apphost.")
    parser.add_argument("--request", help="Project-relative registered API 2 provider request.")
    parser.add_argument("--context", help="Project-relative protected API 2 provider context.")
    parser.add_argument("--expectations", help="Project-relative independent named event expectations.")
    parser.add_argument("--retained-report", help="Project-relative saved report from the actual provider execution.")
    parser.add_argument("--retained-report-sha256")
    parser.add_argument("--package-request", help="Project-relative registered verify-package request for a baked result.")
    parser.add_argument("--package-context")
    parser.add_argument("--observations", help="Project-relative independent visual observations for the exact clip.")
    parser.add_argument("--observations-sha256")
    parser.add_argument("--timing-request", help="Project-relative registered contact-timing request for measured speech closures.")
    parser.add_argument("--timing-context")
    parser.add_argument("--require-runtime", action="store_true", help="Require package and visual checks plus speech contact timing.")
    return parser.parse_args()


class Fixtures(unittest.TestCase):
    def test_exact_result_references(self):
        dispatch = ({"requestId": "fixture"}, {"sha256": "a" * 64}, {}, {"sha256": "b" * 64})
        envelope = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                    "operation": "speech", "status": "succeeded", "requestId": "fixture",
                    "requestSha256": "a" * 64, "hostContextSha256": "b" * 64, "data": {}}
        self.assertEqual(check_envelope(envelope, "speech", dispatch), {})
        for name, wrong in (("hostContextSha256", "f" * 64), ("requestId", "other"), ("apiVersion", 1),
                            ("operation", "capture"), ("status", "failed")):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "exact workflow, request and context"):
                check_envelope(dict(envelope, **{name: wrong}), "speech", dispatch)

    def test_event_timing_and_named_side(self):
        clock = {"rate": 24000, "length": "24000"}
        event = {"id": "left-wink", "channel": "lid-left", "earliestTick": "600", "latestTick": "1000",
                 "minimumValue": .5, "maximumValue": 1}
        control = {"id": "lid-left", "neutral": 0, "keys": [{"tick": "0", "value": 0}, {"tick": "801", "value": .8}]}
        track = {"schemaVersion": "bubo-face-track/v1", "kind": "capture", "clock": clock, "channels": [control]}
        self.assertEqual(check_track(track, "capture", clock, [event]), ["left-wink"])
        with self.assertRaisesRegex(ValueError, "no exact mapped control"):
            check_track(track, "capture", clock, [dict(event, channel="lid-right")])
        with self.assertRaisesRegex(ValueError, "No actual mapped key"):
            check_track(track, "capture", clock, [dict(event, earliestTick="900")])
        with self.assertRaisesRegex(ValueError, "movement from neutral"):
            check_track(track, "capture", clock, [dict(event, earliestTick="0", latestTick="0", minimumValue=0)])
        control["keys"][1]["value"] = None
        with self.assertRaisesRegex(ValueError, "No actual mapped key"):
            check_track(track, "capture", clock, [event])

    def test_digest_and_visible_coverage(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "measurement.txt").write_bytes(b"synthetic self-test only")
            ref = {"path": "measurement.txt", "sha256": sha256(b"synthetic self-test only").hexdigest()}
            track, package_ref = {"path": "track.json", "sha256": "1" * 64}, {"path": "package.json", "sha256": "2" * 64}
            package = {"clip": "fixture", "clock": {"rate": 24000, "length": "24000"}}
            event = {"id": "blink", "earliestTick": "4", "latestTick": "8"}
            observations = {"schemaVersion": OBSERVED, "track": track, "package": package_ref, **package,
                            "observer": "self-test", "artifacts": [ref], "events": [{"id": "blink", "tick": "6"}]}
            self.assertEqual(check_visible(root, observations, package, package_ref, track, [event]), ["blink"])
            with self.assertRaisesRegex(ValueError, "differs from the independent expectations"):
                check_visible(root, dict(observations, events=[]), package, package_ref, track, [event])
            with self.assertRaisesRegex(ValueError, "missed the expected sample"):
                changed = dict(observations, events=[{"id": "blink", "tick": "10"}])
                check_visible(root, changed, package, package_ref, track, [event])
            (root / "replacement.txt").write_bytes(b"changed")
            (root / "replacement.txt").replace(root / "measurement.txt")
            with self.assertRaisesRegex(ValueError, "digest differs|changed during qualification"):
                check_visible(root, observations, package, package_ref, track, [event])
            with self.assertRaisesRegex(ValueError, "stay in the supplied project"):
                project_path(root, "../outside")
            with self.assertRaisesRegex(ValueError, "Duplicate JSON"):
                json_object(b'{"status":1,"status":2}')

    def test_speech_preroll_is_valid_but_event_windows_remain_nonnegative(self):
        clock = {"rate": 24000, "length": "24000"}
        event = {"id": "closure", "channel": "lip-seal", "earliestTick": "0", "latestTick": "0",
                 "minimumValue": .8, "maximumValue": 1}
        keys = [{"tick": "-401", "value": .1}, {"tick": "0", "value": .9}, {"tick": "24000", "value": 0}]
        track = {"schemaVersion": "bubo-face-track/v1", "kind": "speech", "clock": clock,
                 "channels": [{"id": "lip-seal", "neutral": 0, "keys": keys}]}
        self.assertEqual(check_track(track, "speech", clock, [event]), ["closure"])
        with self.assertRaisesRegex(ValueError, "canonical bounded"):
            check_track(track, "speech", clock, [dict(event, earliestTick="-401")])
        keys[0]["tick"] = "-720001"
        with self.assertRaisesRegex(ValueError, "invalid timing"):
            check_track(track, "speech", clock, [event])

    def test_retained_claim_requires_original_bytes_and_selected_installation_and_terms(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            claim_file = root / "claim.json"
            installation = {"path": "install.json", "sha256": "1" * 64}
            terms = {"path": "terms.json", "sha256": "2" * 64}
            expected = {"installation": installation, "terms": terms}
            claim_file.write_text(json.dumps(dict(expected, reservedAt="2026-01-01T00:00:00Z")), encoding="utf-8")
            retained = check_reserved_claim(root, "claim.json", expected)
            self.assertEqual(check_reserved_claim(root, "claim.json", expected, retained), retained)
            claim_file.write_text(json.dumps(dict(expected, reservedAt="2026-02-01T00:00:00Z")), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "JSON artifact identity changed"):
                check_reserved_claim(root, "claim.json", expected, retained)
            for field in ("installation", "terms"):
                with self.subTest(field=field), self.assertRaisesRegex(ValueError, "installation and terms"):
                    claim_file.write_text(json.dumps(dict(expected, **{field: {"path": "other.json", "sha256": "3" * 64}})), encoding="utf-8")
                    check_reserved_claim(root, "claim.json", expected)

    def test_unregistered_dispatch_and_fixture_claim_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            request = {"schemaVersion": "bubo-performance-request/v1", "requestId": "fixture", "operation": "speech"}
            (root / "request.json").write_text(json.dumps(request), encoding="utf-8")
            context = {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                       "references": [{"path": "request.json", "sha256": "0" * 64, "kind": "input"}]}
            (root / "context.json").write_text(json.dumps(context), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "registered once"):
                prepare_dispatch(root, "speech", "request.json", "context.json")
            with self.assertRaisesRegex(ValueError, "unqualified native inference stage"):
                check_provider(root, "speech", {"operation": "speech", "stage": "inferred-track", "qualified": True},
                               (request, {}, context, {}), "f" * 64, {})


def main():
    options = arguments()
    if options.self_test:
        result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(Fixtures))
        return 0 if result.wasSuccessful() else 1
    report = {"schemaVersion": REPORT, "case": options.case, "assetAcceptance": False,
              "native": {"status": "not-run"}, "package": {"status": "not-run", "reason": "No package verification was completed."},
              "visible": {"status": "not-run", "reason": "No independent visible observations were checked."},
              "contactTiming": {"status": "not-run", "reason": "No native contact timing measurement was completed."}}
    status = 0
    try:
        if not options.case:
            raise NotRun("Select --case speech, poses or capture. No native provider was run.")
        qualify(options, report)
    except NotRun as error:
        report["native"] = {"status": "not-run", "reason": str(error)}
        status = 77
    except (OSError, KeyError, TypeError, ValueError, AttributeError, OverflowError, subprocess.SubprocessError) as error:
        report["failure"] = str(error)
        if report["native"]["status"] == "not-run":
            report["native"] = {"status": "failed"}
        status = 1
    print(json.dumps(report, indent=2))
    return status


if __name__ == "__main__":
    sys.exit(main())
