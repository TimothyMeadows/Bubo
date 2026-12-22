"""Opt-in MODEL_TO_PERFORMANCE qualification against a disposable local fixture.

Run one case per invocation. --expectations is a project-relative JSON document
with schemaVersion bubo-performance-native-expectations/v1, case (speech, poses
or capture), the exact request {path, sha256}, and events. Each track event
specifies id, channel, earliestTick, latestTick, minimumValue and maximumValue.
Ticks are decimal strings on the source clock. Require at least one measured
key in each window and one event with measurable movement from neutral. Speech
uses exact worker callbacks from the native receipt. Copied terminal keys do
not count as measured events.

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
from contextlib import contextmanager, redirect_stdout
from datetime import datetime, timezone
from hashlib import sha256
import io
import json
import math
import os
from pathlib import Path, PurePosixPath
import platform
import re
import stat
import struct
import subprocess
import sys
import tempfile
import unittest
import unicodedata
from unittest import mock

if os.name == "nt":
    import ctypes
    from ctypes import wintypes
    import msvcrt

    class FileBasicInfo(ctypes.Structure):
        _fields_ = [("creation", ctypes.c_longlong), ("access", ctypes.c_longlong),
                    ("write", ctypes.c_longlong), ("change", ctypes.c_longlong), ("attributes", wintypes.DWORD)]

    class FileIdentityInfo(ctypes.Structure):
        _fields_ = [("attributes", wintypes.DWORD), ("created", wintypes.FILETIME), ("accessed", wintypes.FILETIME),
                    ("written", wintypes.FILETIME), ("volume", wintypes.DWORD), ("size_high", wintypes.DWORD),
                    ("size_low", wintypes.DWORD), ("links", wintypes.DWORD), ("index_high", wintypes.DWORD),
                    ("index_low", wintypes.DWORD)]

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    open_attributes = kernel32.CreateFileW
    open_attributes.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
                                wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    open_attributes.restype = wintypes.HANDLE
    get_handle_information = kernel32.GetFileInformationByHandleEx
    get_handle_information.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    get_handle_information.restype = wintypes.BOOL
    close_handle = kernel32.CloseHandle
    close_handle.argtypes = [wintypes.HANDLE]
    close_handle.restype = wintypes.BOOL
    get_file_identity = kernel32.GetFileInformationByHandle
    get_file_identity.argtypes = [wintypes.HANDLE, ctypes.POINTER(FileIdentityInfo)]
    get_file_identity.restype = wintypes.BOOL

    def change_time(handle):
        info = FileBasicInfo()
        if not get_handle_information(handle, 0, ctypes.byref(info), ctypes.sizeof(info)):
            raise ctypes.WinError(ctypes.get_last_error())
        require(info.change > 0, "The filesystem does not expose a reliable Windows file change time.")
        return info.change


CASES = {"speech": ("audio2face-3d-regression", "speech"),
         "poses": ("gnm-head", "authored"), "capture": ("gnm-prediction", "capture")}
WORKFLOW = "model-to-performance"
EXPECTED = "bubo-performance-native-expectations/v1"
OBSERVED = "bubo-performance-native-visible-observations/v1"
REPORT = "bubo-performance-native-integration/v1"
REF_FIELDS = {"path", "sha256"}
MAX_JSON = 64 * 1024 * 1024
MAX_ASSET = 8 * 1024 * 1024 * 1024
MAX_CALLBACK_BYTES = 8 * 1024 * 1024
AUDIO2FACE_SDK = "1ca0f02535ed774f5dbcd724a31cd486368dc783"
CONDITIONING_PROFILE = "audio2emotion-v2.2"
CONDITIONING_RELEASE = "ce1358310179ed7f6b6ea63fe4fa9de5694c1b87"
CONDITIONING_NETWORK = "92eab06c234b78ee3d5efe4762d0ac198cf39e085f942fe8e1065120e3d411b7"
CONDITIONING_FILES = {"LICENSE", "model.json", "model_config.json", "network_info.json", "network.onnx", "network.trt"}


class NotRun(ValueError):
    """A local prerequisite is absent."""


def require(condition, message):
    if not condition:
        raise ValueError(message)


QUALIFICATION_ERRORS = (OSError, KeyError, TypeError, ValueError, AttributeError, OverflowError, subprocess.SubprocessError)


def digest(value, size=64):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{" + str(size) + "}", value),
            "Expected an exact lowercase hexadecimal digest or revision.")
    return value


def file_ref(value):
    require(isinstance(value, dict) and value.keys() == REF_FIELDS, "Expected an exact {path, sha256} reference.")
    require(isinstance(value["path"], str), "Expected a project-relative reference path.")
    digest(value["sha256"])
    return value


def project_parts(name):
    require(isinstance(name, str) and not any(character in name for character in "\\:\0"),
            "Expected a portable project-relative path.")
    relative = PurePosixPath(name)
    require(relative.parts and not relative.is_absolute() and relative.as_posix() == name
            and not any(part in (".", "..") or part.casefold() == ".git" for part in relative.parts),
            "Path must stay in the supplied project or runtime bundle.")
    return relative.parts


def project_path(root, name):
    current = root
    for part in project_parts(name):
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


def path_stamp(path, info=None):
    before = stamp(info if info is not None else path.lstat())
    if os.name != "nt":
        return before
    # FILE_READ_ATTRIBUTES, share all, OPEN_EXISTING, OPEN_REPARSE_POINT | BACKUP_SEMANTICS.
    # This handle can observe change time without requesting access to the file body.
    handle = open_attributes(str(path), 0x80, 7, None, 3, 0x02200000, None)
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        changed = change_time(handle)
        require(stamp(path.lstat()) == before, "File changed during qualification verification.")
        return before + (changed,)
    finally:
        close_handle(handle)


def descriptor_stamp(stream):
    fd = stream.fileno()
    identity = stamp(os.fstat(fd))
    return identity + (change_time(msvcrt.get_osfhandle(fd)),) if os.name == "nt" else identity


@contextmanager
def held_file(path, maximum, *, minimum=1, guard_identity=None):
    before = path.lstat()
    require(stat.S_ISREG(before.st_mode) and not getattr(before, "st_file_attributes", 0) & 0x400
            and before.st_nlink == 1 and minimum <= before.st_size <= maximum, "Expected a bounded single-link physical file.")
    expected = path_stamp(path, before)
    if guard_identity:
        guard_identity(expected)
    with path.open("rb", buffering=0) as stream:
        opened = descriptor_stamp(stream)
        if guard_identity:
            guard_identity(opened)
        require(opened == expected, "File changed during qualification admission.")
        yield stream
        require(descriptor_stamp(stream) == path_stamp(path) == expected,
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


def document(root, reference, limit=MAX_JSON, *, observe=None, guard=None):
    name = file_ref(reference)["path"] if isinstance(reference, dict) else reference
    path = project_path(root, name)
    expected = reference["sha256"] if isinstance(reference, dict) else None
    check_identity = (lambda identity: guard(path, expected, identity)) if guard else None
    with held_file(path, limit, guard_identity=check_identity) as stream:
        observed = descriptor_stamp(stream) if observe else None
        raw = stream.read(limit + 1)
    require(len(raw) <= limit, "JSON exceeds its qualification byte bound.")
    identity = {"path": name, "sha256": sha256(raw).hexdigest()}
    require(not isinstance(reference, dict) or reference == identity, "JSON artifact identity changed.")
    result = json_object(raw)
    if observe:
        observe(name, observed)
    return result, identity


def hash_file(path, expected, maximum=MAX_ASSET, *, minimum=1, before_body=None, guard=None, observe=None):
    if before_body:
        before_body()
    check_identity = (lambda identity: guard(path, expected, identity)) if guard else None
    with held_file(path, maximum, minimum=minimum, guard_identity=check_identity) as stream:
        observed = descriptor_stamp(stream) if observe else None
        identity = sha256()
        size = 0
        while True:
            if before_body:
                before_body()
            block = stream.read(1024 * 1024)
            if not block:
                break
            size += len(block)
            require(size <= maximum, "Artifact exceeds its qualification byte bound.")
            identity.update(block)
    require(identity.hexdigest() == digest(expected), "Artifact digest differs from its pinned identity.")
    if before_body:
        before_body()
    if observe:
        observe(observed)
    return size


def invoke(binary, root, args, timeout=None, *, env=None):
    # The native CLI enforces its admitted finite budget and retires owned descendants.
    # A Python subprocess timeout would kill the CLI before that cleanup path runs.
    proc = subprocess.run([str(binary), *args], cwd=root, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, timeout=timeout, check=False, env=env)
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


def prepare_dispatch(root, operation, request_path, context_path, *, guard=None, observe=None):
    request, reference = document(root, request_path, 65_536, guard=guard, observe=observe)
    context, context_ref = document(root, context_path, 1_048_576, guard=guard, observe=observe)
    require(request["schemaVersion"] == "bubo-performance-request/v1" and request["operation"] == operation
            and request_path != context_path, "The selected operation must match the registered request.")
    require(context["schemaVersion"] == "bubo-host-context/v1" and Path(context["projectRoot"]) == root
            and context.get("permissions", {}).get("promotion", False) is False
            and context.get("permissions", {}).get("provisioning", False) is False,
            "Use an exact disposable fixture context with neither promotion nor provisioning permission.")
    registered = [item for item in context["references"] if item.get("path") == request_path]
    require(registered == [dict(reference, kind="input")], "The exact request must be registered once as a protected input.")
    return request, reference, context, context_ref


class PrivateMediaGuard:
    def __init__(self, root, private_media):
        self.digests = {file_ref(ref)["sha256"] for ref in private_media}
        self.paths = {project_path(root, ref["path"]) for ref in private_media}
        stamps = {path: path_stamp(path) for path in self.paths}
        self.files = {identity[:2] for identity in stamps.values()}
        self.native_files = [self.native_identity(path, identity) for path, identity in sorted(stamps.items())]

    @staticmethod
    def native_identity(path, identity):
        device, inode = identity[:2]
        if os.name != "nt":
            require(path_stamp(path) == identity, "Protected provider media changed while observing its physical identity.")
            return [(os.major(device) << 32) | os.minor(device), inode]
        handle = open_attributes(str(path), 0x80, 7, None, 3, 0x00200000, None)
        if handle == ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            fields = FileIdentityInfo()
            if not get_file_identity(handle, ctypes.byref(fields)):
                raise ctypes.WinError(ctypes.get_last_error())
            require(path_stamp(path) == identity and change_time(handle) == identity[-1] and fields.links == 1,
                    "Protected provider media changed while observing its physical identity.")
            return [fields.volume, (fields.index_high << 32) | fields.index_low]
        finally:
            close_handle(handle)

    def __call__(self, path, expected=None, identity=None):
        observed = path_stamp(path) if identity is None else identity
        require(path not in self.paths and expected not in self.digests and observed[:2] not in self.files,
                "Qualification evidence cannot include private provider media.")

    def child_environment(self):
        if not self.native_files:
            return None
        return dict(os.environ, BUBO_PERFORMANCE_EXCLUDED_FILES=json.dumps(self.native_files, separators=(",", ":")))


def private_media_guard(root, private_media):
    return PrivateMediaGuard(root, private_media)


def prepare_secondary_dispatch(root, operation, request_path, context_path, guard, *, observe=None):
    dispatch = prepare_dispatch(root, operation, request_path, context_path, guard=guard, observe=observe)
    for ref in dispatch[2]["references"]:
        file = project_path(root, ref["path"])
        identity = path_stamp(file)
        guard(file, digest(ref["sha256"]), identity)
        if observe:
            observe(ref["path"], identity)
    for tool in dispatch[2].get("tools", []):
        file = Path(tool["path"])
        if not file.is_absolute():
            file = project_path(root, file.as_posix())
        identity = path_stamp(file)
        guard(file, digest(tool["sha256"]), identity)
        if observe:
            observe(str(file), identity)
    return dispatch


def check_envelope(envelope, operation, dispatch):
    request, reference, _, context = dispatch
    expected = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                "operation": operation, "status": "succeeded", "requestId": request["requestId"],
                "requestSha256": reference["sha256"], "hostContextSha256": context["sha256"]}
    require(all(envelope.get(key) == value for key, value in expected.items())
            and isinstance(envelope.get("data"), dict), "API 2 result does not bind the exact workflow, request and context.")
    return envelope["data"]


def dispatch_cli(binary, root, operation, dispatch, *, guard=None, observe=None):
    _, request, _, context = dispatch
    options = {}
    if operation in ("verify-package", "contact-timing") and isinstance(guard, PrivateMediaGuard):
        if environment := guard.child_environment():
            options["env"] = environment
    envelope = invoke(binary, root, [WORKFLOW, operation, "--api-version", "2", "--root", str(root),
                                     "--request", request["path"], "--host-context", context["path"]], **options)
    document(root, request, 65_536, guard=guard, observe=observe)
    document(root, context, 1_048_576, guard=guard, observe=observe)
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


def check_track(track, kind, clock, expected_events, measured_ticks=None):
    require(track["schemaVersion"] == "bubo-face-track/v1" and track["kind"] == kind and track["clock"] == clock,
            "The canonical track does not bind the exact source kind and clock.")
    length = clock_length(clock)
    require(kind != "speech" or measured_ticks is not None, "Speech event attribution requires verified native callbacks.")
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
    verified = {}
    for first, last, event in events.values():
        require(event["channel"] in controls, "A named event has no exact mapped control: " + event["id"])
        neutral, keys = controls[event["channel"]]
        matched = [(position, value) for position, value in keys if first <= position <= last and value is not None
                   and (measured_ticks is None or position in measured_ticks)
                   and event["minimumValue"] <= value <= event["maximumValue"]]
        require(matched, "No actual mapped key satisfies event " + event["id"])
        position, value = next((entry for entry in matched if abs(entry[1] - neutral) > 0.00001), matched[0])
        moved |= abs(value - neutral) > 0.00001
        verified[event["id"]] = str(position)
    require(moved, "The selected event windows do not demonstrate movement from neutral.")
    return verified


def inventory_key(name):
    return "/".join(os.path.normcase(part) for part in project_parts(name))


def tool_inventory(root, tool, inventory, roots, speech):
    key = inventory_key
    def within(child, parent):
        return child == parent or child.startswith(parent + "/")

    tool_key = key(tool)
    declared_tools = roots.get("tools")
    require(isinstance(declared_tools, list) and any(within(tool_key, key(name)) for name in declared_tools)
            and all(isinstance(roots.get(name), str) for name in ("state", "staging", "mediaState")),
            "The provider inventory needs an exact declared host tool store and working roots.")
    working = (key(roots[name]) for name in ("state", "staging", "mediaState"))
    require(not any(within(tool_key, name) or within(name, tool_key) for name in working),
            "The provider tool store must stay separate from task, staging and media state.")
    files, folders = {}, {tool_key: tool}
    for item in inventory:
        relative = file_ref(item)["path"]
        file_key = key(relative)
        require(file_key.startswith(tool_key + "/") and file_key not in files,
                "The provider inventory has a duplicate or out-of-root file: " + relative)
        files[file_key] = relative
        parent = PurePosixPath(relative).parent
        while (folder_key := key(parent.as_posix())) not in folders:
            folders[folder_key] = parent.as_posix()
            parent = parent.parent
    require(files.keys().isdisjoint(folders), "The provider inventory identifies a directory as a file.")
    expected = files.keys() | folders.keys()

    def snapshot():
        observed = {tool_key: path_stamp(project_path(root, tool))}
        total = 0
        for folder, name in folders.items():
            physical = project_path(root, name)
            info = physical.lstat()
            require(stat.S_ISDIR(info.st_mode), "The retained provider inventory needs a physical directory: " + name)
            admitted = path_stamp(physical, info)
            with os.scandir(physical) as entries:
                for entry in entries:
                    relative = name + "/" + entry.name
                    child = folder + "/" + key(entry.name)
                    require(child in expected and child not in observed,
                            "Unexpected entry in the retained provider inventory: " + relative)
                    info = Path(entry.path).lstat()
                    require(not getattr(info, "st_file_attributes", 0) & 0x400
                            and (stat.S_ISDIR(info.st_mode) if child in folders else stat.S_ISREG(info.st_mode)),
                            "The retained provider inventory contains a linked or unexpected entry: " + relative)
                    if child in files:
                        require((1 if speech else 0) <= info.st_size <= MAX_ASSET and info.st_nlink == 1,
                                "The retained provider dependency is oversized or lacks a single physical identity: " + relative)
                        total += info.st_size
                    observed[child] = path_stamp(Path(entry.path), info)
            require(path_stamp(physical) == admitted, "The retained provider directory changed during verification: " + name)
        require(observed.keys() == expected, "The retained provider inventory is missing declared files or directories.")
        require(speech or total <= 32 * 1024**3, "The retained GNM inventory exceeds the installed byte limit.")
        return {folders.get(key) or files[key]: identity for key, identity in observed.items()}

    return snapshot


def require_provider_reference(context, reference, kind):
    ref = file_ref(reference)
    require([entry for entry in context["references"] if entry.get("path") == ref["path"]] == [dict(ref, kind=kind)],
            "Provider qualification needs its exact registered " + kind + " role: " + ref["path"])

def provider_policies(context):
    policy = context.get("policy") or {}
    require(policy.get("pipeline") == "LOCAL", "Provider qualification requires the protected LOCAL selection.")
    media = file_ref(policy.get("media"))
    require_provider_reference(context, media, "policy")
    references = []
    for entry in context["references"]:
        if entry.get("kind") == "policy":
            ref = file_ref({key: entry[key] for key in REF_FIELDS})
            require_provider_reference(context, ref, "policy")
            require(not ref["path"].lower().endswith(".wav"), "A WAV cannot be a policy file.")
            references.append(ref)
    require(len(references) <= 32, "Provider qualification policy inventory exceeds its file bound.")
    return references


def conditioning_input(root, selection, context, installation, *, guard=None, observe=None):
    choice = selection.get("conditioning")
    if choice is None:
        return None
    require(context is not None and isinstance(choice, dict) and set(choice) == {"profile", "installation", "terms"}
            and choice["profile"] == CONDITIONING_PROFILE,
            "Speech qualification requires the exact opted-in internal conditioning profile.")
    reference = file_ref(choice["installation"])
    require_provider_reference(context, reference, "input")
    require(not reference["path"].lower().endswith(".wav"), "A WAV cannot be a conditioning installation descriptor.")
    installed, _ = document(root, reference, 1_048_576, guard=guard, observe=observe)
    require(installed.get("sdkRevision") == AUDIO2FACE_SDK == installation.get("sdkRevision")
            and installed.get("target") in ("win-x64", "linux-x64") and installed["target"] == installation.get("target"),
            "Audio2Face and its conditioner must use the pinned NVIDIA SDK and the same supported target.")
    tool = installed["toolRoot"]
    project_path(root, tool)
    conditioned_root, speech_root = [tuple(os.path.normcase(part) for part in PurePosixPath(name).parts)
                                     for name in (tool, installation["toolRoot"])]
    require(conditioned_root != speech_root[:len(conditioned_root)] and speech_root != conditioned_root[:len(speech_root)],
            "Internal conditioning requires a separate closed tool root.")
    inventory = installed["files"]
    require(isinstance(inventory, list) and len(inventory) == len(CONDITIONING_FILES)
            and {file_ref(item)["path"] for item in inventory} == {tool + "/" + name for name in CONDITIONING_FILES},
            "Internal conditioning needs its exact closed installation inventory.")
    require(installed.get("schemaVersion") == "bubo-audio2emotion-installation/v1"
            and installed.get("releaseRevision") == CONDITIONING_RELEASE
            and installed["model"]["path"] == tool + "/model.json" and installed["license"]["path"] == tool + "/LICENSE"
            and installed["sourceNetwork"] == {"path": tool + "/network.onnx", "sha256": CONDITIONING_NETWORK}
            and all(installed[field] in inventory for field in ("model", "license", "sourceNetwork")),
            "The conditioning installation differs from the exact pinned release, network or local inventory.")
    return installed


def verify_conditioning_receipt(receipt, selection, installed):
    expected = None if installed is None else {
        **selection["conditioning"], "releaseRevision": CONDITIONING_RELEASE,
        "model": installed["model"], "sourceNetwork": installed["sourceNetwork"]}
    require(receipt.get("conditioning") == expected,
            "The speech receipt does not bind the exact opted-in conditioning evidence.")


def provider_authority(root, case, selection, context, installation, *, guard=None, conditioning=None):
    def authority(reference, kind):
        require_provider_reference(context, reference, kind)
        require(not reference["path"].lower().endswith(".wav"), "A WAV cannot be an authority descriptor.")
        try:
            value, _ = document(root, reference, 65_536, guard=guard)
        except ValueError as error:
            raise ValueError("Retained provider input failed verification: " + reference["path"]) from error
        expires = value.get("expiresAt")
        require(isinstance(expires, str), "Provider authority needs a current expiration.")
        try:
            expires = datetime.fromisoformat(expires)
        except ValueError as error:
            raise ValueError("Provider authority expiration is invalid.") from error
        require(expires.tzinfo is not None and datetime.now(timezone.utc) < expires,
                "Provider authority expired before protected media verification.")
        require(value.get("authorized") is True and value.get("task") == context["task"],
                "Provider authority must cover the exact task and be authorized.")
        return value, expires

    speech = case == "speech"
    source = selection["wav" if speech else "source"]
    require_provider_reference(context, source, "input")
    if speech:
        require_provider_reference(context, selection["map"], "input")
    grant, grant_expires = authority(selection["authorization"], "consent" if case == "capture" else "rights")
    terms, terms_expire = authority(selection["terms"], "rights")
    scope = {"speech": "speech-analysis", "poses": "gnm-pose", "capture": "gnm-capture"}[case]
    require(grant.get("schemaVersion") == ("bubo-performance-input-authorization/v1" if speech else "bubo-gnm-source-authorization/v1")
            and grant.get("purpose") == WORKFLOW and grant.get("scope") == scope and grant.get("source") == source,
            "Provider source grant differs from the exact purpose, scope or input.")
    require(type(terms.get("maximumAttempts")) is int
            and 1 <= terms["maximumAttempts"] <= 16 and terms.get("modelId") == installation["modelId"]
            and terms.get("installation") == selection["installation"], "Provider terms differ from the exact model or allowance.")
    require((terms.get("schemaVersion"), terms.get("purpose")) == (("bubo-audio2face-terms/v1", "local-audio2face-inference") if speech
            else ("bubo-gnm-terms/v1", "local-gnm-inference")), "Provider terms differ from the selected workflow.")
    if not speech:
        require(terms.get("backend") == selection["backend"] == CASES[case][0]
                and terms.get("sharedState") == context["roots"]["mediaState"],
                "GNM terms differ from the exact backend and shared media state.")
    deadline = min(grant_expires, terms_expire)
    if speech and selection.get("conditioning") is not None:
        require(conditioning is not None, "Speech qualification is missing its registered conditioning installation.")
        choice = selection["conditioning"]
        conditioned_terms, conditioned_expiry = authority(choice["terms"], "rights")
        require(conditioned_terms.get("schemaVersion") == "bubo-audio2emotion-terms/v1"
                and conditioned_terms.get("purpose") == "offline-audio2face-internal-conditioning"
                and conditioned_terms.get("releaseRevision") == CONDITIONING_RELEASE
                and conditioned_terms.get("installation") == selection["installation"]
                and conditioned_terms.get("conditioningInstallation") == choice["installation"]
                and all(conditioned_terms.get(key) == conditioning[key] for key in ("model", "sourceNetwork", "license"))
                and all(conditioned_terms.get(key) == selection[key] for key in ("wav", "playableStart", "playableEnd")),
                "Current conditioning terms must bind the exact selected model, license and playable take.")
        deadline = min(deadline, conditioned_expiry)
    require(datetime.now(timezone.utc) < deadline,
            "Provider authority expired before protected media verification.")
    return grant, deadline


def provider_inputs(root, case, selection, roots, *, rehash, context=None, check_dispatch=None, check_claim=None,
                    retained_references=(), authenticated=(), guard=None, retain_capture_guard=None):
    speech = case == "speech"
    require(not selection["installation"]["path"].lower().endswith(".wav"), "A WAV cannot be an installation descriptor.")
    if context is not None:
        require_provider_reference(context, selection["installation"], "input")
        require(os.path.normcase(selection["installation"]["path"]) != os.path.normcase(selection["wav" if speech else "source"]["path"]),
                "The installation descriptor and protected provider source need distinct paths.")
    tracked = dict(authenticated)

    def track(name, identity):
        require(tracked.setdefault(name, identity) == identity,
                "Retained provider reference changed during qualification: " + name)

    if context is not None and not speech:
        require_provider_reference(context, selection["source"], "input")
    source = selection if speech else document(root, selection["source"], 1_048_576, observe=track, guard=guard)[0]
    if case == "capture" and (retain_capture_guard is not None or guard is None):
        media = [source["capture"][key] for key in ("original", "rgb", "timeline")]
        guard = private_media_guard(root, media)
        if retain_capture_guard is not None:
            retain_capture_guard(guard)
    elif speech and guard is None:
        guard = private_media_guard(root, [selection["wav"]])
    if check_dispatch:
        check_dispatch()

    installation, _ = document(root, selection["installation"], 8_388_608, observe=track, guard=guard)
    conditioning = conditioning_input(root, selection, context, installation, guard=guard, observe=track) if speech else None

    def verify_authority():
        if check_dispatch:
            check_dispatch()
        if conditioning is not None:
            require(conditioning_input(root, selection, context, installation, guard=guard, observe=track) == conditioning,
                    "The retained conditioning installation changed.")
        return provider_authority(root, case, selection, context, installation, guard=guard, conditioning=conditioning)

    grant, _ = verify_authority() if context is not None else (None, None)
    def verify_private_read():
        if check_claim:
            check_claim(source)
        if not speech:
            document(root, selection["source"], 1_048_576, guard=guard)
        deadline = verify_authority()[1]
        recheck_references()
        return deadline

    if grant is not None and not speech:
        capture = source.get("capture") or {}
        require(grant.get("original") == capture.get("original") and grant.get("performer") == capture.get("performer"),
                "GNM source grant differs from the original media or selected performer.")
        if case == "capture":
            performer = capture.get("performer")
            require(isinstance(performer, str) and re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,63}", performer),
                    "GNM capture requires an explicit valid performer in the source and grant.")
            for key in ("original", "rgb", "timeline"):
                require_provider_reference(context, capture[key], "input")
    claim_ref = check_claim(source) if check_claim else None
    inventory = installation["files"]
    require(isinstance(inventory, list) and 0 < len(inventory) <= (256 if speech else 32_768),
            "The selected provider inventory must be bounded.")
    primary_snapshot = tool_inventory(root, installation["toolRoot"], inventory, roots, speech) if rehash else None
    conditioning_snapshot = (tool_inventory(root, conditioning["toolRoot"], conditioning["files"], roots, True)
                             if rehash and conditioning is not None else None)

    def snapshot():
        primary = primary_snapshot()
        return primary | conditioning_snapshot() if conditioning_snapshot is not None else primary

    before = snapshot() if rehash else None

    def verify_protected_read():
        deadline = verify_private_read() if context is not None else None
        require(snapshot() == before, "The retained provider inventory changed during qualification.")
        recheck_references()
        if deadline is not None:
            require(datetime.now(timezone.utc) < deadline, "Provider authority expired before protected media verification.")

    def recheck_retained_inputs():
        document(root, selection["installation"], 8_388_608, observe=track, guard=guard)
        verify_protected_read()

    files = [(selection[key], 65_536, 1) for key in ("terms", "authorization")]
    files.extend((item, MAX_ASSET, 1 if speech else 0) for item in inventory)
    if conditioning is not None:
        files.extend((item, MAX_ASSET if item != conditioning["model"] else 65_536, 1) for item in conditioning["files"])
        files.append((selection["conditioning"]["terms"], 65_536, 1))
    media = []
    if speech:
        files.append((selection["map"], 262_144, 1))
        media.append((selection["wav"], 80 * 1024 * 1024, 1))
    elif case == "capture":
        media.extend((source["capture"][key], bound, 1) for key, bound in
                     (("original", 2 * 1024**3), ("rgb", 512 * 1024**2 + 4096), ("timeline", 2 * 1024**2)))

    if rehash:
        typed = [selection["authorization"], selection["terms"], *retained_references]
        if speech:
            typed.append(selection["map"])
            if conditioning is not None:
                typed.append(selection["conditioning"]["terms"])
        else:
            typed.append(selection["source"])
        if claim_ref is not None:
            typed.append(claim_ref)
        typed.extend(item for item, _, _ in media)
        for item in typed:
            name = file_ref(item)["path"]
            track(name, path_stamp(project_path(root, name)))
        for name, identity in before.items():
            track(name, identity)

    def recheck_references():
        for name, expected in tracked.items():
            require(path_stamp(project_path(root, name)) == expected,
                    "Retained provider reference changed during qualification: " + name)

    def verify_files(inventory_files, before_body=None, file_guard=None):
        for item, bound, minimum in inventory_files:
            ref = file_ref(item)
            file = project_path(root, ref["path"])
            if rehash:
                try:
                    hash_file(file, ref["sha256"], bound, minimum=minimum, before_body=before_body, guard=file_guard)
                except ValueError as error:
                    raise ValueError("Retained provider input failed verification: " + ref["path"] + ". " + str(error)) from error

    verify_files(files, file_guard=guard)
    if rehash and conditioning is not None:
        verify_protected_read()
        local_model, _ = document(root, conditioning["model"], 65_536, observe=track, guard=guard)
        require(local_model == {"networkInfoPath": "network_info.json", "networkPath": "network.trt", "modelConfigPath": "model_config.json"},
                "Conditioning must bind its exact local TensorRT plan and vendor configuration.")
    if rehash:
        verify_files(media, verify_protected_read)
        recheck_retained_inputs()
    return (installation, source), recheck_retained_inputs if rehash else None


def speech_cadence(cadence, diagnostic):
    require(isinstance(cadence, dict) and cadence.keys() == {"numerator", "denominator"}, diagnostic)
    numerator, denominator = cadence["numerator"], cadence["denominator"]
    require(type(numerator) is int and type(denominator) is int and 1 <= numerator <= 240_000
            and 1 <= denominator <= 1001 and denominator <= numerator <= 60 * denominator, diagnostic)
    return numerator, denominator


def installed_speech_cadence(installation, receipt):
    profile = installation.get("profile")
    require(profile in ("regression", "diffusion") and type(installation.get("samplingRate")) is int
            and 8000 <= installation["samplingRate"] <= 96000, "The installed Audio2Face profile or sample rate is invalid.")
    identity, recorded_identity = installation.get("identityIndex"), receipt.get("identityIndex")
    if profile == "regression":
        require(identity is None and recorded_identity is None and installation.get("cadence") is None,
                "Regression cannot select a diffusion identity or cadence.")
        return 60, 1
    require(type(identity) is int and 0 <= identity <= 2 and type(recorded_identity) is int and recorded_identity == identity,
            "Diffusion requires an installed identity from 0 to 2 and the same recorded identity.")
    return speech_cadence(installation.get("cadence"), "The installed Audio2Face cadence is outside the supported frame rate.")


def callback_ticks(raw, receipt, mapping, track, clock, installation):
    require(len(raw) >= 32, "Audio2Face callback packet is truncated.")
    magic, rate, numerator, denominator, samples, width, count = struct.unpack_from("<8s6i", raw)
    master_rate, length = clock["rate"], clock_length(clock)
    expected_numerator, expected_denominator = installed_speech_cadence(installation, receipt)
    recorded_cadence = speech_cadence(receipt.get("frameRate"), "The Audio2Face receipt cadence is invalid.")
    require(magic == b"BUBOA2F1" and 8000 <= rate <= 96000 and rate == receipt["providerRate"] == installation["samplingRate"]
            and 1 <= denominator <= 1001 and denominator <= numerator <= 60 * denominator
            and numerator * expected_denominator == expected_numerator * denominator
            and recorded_cadence == (numerator, denominator)
            and samples == (length * rate + master_rate - 1) // master_rate and 1 <= samples <= 100 * rate
            and 1 <= width <= 512 and 1 <= count <= 24004 and width * count <= 1_000_000 and receipt["frameCount"] == count,
            "Audio2Face callback header differs from the exact registered rates, duration or layout.")
    require(mapping["schemaVersion"] == "bubo-audio2face-map/v1" and 1 <= len(mapping["bindings"]) <= 256,
            "The Audio2Face callback projection needs its exact named map.")
    playable_scale = master_rate * expected_denominator
    maximum_playable = (length * expected_numerator + playable_scale - 1) // playable_scale + 1
    maximum_preroll = (30 * expected_numerator + expected_denominator - 1) // expected_denominator + 1
    require((maximum_playable + maximum_preroll) * len(mapping["bindings"]) <= 600_000,
            "The Audio2Face map and playable duration exceed the registered cadence's source key budget.")
    bindings = {}
    projected = {}
    for binding in mapping["bindings"]:
        pair = (binding["group"], binding["name"])
        channel, neutral, gain = binding["channel"], binding["neutral"], binding.get("gain", 1)
        require(pair not in bindings and channel not in projected and pair[0] in ("skin", "tongue")
                and finite(neutral) and abs(neutral) <= 1 and finite(gain) and abs(gain) <= 16,
                "The Audio2Face map has ambiguous names or unsupported projection values.")
        bindings[pair] = (channel, neutral, gain)
        projected[channel] = {"id": channel, "neutral": neutral, "keys": []}

    at = 32
    names, unmapped, layout = set(), [], []
    for _ in range(width):
        require(at + 2 <= len(raw), "Audio2Face callback names are truncated.")
        group, size = struct.unpack_from("BB", raw, at)
        at += 2
        require(group in (0, 1) and size > 0 and at + size <= len(raw), "The Audio2Face callback has an invalid named weight.")
        name = raw[at:at + size].decode("utf-8")
        at += size
        pair = (("skin", "tongue")[group], name)
        require(name == name.strip() and len(name.encode("utf-16-le")) <= 256
                and not any(unicodedata.category(character) == "Cc" for character in name)
                and pair not in names, "Audio2Face callback names are invalid or duplicated.")
        names.add(pair)
        layout.append(bindings.get(pair))
        if pair not in bindings:
            unmapped.append("/".join(pair))
    require(bindings.keys() <= names and receipt["unmappedNames"] == unmapped,
            "The Audio2Face callback name inventory differs from its canonical projection.")
    stride = struct.Struct("<qq" + str(width) + "f")
    require(len(raw) - at == count * stride.size, "The Audio2Face callback payload is truncated or has extra bytes.")

    def convert(position):
        whole, remainder = divmod(abs(position) * master_rate, rate)
        rounded = whole + (2 * remainder >= rate)
        return -rounded if position < 0 else rounded

    interval = (rate * denominator + numerator - 1) // numerator
    interval_scale = master_rate * denominator
    playable_limit = (length * numerator + interval_scale - 1) // interval_scale + 1
    first = next_position = previous_tick = covered_end = None
    measured, frames_before_zero, playable_frames, emitted, moving = set(), 0, 0, 0, False
    for start, end, *weights in stride.iter_unpack(memoryview(raw)[at:]):
        position = convert(start)
        require(-30 * rate <= start < end <= samples + 2 * interval and end - start <= interval + 1
                and (next_position is None or start == next_position)
                and (previous_tick is None or position > previous_tick),
                "Audio2Face callback intervals have a gap, reorder, or invalid signed timestamp.")
        if first is None:
            first = start
        next_position, previous_tick = end, position
        require(all(finite(weight) and abs(weight) <= 16 for weight in weights), "The Audio2Face callback weights are invalid.")
        if position > length:
            continue
        covered_end = min(length, convert(end))
        if position < 0:
            frames_before_zero += 1
        else:
            playable_frames += 1
        measured_frame = 0 <= start < samples
        if measured_frame:
            measured.add(position)
        for binding, weight in zip(layout, weights):
            if binding is not None:
                channel, neutral, gain = binding
                value = min(1, max(-1, neutral + weight * gain))
                projected[channel]["keys"].append({"tick": str(position), "value": value})
                moving |= measured_frame and abs(value - neutral) > .0001
                emitted += 1
    preroll_limit = (30 * numerator + denominator - 1) // denominator + 1
    require(first == tick(receipt["firstCallback"], allow_preroll=True)
            and next_position == tick(receipt["finalCallbackEnd"], allow_preroll=True)
            and frames_before_zero <= preroll_limit and playable_frames <= playable_limit and emitted <= 600_000,
            "The real Audio2Face callbacks do not bind the receipt or satisfy the callback bounds.")
    require(first <= 0, "The real Audio2Face callbacks do not cover provider sample zero.")
    require(covered_end == length, "The real Audio2Face callbacks do not cover the complete approved master interval.")
    require(next_position >= samples, "The real Audio2Face callbacks end before the approved provider sample count.")
    require(moving, "The real Audio2Face callbacks contain no measured in-interval motion.")
    channels = sorted(projected.values(), key=lambda channel: channel["id"])
    if tick(channels[0]["keys"][-1]["tick"], allow_preroll=True) < covered_end:
        require(playable_frames < playable_limit and emitted + len(channels) <= 600_000,
                "The derived terminal key exceeds the allowed track budget.")
        for channel in channels:
            channel["keys"].append({"tick": str(covered_end), "value": channel["keys"][-1]["value"]})
    require(track["channels"] == channels, "Canonical speech keys differ from the exact named Audio2Face callbacks and terminal projection.")
    return measured


def read_speech_callbacks(root, attempt, receipt, observe=None, guard=None):
    require(receipt.get("callbacks") is not None, "Speech qualification requires callbacks bound by the native speech receipt.")
    ref = file_ref(receipt.get("callbacks"))
    require(ref["path"] == attempt + "/result.bin", "The retained callback packet escaped the exact native-owned attempt.")
    path = project_path(root, ref["path"])
    check_identity = (lambda identity: guard(path, ref["sha256"], identity)) if guard else None
    with held_file(path, MAX_CALLBACK_BYTES, guard_identity=check_identity) as stream:
        observed = descriptor_stamp(stream) if observe else None
        raw = stream.read(MAX_CALLBACK_BYTES + 1)
    require(len(raw) <= MAX_CALLBACK_BYTES and sha256(raw).hexdigest() == ref["sha256"],
            "The retained callback packet changed from the exact speech receipt.")
    if observe:
        observe(ref["path"], observed)
    return raw, ref


def check_reserved_claim(root, name, expected_fields, retained_ref=None, observe=None, guard=None):
    if retained_ref is not None:
        require(file_ref(retained_ref)["path"] == name, "The retained claim escaped its exact protected attempt.")
    claim, reference = document(root, retained_ref if retained_ref is not None else name, 65_536, observe=observe, guard=guard)
    require(all(claim.get(key) == value for key, value in expected_fields.items()),
            "The exact protected source, installation and terms were never reserved for this attempt.")
    return reference


def provider_attempt(case, data, context):
    require(data.get("operation") == case and data.get("stage") == "inferred-track" and data.get("qualified") is False,
            "The provider output must be the exact unqualified native inference stage.")
    track_ref, receipt_ref = file_ref(data.get("track")), file_ref(data.get("evidence"))
    family, filename = ("audio2face", "speech-track.json") if case == "speech" else ("gnm", "track.json")
    prefix = context["roots"]["state"] + "/" + family + "/attempts/"
    match = re.fullmatch(re.escape(prefix) + r"([a-f0-9]{32})/receipt\.json", receipt_ref["path"])
    require(match is not None and track_ref["path"] == prefix + match[1] + "/" + filename,
            "Canonical outputs must belong to the exact native-owned attempt.")
    return prefix + match[1], track_ref, receipt_ref


def provider_claim(root, case, attempt, dispatch, build_id, source, retained_claim=None, observe=None, guard=None):
    request, _, context, _ = dispatch
    speech = case == "speech"
    backend = CASES[case][0]
    selection = request["speech" if speech else "gnm"]
    original = selection["wav"] if speech else (source.get("capture") or {}).get("original", selection["source"])
    claim_source = {"wav": original} if speech else {
        "backend": backend, "original": original, "source": selection["source"], "authorization": selection["authorization"]}
    if speech and (conditioning := selection.get("conditioning")) is not None:
        claim_source["conditioning"] = conditioning
    family = "audio2face" if speech else "gnm/" + backend
    claim_name = (context["roots"]["mediaState"] + "/model-to-performance/" + family + "/" + file_ref(original)["sha256"]
                  + "/claim-" + PurePosixPath(attempt).name + ".json")
    return check_reserved_claim(root, claim_name, {
        "attempt": attempt, "requestId": request["requestId"], "runtimeBuildSha256": build_id,
        "task": context["task"], "installation": selection["installation"], "terms": selection["terms"], **claim_source
    }, retained_claim, observe, guard)


def check_provider(root, case, data, dispatch, build_id, expectations, inputs, retained_claim=None, *, observe=None, guard=None):
    request, _, context, _ = dispatch
    backend, kind = CASES[case]
    attempt, track_ref, receipt_ref = provider_attempt(case, data, context)
    selection = request["speech" if case == "speech" else "gnm"]
    if case == "speech":
        backend = selection.get("backend", backend)
    installation, source = inputs
    receipt, _ = document(root, receipt_ref, 2_097_152, observe=observe, guard=guard)
    if retained_claim is None or "claim" in receipt:
        claim_identity = file_ref(receipt.get("claim"))
        require(retained_claim is None or retained_claim == claim_identity,
                "Native evidence does not bind the original attempt reservation.")
    else:
        # Historical reports predate claim binding in the native receipt.
        # Their already verified retained identity still has to match exactly.
        claim_identity = retained_claim
    claim_ref = provider_claim(root, case, attempt, dispatch, build_id, source, claim_identity, observe, guard)
    track, _ = document(root, track_ref, observe=observe, guard=guard)
    original = selection["wav"] if case == "speech" else (source.get("capture") or {}).get("original", selection["source"])
    clock = source["clock"]
    schema = "bubo-performance-speech/v1" if case == "speech" else "bubo-performance-gnm/v1"
    require(receipt["schemaVersion"] == schema and receipt["backend"] == backend and receipt["runtimeBuildSha256"] == build_id
            and receipt["track"] == track_ref and receipt["original"] == original and receipt["clock"] == clock
            and all(receipt[key] == selection[key] for key in ("installation", "authorization", "terms")),
            "The provider receipt does not bind the exact selection, backend, build and output.")
    measured_ticks = None
    worker_evidence = {}
    if case == "speech":
        conditioning = conditioning_input(root, selection, context, installation, guard=guard, observe=observe)
        verify_conditioning_receipt(receipt, selection, conditioning)
        require(all(receipt[key] == selection[key] for key in ("map", "playableStart", "playableEnd"))
                and receipt["model"] == installation["model"] and receipt["sdkRevision"] == installation["sdkRevision"]
                and receipt["filterDelay"] == "0" and receipt["resampler"] == "centered-hann-sinc-v1"
                and receipt["timingQualification"] == "needs-reviewed-visible-event-measurement",
                "The speech receipt lacks exact playable interval or callback evidence.")
        require((backend, installation.get("profile")) in (("audio2face-3d-regression", "regression"),
                                                          ("audio2face-3d-diffusion", "diffusion")),
                "Speech evidence must use the exact selected backend and installed profile.")
        callbacks, callback_ref = read_speech_callbacks(root, attempt, receipt, observe, guard)
        mapping, _ = document(root, selection["map"], 262_144, observe=observe, guard=guard)
        measured_ticks = callback_ticks(callbacks, receipt, mapping, track, clock, installation)
        worker_evidence["callbacks"] = callback_ref
    else:
        require(receipt["operation"] == case and receipt["source"] == selection["source"]
                and receipt["qualification"] == "needs-native-and-runtime-qualification", "The GNM receipt has invalid source ancestry.")
        observed, _ = document(root, receipt["observations"], 2_097_152, observe=observe, guard=guard)
        worker_track, worker_track_ref = document(root, receipt["workerTrack"], observe=observe, guard=guard)
        _, worker_request = document(root, receipt["workerRequest"], 2_097_152, observe=observe, guard=guard)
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
    events = check_track(track, kind, clock, expectations["events"], measured_ticks)
    return {"track": track_ref, "receipt": receipt_ref, "claim": claim_ref, "matchedTrackEvents": list(events),
            "trackEventTicks": events, **worker_evidence}


def check_package(root, data, dispatch, track_ref, build_id, *, observe=None, guard=None):
    request = dispatch[0]
    require(data["stage"] == "baked" and data["valid"] is True and data["manifest"] == request["manifest"]
            and data["bakeReceipt"] == request["bakeReceipt"], "Native package verification did not bind the exact baked candidate.")
    manifest, _ = document(root, data["manifest"], 65_536, observe=observe, guard=guard)
    recipe, _ = document(root, manifest["recipe"], 262_144, observe=observe, guard=guard)
    require(manifest["runtimeBuildSha256"] == build_id and track_ref in [source["track"] for source in recipe["sources"]],
            "The verified portable recipe does not consume the exact provider output.")
    bake, _ = document(root, data["bakeReceipt"], 65_536, observe=observe, guard=guard)
    verification, _ = document(root, data["verification"], 1_048_576, observe=observe, guard=guard)
    package, ref = document(root, data["package"], 1_048_576, observe=observe, guard=guard)
    require(package["schemaVersion"] == "hephaera-performance-package/v1" and bake["package"] == ref
            and bake["manifest"] == data["manifest"] and bake["verification"] == data["verification"]
            and verification["schemaVersion"] == "bubo-performance-blender-verification/v1"
            and verification["freshImport"] is True, "Portable and fresh-process verification receipts differ.")
    rig, _ = document(root, bake["rigReceipt"], 65_536, observe=observe, guard=guard)
    require(rig["manifest"] == data["manifest"], "The rig receipt names a different performance manifest.")
    for item in (rig["inspection"], rig["source"], rig["authorization"], bake["rigReview"], bake["blend"]):
        exact = file_ref(item)
        observe_artifact = (lambda identity: observe(exact["path"], identity)) if observe else None
        hash_file(project_path(root, exact["path"]), exact["sha256"], guard=guard, observe=observe_artifact)
    composition = PurePosixPath(data["manifest"]["path"]).parent / "composition"
    curves = file_ref(bake["curves"])
    require(curves["path"] == str(composition / "curves.json"), "The baked curves escaped the exact saved composition.")
    composition_dir = project_path(root, composition.as_posix())
    composition_stamp = path_stamp(composition_dir)
    require({item.name for item in composition_dir.iterdir()} == {"curves.json", "receipt.json"},
            "The saved composition directory contains unexpected artifacts.")
    composition_receipt, _ = document(root, str(composition / "receipt.json"), 65_536, observe=observe, guard=guard)
    require(composition_receipt["schemaVersion"] == "bubo-performance-composition/v1"
            and composition_receipt["manifest"] == data["manifest"] and composition_receipt["curves"] == curves,
            "The saved composition receipt does not bind the exact baked curves.")
    observe_curves = (lambda identity: observe(curves["path"], identity)) if observe else None
    hash_file(project_path(root, curves["path"]), curves["sha256"], MAX_JSON, guard=guard, observe=observe_curves)
    require(path_stamp(composition_dir) == composition_stamp, "The saved composition inventory changed during verification.")
    if observe:
        observe(composition.as_posix(), composition_stamp)
    folder = project_path(root, ref["path"]).parent
    inventory_stamp = path_stamp(folder)
    require({item.name for item in folder.iterdir()} == {"performance.glb", "bindings.json", "package.json"},
            "The portable package inventory differs from its sealed artifacts.")
    for key, name, authored in (("glb", "performance.glb", "authoredGlb"), ("bindings", "bindings.json", "authoredBindings")):
        member = package[key]
        original = file_ref(bake[authored])
        original_file = project_path(root, original["path"])
        observe_original = (lambda identity: observe(original["path"], identity)) if observe else None
        file = project_path(folder, name)
        observe_member = (lambda identity: observe(file.relative_to(root).as_posix(), identity)) if observe else None
        require(member["path"] == name and member["sha256"] == original["sha256"]
                and verification[key] == original
                and hash_file(original_file, original["sha256"], guard=guard, observe=observe_original) == member["bytes"]
                and hash_file(file, member["sha256"], guard=guard, observe=observe_member) == member["bytes"],
                "A sealed package member differs from the independently loaded artifact.")
    require(path_stamp(folder) == inventory_stamp, "The portable package inventory changed during verification.")
    if observe:
        observe(folder.relative_to(root).as_posix(), inventory_stamp)
    return package, ref


def check_visible(root, observation, package, package_ref, track_ref, expected, private_media=(), *, observe=None, guard=None):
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
    check = guard if guard is not None else private_media_guard(root, private_media)
    for item in artifacts:
        file_ref(item)
        file = project_path(root, item["path"])
        observe_artifact = (lambda identity: observe(item["path"], identity)) if observe else None
        hash_file(file, item["sha256"], guard=check, observe=observe_artifact)
    return list(events)


def check_contact(root, data, dispatch, package_ref, package, expected, *, observe=None, guard=None):
    request = dispatch[0]
    choice = request["contactTiming"]
    receipt, ref = document(root, data["evidence"], 2_097_152, observe=observe, guard=guard)
    annotations, _ = document(root, choice["annotations"], 65_536, observe=observe, guard=guard)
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
    document(root, choice["report"], 2_097_152, observe=observe, guard=guard)
    document(root, choice["probes"], 1_048_576, observe=observe, guard=guard)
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
    delivery = prepare_dispatch(root, options.case, options.request, options.context)
    speech = options.case == "speech"
    selection = delivery[0]["speech" if speech else "gnm"]
    backend = selection.get("backend", CASES[options.case][0]) if speech else CASES[options.case][0]
    available = [item for item in performance["backends"] if item["operation"] == options.case and item["id"] == backend]
    if performance["schemaVersions"]["request"] != "bubo-performance-request/v1" or not available:
        raise NotRun("The pinned runtime does not advertise the selected native provider.")
    if speech and selection.get("conditioning") is not None:
        conditioning_capability = performance.get("audio2FaceConditioning", {})
        if (conditioning_capability.get("operation"), conditioning_capability.get("profile"),
                conditioning_capability.get("releaseRevision"), conditioning_capability.get("optIn")) != (
                    "speech", CONDITIONING_PROFILE, CONDITIONING_RELEASE, True):
            raise NotRun("The pinned runtime does not advertise the exact optional offline conditioning profile.")
    authenticated = {}

    def observe_authentication(name, identity):
        require(authenticated.setdefault(name, identity) == identity,
                "Retained provider reference changed during qualification: " + name)

    policies = provider_policies(delivery[2])
    guard = (private_media_guard(root, [selection["wav"]] if speech else [])
             if options.case != "capture" else None)

    def retain_capture_guard(captured):
        nonlocal guard
        guard = captured

    def check_dispatch():
        document(root, delivery[1], 65_536, guard=guard, observe=observe_authentication)
        document(root, delivery[3], 1_048_576, guard=guard, observe=observe_authentication)
        for ref in policies:
            hash_file(project_path(root, ref["path"]), ref["sha256"], 4_194_304, guard=guard)

    def admit_inputs(*, rehash=False, check_claim=None, retained_references=(), retain_capture=False):
        try:
            return provider_inputs(root, options.case, selection, delivery[2]["roots"],
                rehash=rehash, context=delivery[2], check_dispatch=check_dispatch, check_claim=check_claim,
                retained_references=retained_references, authenticated=authenticated.items(), guard=guard,
                retain_capture_guard=retain_capture_guard if retain_capture else None)
        except FileNotFoundError as error:
            raise NotRun("A selected local provider, model, terms, authority or fixture input is unavailable: " + str(error.filename)) from error

    # A metadata-only admission establishes the exact selected media and
    # current authority without opening a capture or speech body.
    inputs, recheck_retained_inputs = admit_inputs(retain_capture=options.case == "capture")
    expectations, expectations_ref = document(root, options.expectations, 65_536, guard=guard, observe=observe_authentication)
    require(expectations["schemaVersion"] == EXPECTED and expectations["case"] == options.case
            and expectations["request"] == delivery[1] and expectations_ref not in (delivery[1], delivery[3]),
            "Supply separate independent expectations for the exact registered native request.")

    retained_claim = None
    if options.retained_report:
        retained, retained_ref = document(root, {"path": options.retained_report, "sha256": options.retained_report_sha256},
                                         guard=guard, observe=observe_authentication)
        retained_references = (retained_ref, delivery[1], delivery[3], expectations_ref, *policies)
        require(retained["schemaVersion"] == REPORT and retained["case"] == options.case
                and retained["runtimeBuildSha256"] == build_id and retained["revision"] == options.revision
                and retained["catalogueSha256"] == options.catalogue and retained["expectations"] == expectations_ref
                and retained["native"]["status"] == "executed",
                "A retained report must refer to an actual execution on this exact request and build.")
        envelope = retained["native"]["envelope"]
        retained_claim = file_ref(retained["native"]["claim"])
        attempt, _, _ = provider_attempt(options.case, check_envelope(envelope, options.case, delivery), delivery[2])
        def check_claim(source):
            return provider_claim(root, options.case, attempt, delivery, build_id, source, retained_claim, guard=guard)

        verified_inputs, recheck_retained_inputs = admit_inputs(rehash=True, check_claim=check_claim,
                                                               retained_references=retained_references)
        require(verified_inputs == inputs, "Selected provider inputs changed before retained verification.")
        native_state = "retained-evidence-checked"

    named_events(expectations["events"], clock_length(inputs[1]["clock"]), source=True)

    if not options.retained_report:
        envelope = dispatch_cli(binary, root, options.case, delivery, guard=guard, observe=observe_authentication)
        native_state = "executed"
    data = check_envelope(envelope, options.case, delivery)
    consumed = {}

    def observe_output(name, identity):
        require(consumed.setdefault(name, identity) == identity, "Retained provider output changed during qualification: " + name)

    def close_evidence():
        if recheck_retained_inputs:
            if options.retained_report:
                document(root, retained_ref, guard=guard, observe=observe_authentication)
            recheck_retained_inputs()
        else:
            check_dispatch()
        for name, identity in authenticated.items():
            require(path_stamp(project_path(root, name)) == identity,
                    "Retained provider reference changed during qualification: " + name)
        for name, identity in consumed.items():
            require(path_stamp(project_path(root, name)) == identity, "Retained provider output changed during qualification: " + name)

    artifacts = check_provider(root, options.case, data, delivery, build_id, expectations, inputs, retained_claim,
                               observe=observe_output, guard=guard)
    if not options.retained_report:
        attempt, _, _ = provider_attempt(options.case, data, delivery[2])

        def check_fresh_claim(source):
            return provider_claim(root, options.case, attempt, delivery, build_id, source, artifacts["claim"], guard=guard)

        verified_inputs, recheck_retained_inputs = provider_inputs(root, options.case, selection, delivery[2]["roots"],
            rehash=True, context=delivery[2], check_dispatch=check_dispatch, check_claim=check_fresh_claim,
            retained_references=(delivery[1], delivery[3], expectations_ref, *policies), authenticated=authenticated.items(), guard=guard)
        require(verified_inputs == inputs, "Native provider inputs changed before post-execution verification.")
    def report_native():
        close_evidence()
        report.update(revision=options.revision, catalogueSha256=options.catalogue, runtimeBuildSha256=build_id,
                      expectations=expectations_ref, native={"status": native_state, "envelope": envelope, **artifacts})

    if not options.package_request:
        report_native()
        return

    close_evidence()
    accepted = {}
    stage_files = {}

    def observe_stage(stage):
        files = stage_files.setdefault(stage, {})

        def observe(name, identity):
            location = Path(name)
            if not location.is_absolute():
                location = project_path(root, name)
            require(files.setdefault(location, identity) == identity,
                    "A secondary qualification artifact changed during verification: " + name)

        return observe

    def publish_optional_results():
        report_native()
        invalid = None
        for name, result in accepted.items():
            try:
                for location, identity in stage_files[name].items():
                    require(path_stamp(location) == identity,
                            "A secondary qualification artifact changed before publication: " + str(location))
            except QUALIFICATION_ERRORS as error:
                if invalid is None:
                    invalid = error
                if name == "package":
                    break
            else:
                report[name] = result
        if invalid is not None:
            raise invalid

    try:
        observe_package = observe_stage("package")
        package_dispatch = prepare_secondary_dispatch(root, "verify-package", options.package_request, options.package_context,
                                                     guard, observe=observe_package)
        baked = dispatch_cli(binary, root, "verify-package", package_dispatch, guard=guard, observe=observe_package)
        package, package_ref = check_package(root, baked["data"], package_dispatch, artifacts["track"], build_id,
                                             observe=observe_package, guard=guard)
        accepted["package"] = {"status": "verified", "reference": package_ref, "bakeReceipt": baked["data"]["bakeReceipt"]}
        if options.observations:
            observe_visible = observe_stage("visible")
            supplied = file_ref({"path": options.observations, "sha256": options.observations_sha256})
            observed, observed_ref = document(root, supplied, guard=guard, observe=observe_visible)
            require(observed_ref not in (expectations_ref, package_ref, artifacts["track"], artifacts["receipt"]),
                    "Independent visual observations must be supplied as separate evidence.")
            events = check_visible(root, observed, package, package_ref, artifacts["track"], expectations["visibleEvents"],
                                   observe=observe_visible, guard=guard)
            accepted["visible"] = {"status": "supplied-evidence-checked", "reference": observed_ref, "matchedEvents": events}
        if options.timing_request:
            observe_contact = observe_stage("contactTiming")
            timing_dispatch = prepare_secondary_dispatch(root, "contact-timing", options.timing_request, options.timing_context,
                                                        guard, observe=observe_contact)
            timing = dispatch_cli(binary, root, "contact-timing", timing_dispatch, guard=guard, observe=observe_contact)
            contact = check_contact(root, timing["data"], timing_dispatch, package_ref, package, expectations["visibleEvents"],
                                    observe=observe_contact, guard=guard)
            accepted["contactTiming"] = {"status": "measured", **contact}
    except QUALIFICATION_ERRORS:
        publish_optional_results()
        raise
    publish_optional_results()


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
    def test_conditioned_retention_requires_exact_claim_receipt_and_current_scope(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            references = []

            def put(name, value, kind=None):
                file = root / name
                file.parent.mkdir(parents=True, exist_ok=True)
                data = value if isinstance(value, bytes) else json.dumps(value).encode()
                file.write_bytes(data)
                reference = {"path": name, "sha256": sha256(data).hexdigest()}
                if kind:
                    references.append(dict(reference, kind=kind))
                return reference

            roots = {"state": "state", "staging": "stage", "mediaState": "media", "tools": ["tools"]}
            context = {"task": "fixture", "roots": roots, "references": references}
            dependency = put("tools/face/model.json", b"fixture dependency")
            installation = {"toolRoot": "tools/face", "files": [dependency], "modelId": "fixture",
                            "sdkRevision": AUDIO2FACE_SDK, "target": "win-x64"}
            installed = put("inputs/face.json", installation, "input")
            wav = put("inputs/take.wav", b"synthetic private source fixture", "input")
            grant = {"task": context["task"], "authorized": True, "expiresAt": "2099-01-01T00:00:00Z"}
            selection = {"wav": wav, "playableStart": "0", "playableEnd": "100", "installation": installed,
                         "authorization": put("inputs/grant.json", {**grant, "schemaVersion": "bubo-performance-input-authorization/v1",
                             "purpose": WORKFLOW, "scope": "speech-analysis", "source": wav}, "rights"),
                         "terms": put("inputs/terms.json", {**grant, "schemaVersion": "bubo-audio2face-terms/v1",
                             "purpose": "local-audio2face-inference", "installation": installed, "modelId": "fixture",
                             "maximumAttempts": 1}, "rights"),
                         "map": put("inputs/map.json", {"fixture": True}, "input")}
            tool = "tools/conditioning"
            local_model = {"networkInfoPath": "network_info.json", "networkPath": "network.trt",
                           "modelConfigPath": "model_config.json"}
            inventory = {name: put(tool + "/" + name, local_model if name == "model.json" else b"synthetic closure fixture")
                         for name in CONDITIONING_FILES}
            conditioning = {"schemaVersion": "bubo-audio2emotion-installation/v1", "releaseRevision": CONDITIONING_RELEASE,
                            "sdkRevision": installation["sdkRevision"], "target": installation["target"], "toolRoot": tool,
                            "model": inventory["model.json"], "sourceNetwork": inventory["network.onnx"],
                            "license": inventory["LICENSE"], "files": list(inventory.values())}
            conditioner = put("inputs/conditioner.json", conditioning, "input")
            conditioned_terms = put("inputs/conditioner-terms.json", {**grant, "schemaVersion": "bubo-audio2emotion-terms/v1",
                "purpose": "offline-audio2face-internal-conditioning", "releaseRevision": CONDITIONING_RELEASE,
                "installation": installed, "conditioningInstallation": conditioner, "wav": wav, "playableStart": "0",
                "playableEnd": "100", **{field: conditioning[field] for field in ("model", "sourceNetwork", "license")}}, "rights")
            choice = {"profile": CONDITIONING_PROFILE, "installation": conditioner, "terms": conditioned_terms}
            selection["conditioning"] = choice
            attempt = "state/audio2face/attempts/" + "a" * 32
            claim_name = "media/model-to-performance/audio2face/" + wav["sha256"] + "/claim-" + "a" * 32 + ".json"
            unconditioned_claim = {"attempt": attempt, "requestId": "fixture", "task": context["task"], "runtimeBuildSha256": "b" * 64,
                                   "wav": wav, "installation": installed, "terms": selection["terms"]}
            claim = put(claim_name, dict(unconditioned_claim, conditioning=choice))
            dispatch = ({"speech": selection, "requestId": "fixture"}, None, context, None)
            original_open = Path.open

            def watch_open(file, *args, **kwargs):
                self.assertNotEqual(file, root / wav["path"], "Ineligible conditioning must leave the WAV unopened.")
                return original_open(file, *args, **kwargs)

            with mock.patch.dict(globals(), {"CONDITIONING_NETWORK": inventory["network.onnx"]["sha256"]}):
                _, recheck = provider_inputs(root, "speech", selection, roots, rehash=True, context=context)
                recheck()
                for field, value in (("sdkRevision", "a" * 40), ("target", "win-arm64")):
                    with self.subTest(matching_invalid_metadata=field):
                        invalid_face = dict(installation, **{field: value})
                        invalid_conditioner = dict(conditioning, **{field: value})
                        invalid_choice = {**choice, "installation": put("inputs/invalid-conditioner-" + field + ".json",
                                                                       invalid_conditioner, "input")}
                        invalid_selection = {**selection, "conditioning": invalid_choice,
                                             "installation": put("inputs/invalid-face-" + field + ".json", invalid_face, "input")}
                        with mock.patch.object(Path, "open", watch_open), \
                                self.assertRaisesRegex(ValueError, "pinned NVIDIA SDK and the same supported target"):
                            provider_inputs(root, "speech", invalid_selection, roots, rehash=True, context=context)
                self.assertEqual(provider_claim(root, "speech", attempt, dispatch, "b" * 64, selection), claim)
                receipt = {"conditioning": {**choice, "releaseRevision": CONDITIONING_RELEASE,
                                            "model": conditioning["model"], "sourceNetwork": conditioning["sourceNetwork"]}}
                verify_conditioning_receipt(receipt, selection, conditioning)
                with self.assertRaisesRegex(ValueError, "exact opted-in conditioning evidence"):
                    verify_conditioning_receipt({}, selection, conditioning)
                with self.assertRaisesRegex(ValueError, "exact opted-in conditioning evidence"):
                    verify_conditioning_receipt(receipt, selection, None)
                put(claim_name, unconditioned_claim)
                with self.assertRaisesRegex(ValueError, "never reserved"):
                    provider_claim(root, "speech", attempt, dispatch, "b" * 64, selection)

                (root / conditioned_terms["path"]).write_bytes(b"terms withdrawn")
                with mock.patch.object(Path, "open", watch_open), self.assertRaisesRegex(ValueError, "conditioner-terms"):
                    provider_inputs(root, "speech", selection, roots, rehash=True, context=context)

    def baked_rig_fixture(self, put, manifest):
        rig = put("baked/rig.json", {"manifest": manifest,
            "inspection": put("baked/inspection.json", {"fixture": "rig neutral"}),
            "source": put("baked/source.blend", b"Synthetic source file."),
            "authorization": put("baked/rig-use.json", {"fixture": "rig authorization"})})
        return {"rigReceipt": rig, "rigReview": put("baked/rig-review.json", {"fixture": "rig review"}),
                "blend": put("baked/authored.blend", b"Synthetic editable file.")}

    def assert_private_qualification_documents_unread(self, root, options, media):
        private_paths = {root / ref["path"] for ref in media}
        open_file = Path.open
        for field in ("expectations", "retained_report"):
            for ref in media:
                with self.subTest(private_evidence_field=field, media=ref["path"]):
                    settings = dict(vars(options), **{field: ref["path"]})
                    if field == "retained_report":
                        settings["retained_report_sha256"] = ref["sha256"]
                    body_opens = []

                    def watch_media(file, *args, **kwargs):
                        if file in private_paths:
                            body_opens.append(file)
                        return open_file(file, *args, **kwargs)

                    with mock.patch.object(Path, "open", watch_media), \
                            self.assertRaisesRegex(ValueError, "private provider media"):
                        qualify(argparse.Namespace(**settings), {})
                    self.assertEqual(body_opens, [])

    def test_pose_qualification_reaches_portable_package_and_visible_evidence(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()

            def put(name, value):
                body = value if isinstance(value, bytes) else json.dumps(value).encode()
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(body)
                return {"path": name, "sha256": sha256(body).hexdigest()}

            clock = {"rate": 24_000, "length": "100"}
            event = {"id": "left-wink", "channel": "lid-left", "earliestTick": "0", "latestTick": "1",
                     "minimumValue": .5, "maximumValue": 1}
            track = put("state/gnm/attempts/" + "a" * 32 + "/track.json", {"kind": "authored"})
            receipt = put(str(PurePosixPath(track["path"]).parent / "receipt.json"), {})
            claim = put("media/claim.json", {})
            backend = CASES["poses"][0]
            request = put("provider-request.json", {"schemaVersion": "bubo-performance-request/v1",
                "requestId": "pose-fixture", "operation": "poses", "gnm": {"backend": backend}})
            policy = put("MEDIA.md", b"Synthetic local policy.")
            context = put("provider-context.json", {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                "roots": {"state": "state", "mediaState": "media"}, "task": "fixture", "policy": {"pipeline": "LOCAL", "media": policy},
                "references": [dict(request, kind="input"), dict(policy, kind="policy")]})
            expectation = put("expected.json", {"schemaVersion": EXPECTED, "case": "poses", "request": request,
                                                "events": [event], "visibleEvents": [event]})
            build, revision, catalogue = "1" * 64, "2" * 40, "3" * 64
            recipe = put("baked/recipe.json", {"sources": [{"track": track}]})
            manifest = put("baked/manifest.json", {"recipe": recipe, "runtimeBuildSha256": build})
            visual, mapping = b"Synthetic portable geometry bytes.", b"{}"
            glb = put("baked/authored.glb", visual)
            bindings = put("baked/authored.json", mapping)
            members = {"glb": dict(put("baked/runtime/performance.glb", visual), path="performance.glb", bytes=len(visual)),
                       "bindings": dict(put("baked/runtime/bindings.json", mapping), path="bindings.json", bytes=len(mapping))}
            package = put("baked/runtime/package.json", {"schemaVersion": "hephaera-performance-package/v1",
                "clip": "Wink", "clock": clock, **members})
            verification = put("baked/check.json", {"schemaVersion": "bubo-performance-blender-verification/v1",
                "freshImport": True, "glb": glb, "bindings": bindings})
            curves = put("baked/composition/curves.json", {"fixture": "synthetic curves"})
            put("baked/composition/receipt.json", {"schemaVersion": "bubo-performance-composition/v1",
                "manifest": manifest, "curves": curves})
            bake = put("baked/receipt.json", {"manifest": manifest, "verification": verification, "package": package,
                "curves": curves, "authoredGlb": glb, "authoredBindings": bindings, **self.baked_rig_fixture(put, manifest)})
            package_request = put("package-request.json", {"schemaVersion": "bubo-performance-request/v1",
                "requestId": "package-fixture", "operation": "verify-package", "manifest": manifest, "bakeReceipt": bake})
            package_context = put("package-context.json", {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                "references": [dict(ref, kind="input") for ref in (package_request, manifest, bake)]})
            visible = put("visual-evidence.json", {"schemaVersion": OBSERVED, "package": package, "track": track,
                "clip": "Wink", "clock": clock, "observer": "Synthetic test observation",
                "events": [{"id": "left-wink", "tick": "0"}], "artifacts": [put("observed.json", {"fixture": True})]})
            data = {"operation": "poses", "stage": "inferred-track", "qualified": False, "track": track, "evidence": receipt}
            envelope = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                "status": "succeeded", "operation": "poses", "requestId": "pose-fixture", "requestSha256": request["sha256"],
                "hostContextSha256": context["sha256"], "data": data}
            retained = put("retained.json", {"schemaVersion": REPORT, "case": "poses", "revision": revision,
                "catalogueSha256": catalogue, "runtimeBuildSha256": build, "expectations": expectation,
                "native": {"status": "executed", "envelope": envelope, "claim": claim}})
            binary = root / put("bundle/bubo", b"Synthetic apphost identity.")["path"]
            build_receipt = put("bundle/build-info.json", {"fixture": True})
            caps = {"performance": {"schemaVersions": {"request": "bubo-performance-request/v1"},
                                    "backends": [{"operation": "poses", "id": backend}]}}
            for use_retained in (False, True):
                with self.subTest(use_retained=use_retained):
                    dispatched = []

                    def synthetic_dispatch(_binary, _root, operation, _request, **_options):
                        dispatched.append(operation)
                        if operation == "poses":
                            return envelope
                        return {"data": {"stage": "baked", "valid": True, "manifest": manifest, "bakeReceipt": bake,
                                         "verification": verification, "package": package}}

                    options = argparse.Namespace(case="poses", disposable_fixture=True, root=root, bubo=binary,
                        revision=revision, catalogue=catalogue, build_receipt_sha256=build_receipt["sha256"], request=request["path"],
                        context=context["path"], expectations=expectation["path"], package_request=package_request["path"],
                        package_context=package_context["path"], observations=visible["path"], observations_sha256=visible["sha256"],
                        retained_report=retained["path"] if use_retained else None,
                        retained_report_sha256=retained["sha256"] if use_retained else None, timing_request=None, timing_context=None,
                        require_runtime=True)
                    with mock.patch.object(sys, "platform", "win32"), mock.patch.object(platform, "machine", return_value="x86_64"), \
                            mock.patch.object(sys.modules[__name__], "check_runtime", return_value=(binary, caps, build)), \
                            mock.patch.object(sys.modules[__name__], "provider_inputs", return_value=(({}, {"clock": clock}), None)), \
                            mock.patch.object(sys.modules[__name__], "check_provider", return_value={"track": track, "receipt": receipt, "claim": claim}), \
                            mock.patch.object(sys.modules[__name__], "dispatch_cli", side_effect=synthetic_dispatch):
                        report = {}
                        qualify(options, report)
                    self.assertEqual(dispatched, ["verify-package"] if use_retained else ["poses", "verify-package"])
                    self.assertEqual(report["package"]["status"], "verified")
                    self.assertEqual(report["visible"]["matchedEvents"], ["left-wink"])

    def test_secondary_dispatch_reopens_exclude_original_private_file_identity(self):
        for replacement, substituted in ((None, False), ("request.json", False), ("context.json", False),
                                         ("request.json", True), ("context.json", True)):
            with self.subTest(replaced_after_invoke=replacement, substituted=substituted), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve()

                def put(name, value):
                    data = value if isinstance(value, bytes) else json.dumps(value).encode()
                    (root / name).write_bytes(data)
                    return {"path": name, "sha256": sha256(data).hexdigest()}

                private = put("selected.wav", b"selected private media")
                operation = "verify-package"
                request = put("request.json", {"schemaVersion": "bubo-performance-request/v1",
                    "operation": operation, "requestId": "fixture"})
                context = put("context.json", {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                    "references": [dict(request, kind="input")]})
                guard = private_media_guard(root, [private])
                dispatch = prepare_secondary_dispatch(root, operation, request["path"], context["path"], guard)
                envelope = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                    "operation": operation, "status": "succeeded", "requestId": "fixture",
                    "requestSha256": request["sha256"], "hostContextSha256": context["sha256"], "data": {}}
                invoked = []
                body_opens = []
                body_reads = []
                open_file = Path.open

                def controlled_invoke(binary, project, arguments, *, env=None):
                    self.assertEqual(json.loads(env["BUBO_PERFORMANCE_EXCLUDED_FILES"]), guard.native_files)
                    invoked.append(arguments)
                    if replacement is not None and not substituted:
                        os.replace(root / private["path"], root / replacement)
                    return envelope

                @contextmanager
                def watch_reopen(file, *args, **kwargs):
                    if invoked:
                        body_opens.append(file.name)
                    protected = invoked and substituted and file.name == replacement
                    with open_file(root / private["path"] if protected else file, *args, **kwargs) as stream:
                        held = mock.Mock(wraps=stream)

                        def record_read(*args, **kwargs):
                            if invoked:
                                body_reads.append(file.name)
                            return stream.read(*args, **kwargs)

                        held.read.side_effect = record_read
                        yield held

                with mock.patch.object(sys.modules[__name__], "invoke", side_effect=controlled_invoke), \
                        mock.patch.object(Path, "open", watch_reopen):
                    if replacement is None:
                        self.assertEqual(dispatch_cli(root / "bubo", root, operation, dispatch, guard=guard), envelope)
                        self.assertEqual(body_opens, ["request.json", "context.json"])
                        self.assertEqual(body_reads, body_opens)
                    else:
                        with self.assertRaisesRegex(ValueError, "private provider media"):
                            dispatch_cli(root / "bubo", root, operation, dispatch, guard=guard)
                        self.assertEqual(replacement in body_opens, substituted)
                        self.assertNotIn(replacement, body_reads)
                self.assertEqual(len(invoked), 1)

    def assert_retained_expiry_boundaries(self, root, case, selection, context, target, private):
        target_size = target.stat().st_size
        self.assertGreater(target_size, 1)
        regular_file, read_document = held_file, document

        for boundary in (0, 1, 2):
            with self.subTest(case=case, body_reads_before_expiry=boundary):
                clock = datetime(2098, 1, 1, tzinfo=timezone.utc)
                expired_at = datetime(2099, 1, 1, 0, 0, 1, tzinfo=timezone.utc)
                opened, attempts, positive = [], [], []

                class Clock(datetime):
                    @classmethod
                    def now(cls, tz=None):
                        return clock

                def after_terms(*args, **kwargs):
                    nonlocal clock
                    result = read_document(*args, **kwargs)
                    if args[1] == selection["terms"] and opened == [target] and len(positive) == boundary:
                        clock = expired_at
                    return result

                @contextmanager
                def observe_reads(file, limit, **options):
                    with regular_file(file, limit, **options) as physical:
                        if file in private:
                            opened.append(file)
                        if file != target:
                            yield physical
                            return

                        class ShortPhysical:
                            def read(self, length):
                                attempts.append(physical.tell())
                                result = physical.read(min(length, target_size - 1))
                                if result:
                                    positive.append(len(result))
                                return result

                        yield ShortPhysical()

                with mock.patch.object(sys.modules[__name__], "held_file", side_effect=observe_reads), \
                        mock.patch.object(sys.modules[__name__], "document", side_effect=after_terms), \
                        mock.patch.object(sys.modules[__name__], "datetime", Clock), \
                        self.assertRaisesRegex(ValueError, "authority expired"):
                    provider_inputs(root, case, selection, context["roots"], rehash=True, context=context)
                self.assertEqual(opened, [target])
                self.assertEqual(attempts, [0, target_size - 1][:boundary])
                self.assertEqual(positive, [target_size - 1, 1][:boundary])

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
        self.assertEqual(check_track(track, "capture", clock, [event]), {"left-wink": "801"})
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

    def test_secondary_evidence_checks_named_and_held_provider_media_before_reads(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            safe = root / "observation.json"
            safe.write_bytes(b'{"fixture":true}')
            reference = {"path": safe.name, "sha256": sha256(safe.read_bytes()).hexdigest()}
            clip = {"clip": "Face", "clock": {"rate": 24000, "length": "2"}}
            track = {"path": "track.json", "sha256": "1" * 64}
            package = {"path": "package.json", "sha256": "2" * 64}
            observation = {"schemaVersion": OBSERVED, "track": track, "package": package, **clip,
                           "observer": "Fixture", "events": [{"id": "closure", "tick": "0"}], "artifacts": [reference]}
            expected = [{"id": "closure", "earliestTick": "0", "latestTick": "1"}]
            open_file = Path.open
            for source_name in ("speech.wav", "capture.rgb"):
                with self.subTest(source=source_name):
                    media = root / source_name
                    media.write_bytes(b"Synthetic private media for this fixture")
                    selection = [{"path": source_name, "sha256": sha256(media.read_bytes()).hexdigest()}]
                    guard = private_media_guard(root, selection)
                    self.assertEqual(document(root, reference, guard=guard)[0], {"fixture": True})
                    self.assertEqual(check_visible(root, observation, clip, package, track, expected, selection), ["closure"])
                    alias = root / "physical-alias.json"
                    os.link(media, alias)
                    opened = []

                    def watch_open(file, *args, **kwargs):
                        opened.append(file)
                        return open_file(file, *args, **kwargs)

                    with mock.patch.object(Path, "open", watch_open):
                        with self.assertRaisesRegex(ValueError, "single-link|private provider media"):
                            document(root, dict(reference, path=alias.name), guard=guard)
                    self.assertEqual(opened, [])
                    alias.unlink()
                    descriptor_reads = []

                    @contextmanager
                    def substituted_open(file, *args, **kwargs):
                        with open_file(media if file == safe else file, *args, **kwargs) as descriptor:
                            guarded = mock.Mock(wraps=descriptor)
                            if file == safe:
                                def read_body(*args, **kwargs):
                                    descriptor_reads.append(file)
                                    return descriptor.read(*args, **kwargs)
                                guarded.read.side_effect = read_body
                            yield guarded

                    with mock.patch.object(Path, "open", substituted_open):
                        with self.assertRaisesRegex(ValueError, "private provider media"):
                            document(root, reference, guard=guard)
                        with self.assertRaisesRegex(ValueError, "private provider media"):
                            check_visible(root, observation, clip, package, track, expected, selection)
                    self.assertEqual(descriptor_reads, [])

    def test_speech_preroll_is_valid_but_event_windows_remain_nonnegative(self):
        clock = {"rate": 24000, "length": "24000"}
        event = {"id": "closure", "channel": "lip-seal", "earliestTick": "0", "latestTick": "0",
                 "minimumValue": .8, "maximumValue": 1}
        keys = [{"tick": "-401", "value": .1}, {"tick": "0", "value": .9}, {"tick": "24000", "value": 0}]
        track = {"schemaVersion": "bubo-face-track/v1", "kind": "speech", "clock": clock,
                 "channels": [{"id": "lip-seal", "neutral": 0, "keys": keys}]}
        self.assertEqual(check_track(track, "speech", clock, [event], {0}), {"closure": "0"})
        with self.assertRaisesRegex(ValueError, "canonical bounded"):
            check_track(track, "speech", clock, [dict(event, earliestTick="-401")], {0})
        keys[0]["tick"] = "-720001"
        with self.assertRaisesRegex(ValueError, "invalid timing"):
            check_track(track, "speech", clock, [event], {0})

    def test_bound_callbacks_distinguish_measured_endpoint_from_copied_terminal_pose(self):
        names = bytes((0, 7)) + b"JawOpen"
        frames = b"".join(struct.pack("<qqf", start, end, value)
                          for start, end, value in ((-267, 0, .25), (0, 267, .25), (267, 367, .75)))
        receipt = {"providerRate": 16_000, "frameRate": {"numerator": 60, "denominator": 1},
                   "frameCount": 3, "firstCallback": "-267", "finalCallbackEnd": "367", "unmappedNames": []}
        installation = {"profile": "regression", "samplingRate": 16_000}
        mapping = {"schemaVersion": "bubo-audio2face-map/v1",
                   "bindings": [{"group": "skin", "name": "JawOpen", "channel": "jaw", "neutral": 0}]}
        event = {"id": "closure", "channel": "jaw", "earliestTick": "401", "latestTick": "401",
                 "minimumValue": .7, "maximumValue": .8}
        for length, source_samples in ((550, 367), (401, 268)):
            with self.subTest(length=length):
                clock = {"rate": 24_000, "length": str(length)}
                expected = [{"tick": "-401", "value": .25}, {"tick": "0", "value": .25}, {"tick": "401", "value": .75}]
                if length > 401:
                    expected.append({"tick": str(length), "value": .75})
                track = {"schemaVersion": "bubo-face-track/v1", "kind": "speech", "clock": clock,
                         "channels": [{"id": "jaw", "neutral": 0, "keys": expected}]}
                raw = struct.pack("<8s6i", b"BUBOA2F1", 16_000, 60, 1, source_samples, 1, 3) + names + frames
                measured = callback_ticks(raw, receipt, mapping, track, clock, installation)
                self.assertEqual(measured, {0, 401})
                self.assertEqual(check_track(track, "speech", clock, [event], measured), {"closure": "401"})
                if length > 401:
                    terminal = dict(event, earliestTick="550", latestTick="550")
                    with self.assertRaisesRegex(ValueError, "No actual mapped key satisfies event closure"):
                        check_track(track, "speech", clock, [terminal], measured)
                    expected[-2] = dict(expected[-2], tick="402")
                    with self.assertRaisesRegex(ValueError, "Canonical speech keys differ"):
                        callback_ticks(raw, receipt, mapping, track, clock, installation)
                with self.assertRaisesRegex(ValueError, "intervals have a gap"):
                    changed = bytearray(raw)
                    struct.pack_into("<q", changed, 32 + len(names) + struct.calcsize("<qqf"), 1)
                    callback_ticks(changed, receipt, mapping, track, clock, installation)

    def test_retained_callbacks_must_cover_the_complete_master_and_provider_intervals(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            attempt = root / "attempt"
            attempt.mkdir()
            path = attempt / "result.bin"
            clock = {"rate": 16_000, "length": "1600"}
            mapping = {"schemaVersion": "bubo-audio2face-map/v1",
                       "bindings": [{"group": "skin", "name": "JawOpen", "channel": "jaw", "neutral": 0}]}
            installation = {"profile": "regression", "samplingRate": 48_000}
            starts = list(range(0, 4_800, 800))
            ticks = ("0", "267", "533", "800", "1067", "1333")
            for end, terminal, error in ((4_800, "1600", None), (4_799, "1600", "approved provider sample count"),
                                         (4_500, "1500", "complete approved master interval")):
                with self.subTest(end=end):
                    frames = b"".join(struct.pack("<qqf", start, following, .75)
                                      for start, following in zip(starts, starts[1:] + [end]))
                    raw = struct.pack("<8s6i", b"BUBOA2F1", 48_000, 60, 1, 4_800, 1, len(starts)) + bytes((0, 7)) + b"JawOpen" + frames
                    path.write_bytes(raw)
                    receipt = {"providerRate": 48_000, "frameRate": {"numerator": 60, "denominator": 1},
                               "frameCount": len(starts), "firstCallback": "0", "finalCallbackEnd": str(end), "unmappedNames": [],
                               "callbacks": {"path": "attempt/result.bin", "sha256": sha256(raw).hexdigest()}}
                    track = {"channels": [{"id": "jaw", "neutral": 0,
                                          "keys": [{"tick": tick, "value": .75} for tick in (*ticks, terminal)]}]}
                    retained, _ = read_speech_callbacks(root, "attempt", receipt)
                    if error:
                        with self.assertRaisesRegex(ValueError, error):
                            callback_ticks(retained, receipt, mapping, track, clock, installation)
                    else:
                        self.assertEqual(callback_ticks(retained, receipt, mapping, track, clock, installation), set(map(int, ticks)))

    def test_rounded_preroll_and_padding_are_projected_but_cannot_supply_measured_motion(self):
        clock = {"rate": 24_000, "length": "500"}
        installation = {"profile": "regression", "samplingRate": 96_000}
        mapping = {"schemaVersion": "bubo-audio2face-map/v1",
                   "bindings": [{"group": "skin", "name": "JawOpen", "channel": "jaw", "neutral": 0}]}
        header = struct.pack("<8s6i", b"BUBOA2F1", 96_000, 60, 1, 2_000, 1, 3) + bytes((0, 7)) + b"JawOpen"
        receipt = {"providerRate": 96_000, "frameRate": {"numerator": 60, "denominator": 1},
                   "frameCount": 3, "finalCallbackEnd": "2400", "unmappedNames": []}
        track = {"schemaVersion": "bubo-face-track/v1", "kind": "speech", "clock": clock,
                 "channels": [{"id": "jaw", "neutral": 0, "keys": [
                     {"tick": "0", "value": .875}, {"tick": "200", "value": .5}, {"tick": "500", "value": .875}]}]}
        callback = struct.Struct("<qqf")
        mixed = header + callback.pack(-1, 800, .875) + callback.pack(800, 2_001, .5) + callback.pack(2_001, 2_400, .875)
        measured = callback_ticks(mixed, dict(receipt, firstCallback="-1"), mapping, track, clock, installation)
        self.assertEqual(measured, {200})
        for position in (0, 500):
            with self.subTest(position=position):
                event = {"id": "closure", "channel": "jaw", "earliestTick": str(position), "latestTick": str(position),
                         "minimumValue": .8, "maximumValue": .9}
                with self.assertRaisesRegex(ValueError, "No actual mapped key satisfies event closure"):
                    check_track(track, "speech", clock, [event], measured)
        for first, last, first_weight, last_weight in ((-1, 2_000, .875, 0), (0, 2_000, 0, .875), (0, 2_001, 0, .875)):
            with self.subTest(start=-1 if first_weight else last):
                raw = (header + callback.pack(first, 800, first_weight) + callback.pack(800, last, 0)
                       + callback.pack(last, 2_400, last_weight))
                canonical = {"channels": [{"id": "jaw", "neutral": 0, "keys": [
                    {"tick": "0", "value": first_weight}, {"tick": "200", "value": 0}, {"tick": "500", "value": last_weight}]}]}
                with self.assertRaisesRegex(ValueError, "no measured in-interval motion"):
                    callback_ticks(raw, dict(receipt, firstCallback=str(first)), mapping, canonical, clock, installation)
        for last, expected in ((1_999, {0, 200, 500}), (2_000, {0, 200})):
            with self.subTest(last=last):
                raw = header + callback.pack(0, 800, .875) + callback.pack(800, last, .5) + callback.pack(last, 2_400, .875)
                self.assertEqual(callback_ticks(raw, dict(receipt, firstCallback="0"), mapping, track, clock, installation), expected)

    def test_callback_identity_requires_protected_receipt_and_exact_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            attempt = root / "attempt"
            attempt.mkdir()
            path = attempt / "result.bin"
            payload = b"original callback bytes"
            path.write_bytes(payload)
            ref = {"path": "attempt/result.bin", "sha256": sha256(payload).hexdigest()}
            self.assertEqual(read_speech_callbacks(root, "attempt", {"callbacks": ref}), (payload, ref))
            with self.assertRaisesRegex(ValueError, "callbacks bound by the native speech receipt"):
                read_speech_callbacks(root, "attempt", {})
            with self.assertRaisesRegex(ValueError, "escaped the exact native-owned attempt"):
                read_speech_callbacks(root, "different-attempt", {"callbacks": ref})
            path.write_bytes(b"tampered callback bytes")
            with self.assertRaisesRegex(ValueError, "changed from the exact speech receipt"):
                read_speech_callbacks(root, "attempt", {"callbacks": ref})

    def test_diffusion_callback_requires_an_independently_bounded_cadence_and_identity(self):
        clock = {"rate": 24_000, "length": "2400"}
        installation = {"profile": "diffusion", "samplingRate": 24_000, "identityIndex": 2,
                        "cadence": {"numerator": 60, "denominator": 2}}
        receipt = {"providerRate": 24_000, "identityIndex": 2, "frameRate": {"numerator": 30, "denominator": 1},
                   "frameCount": 3, "firstCallback": "0", "finalCallbackEnd": "2400", "unmappedNames": []}
        mapping = {"schemaVersion": "bubo-audio2face-map/v1", "bindings": [
            {"group": "skin", "name": "Jaw", "channel": "jaw", "neutral": 0}]}
        track = {"channels": [{"id": "jaw", "neutral": 0, "keys": [
            {"tick": str(tick), "value": .5} for tick in range(0, 2401, 800)]}]}
        raw = (struct.pack("<8s6i", b"BUBOA2F1", 24_000, 30, 1, 2400, 1, 3) + b"\0\x03Jaw"
               + b"".join(struct.pack("<qqf", start, start + 800, .5) for start in range(0, 2400, 800)))
        self.assertEqual(callback_ticks(raw, receipt, mapping, track, clock, installation), {0, 800, 1600})
        for cadence in (None, {"numerator": 0, "denominator": 0}, {"numerator": 30_060, "denominator": 1002},
                        {"numerator": 61, "denominator": 1}, {"numerator": 1, "denominator": 2},
                        {"numerator": 30.0, "denominator": 1}, {"numerator": 30, "denominator": True}):
            with self.subTest(cadence=cadence), self.assertRaisesRegex(ValueError, "installed Audio2Face cadence"):
                callback_ticks(raw, receipt, mapping, track, clock, dict(installation, cadence=cadence))
        for identity in (-1, 3, True, 2.0):
            with self.subTest(identity=identity), self.assertRaisesRegex(ValueError, "installed identity"):
                callback_ticks(raw, dict(receipt, identityIndex=identity), mapping, track, clock,
                               dict(installation, identityIndex=identity))
        with self.assertRaisesRegex(ValueError, "same recorded identity"):
            callback_ticks(raw, dict(receipt, identityIndex=1), mapping, track, clock, installation)
        with self.assertRaisesRegex(ValueError, "Regression cannot select"):
            callback_ticks(raw, receipt, mapping, track, clock, dict(installation, profile="regression"))

    def test_raw_callback_coverage_requires_provider_sample_zero(self):
        clock = {"rate": 24_000, "length": "2400"}
        installation = {"profile": "regression", "samplingRate": 48_000}
        mapping = {"schemaVersion": "bubo-audio2face-map/v1", "bindings": [
            {"group": "skin", "name": "Jaw", "channel": "jaw", "neutral": 0}]}

        for first in (0, 1, 800):
            with self.subTest(first_provider_sample=first):
                starts = [first, *range(800 if first < 800 else 1600, 4800, 800)]
                ends = starts[1:] + [4800]
                expected = [{"tick": str((position + 1) // 2), "value": .875} for position in starts]
                expected.append({"tick": "2400", "value": .875})
                track = {"channels": [{"id": "jaw", "neutral": 0, "keys": expected}]}
                raw = (struct.pack("<8s6i", b"BUBOA2F1", 48_000, 60, 1, 4800, 1, len(starts))
                       + b"\0\x03Jaw" + b"".join(struct.pack("<qqf", start, end, .875) for start, end in zip(starts, ends)))
                receipt = {"providerRate": 48_000, "frameRate": {"numerator": 60, "denominator": 1},
                           "frameCount": len(starts), "firstCallback": str(first), "finalCallbackEnd": "4800", "unmappedNames": []}
                if first == 0:
                    self.assertEqual(callback_ticks(raw, receipt, mapping, track, clock, installation), {0, 400, 800, 1200, 1600, 2000})
                else:
                    with self.assertRaisesRegex(ValueError, "cover provider sample zero"):
                        callback_ticks(raw, receipt, mapping, track, clock, installation)

    def test_retained_provider_inputs_are_rehashed_before_accepting_evidence(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def put(name, payload):
                raw = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
                file = root / name
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(raw)
                return {"path": name, "sha256": sha256(raw).hexdigest()}

            roots = {"tools": ["tools"], "state": "state", "staging": "stage", "mediaState": "media"}
            installation = {"toolRoot": "tools/provider", "files": [put("tools/provider/model.bin", b"model"),
                            put("tools/provider/runtime/worker.bin", b"worker")]}
            choice = {key: put(key + ".json", {"fixture": key}) for key in ("terms", "authorization", "map")}
            choice.update(installation=put("installation.json", installation), wav=put("take.wav", b"fixture WAV"))
            inputs, recheck = provider_inputs(root, "speech", choice, roots, rehash=True)
            self.assertEqual(inputs, (installation, choice))
            recheck()
            for name in ("terms.json", "authorization.json", "tools/provider/model.bin",
                         "tools/provider/runtime/worker.bin", "take.wav", "map.json"):
                with self.subTest(name=name):
                    original = (root / name).read_bytes()
                    (root / name).write_bytes(b"x" + original[1:])
                    with self.assertRaisesRegex(ValueError, "Retained provider input failed verification: " + re.escape(name)):
                        provider_inputs(root, "speech", choice, roots, rehash=True)
                    (root / name).write_bytes(original)
            choice["source"] = put("capture.json", {"capture": {
                name: put(name + ".bin", name.encode()) for name in ("original", "rgb", "timeline")}})
            installation["files"].append(put("tools/provider/runtime/__init__.py", b""))
            choice["installation"] = put("installation.json", installation)
            provider_inputs(root, "capture", choice, roots, rehash=True)
            (root / "rgb.bin").write_bytes(b"altered")
            with self.assertRaisesRegex(ValueError, "Retained provider input failed verification: rgb.bin"):
                provider_inputs(root, "capture", choice, roots, rehash=True)

    def test_retained_metadata_reopens_reject_substituted_provider_descriptors(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()

            def put(name, payload):
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                raw = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
                path.write_bytes(raw)
                return {"path": name, "sha256": sha256(raw).hexdigest()}

            roots = {"tools": ["tools"], "state": "state", "staging": "stage", "mediaState": "media"}
            installation = put("installation.json", {"toolRoot": "tools/provider", "modelId": "fixture", "files": [
                put("tools/provider/model.bin", b"Synthetic model")]})
            choice = {key: put(key + ".json", {"fixture": key}) for key in ("terms", "authorization", "map")}
            choice.update(installation=installation, wav=put("take.wav", b"Synthetic recorded source bytes only"))
            capture_media = {key: put(key + ".bin", ("Synthetic capture source " + key).encode())
                             for key in ("original", "rgb", "timeline")}
            choice["source"] = put("capture.json", {"capture": {**capture_media, "performer": "fixture"}})
            open_file = Path.open
            for case, metadata, media in (("speech", installation, choice["wav"]),
                                         *(("capture", installation, ref) for ref in capture_media.values()),
                                         *(("capture", choice["source"], ref) for ref in capture_media.values())):
                with self.subTest(case=case, metadata=metadata["path"], protected=media["path"]):
                    options = {}
                    selected = choice
                    if case == "capture":
                        selected = {**choice, "backend": "gnm-prediction"}
                        selected["authorization"] = put("capture-grant.json", {
                            "schemaVersion": "bubo-gnm-source-authorization/v1", "task": "fixture", "purpose": WORKFLOW,
                            "scope": "gnm-capture", "source": selected["source"], "original": capture_media["original"],
                            "performer": "fixture", "authorized": True, "expiresAt": "2099-01-01T00:00:00Z"})
                        selected["terms"] = put("capture-terms.json", {
                            "schemaVersion": "bubo-gnm-terms/v1", "task": "fixture", "purpose": "local-gnm-inference",
                            "backend": "gnm-prediction", "installation": installation, "modelId": "fixture",
                            "sharedState": roots["mediaState"], "maximumAttempts": 1, "authorized": True,
                            "expiresAt": "2099-01-01T00:00:00Z"})
                        options["context"] = {"task": "fixture", "roots": roots, "references": [
                            *(dict(ref, kind="input") for ref in (installation, selected["source"], *capture_media.values())),
                            dict(selected["authorization"], kind="consent"), dict(selected["terms"], kind="rights")]}
                    _, recheck = provider_inputs(root, case, selected, roots, rehash=True, **options)
                    substituted = []
                    reads = []
                    active = False

                    @contextmanager
                    def observe_open(file, *args, **kwargs):
                        substitute = file == root / metadata["path"] and active
                        if substitute:
                            substituted.append(file)
                        with open_file(root / media["path"] if substitute else file, *args, **kwargs) as stream:
                            descriptor = mock.Mock(wraps=stream)
                            if file == root / metadata["path"]:
                                def observe_read(*args, **kwargs):
                                    reads.append(substitute)
                                    return stream.read(*args, **kwargs)
                                descriptor.read.side_effect = observe_read
                            yield descriptor

                    with mock.patch.object(Path, "open", observe_open):
                        recheck()
                        self.assertEqual(reads, [False])
                        active = True
                        with self.assertRaisesRegex(ValueError, "private provider media"):
                            recheck()
                        self.assertEqual(substituted, [root / metadata["path"]])
                        self.assertEqual(reads, [False], "The substituted descriptor must receive zero body reads.")

    def test_retained_report_rejects_an_unlisted_provider_dependency(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()

            def put(name, value):
                data = value if isinstance(value, bytes) else json.dumps(value).encode()
                file = root / name
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(data)
                return {"path": name, "sha256": sha256(data).hexdigest()}

            tool = "tools/selected"
            dependency = put(tool + "/native/inventoried.bin", b"fixture dependency")
            installation = {"toolRoot": tool, "files": [dependency], "modelId": "fixture-provider",
                            "model": dependency, "sdkRevision": "a" * 40, "profile": "regression", "samplingRate": 48_000}
            roots = {"tools": ["tools"], "state": "state", "staging": "stage", "mediaState": "media"}
            selection = {key: put(key + ".json", {"fixture": key}) for key in ("terms", "authorization", "map")}
            selection.update(installation=put("installation.json", installation), wav=put("take.wav", b"fixture WAV"),
                             clock={"rate": 24_000, "length": "100"}, playableStart="0", playableEnd="100",
                             map=put("map.json", {"schemaVersion": "bubo-audio2face-map/v1", "bindings": [
                                 {"group": "skin", "name": "Jaw", "channel": "jaw", "neutral": 0}]}))
            grant = {"schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture", "purpose": WORKFLOW,
                     "scope": "speech-analysis", "source": selection["wav"], "authorized": True, "expiresAt": "2099-01-01T00:00:00Z"}
            terms = {"schemaVersion": "bubo-audio2face-terms/v1", "task": "fixture", "purpose": "local-audio2face-inference",
                     "installation": selection["installation"], "modelId": installation["modelId"], "maximumAttempts": 1,
                     "authorized": True, "expiresAt": "2100-01-01T00:00:00Z"}
            selection.update(authorization=put("authorization.json", grant), terms=put("terms.json", terms))
            media = put("MEDIA.md", b"Synthetic LOCAL media policy")
            style = put("STYLE.md", b"Synthetic scoped art policy")
            request = put("request.json", {"schemaVersion": "bubo-performance-request/v1", "requestId": "retained-fixture",
                                           "operation": "speech", "speech": selection})
            context = put("context.json", {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                                           "task": "fixture", "roots": roots, "policy": {"pipeline": "LOCAL", "media": media},
                                           "references": [dict(request, kind="input"), dict(media, kind="policy"), dict(style, kind="policy"),
                *(dict(selection[name], kind="input") for name in ("installation", "map", "wav")),
                *(dict(selection[name], kind="rights") for name in ("authorization", "terms"))]})
            visible_events = [{"id": "closure" if index == 0 else f"closure-{index}", "earliestTick": "0", "latestTick": "10"}
                              for index in range(20)]
            expectations = put("expectations.json", {"schemaVersion": EXPECTED, "case": "speech", "request": request,
                              "events": [{"id": "closure", "channel": "jaw", "earliestTick": "0", "latestTick": "10",
                                          "minimumValue": .5, "maximumValue": 1}],
                              "visibleEvents": visible_events})
            revision, catalogue, build = "a" * 40, "b" * 64, "c" * 64
            attempt_id = "a" * 32
            attempt = roots["state"] + "/audio2face/attempts/" + attempt_id
            claim_path = roots["mediaState"] + "/model-to-performance/audio2face/" + selection["wav"]["sha256"] + "/claim-" + attempt_id + ".json"
            claim = put(claim_path, {"attempt": attempt, "requestId": "retained-fixture", "runtimeBuildSha256": build,
                "task": "fixture", "installation": selection["installation"], "terms": selection["terms"], "wav": selection["wav"]})
            track = put(attempt + "/speech-track.json", {"schemaVersion": "bubo-face-track/v1", "kind": "speech",
                "clock": selection["clock"], "channels": [{"id": "jaw", "neutral": 0, "keys": [
                    {"tick": "0", "value": .875}, {"tick": "100", "value": .875}]}]})
            callbacks = put(attempt + "/result.bin", struct.pack("<8s6i", b"BUBOA2F1", 48_000, 60, 1, 200, 1, 1)
                + b"\0\x03Jaw" + struct.pack("<qqf", 0, 200, .875))
            evidence = put(attempt + "/receipt.json", {"schemaVersion": "bubo-performance-speech/v1",
                "backend": CASES["speech"][0], "runtimeBuildSha256": build, "track": track, "original": selection["wav"],
                "model": installation["model"], "sdkRevision": installation["sdkRevision"], "filterDelay": "0", "claim": claim,
                "resampler": "centered-hann-sinc-v1", "timingQualification": "needs-reviewed-visible-event-measurement",
                "callbacks": callbacks, "providerRate": 48_000, "frameRate": {"numerator": 60, "denominator": 1},
                "frameCount": 1, "firstCallback": "0", "finalCallbackEnd": "200", "unmappedNames": [],
                **{key: selection[key] for key in ("clock", "installation", "authorization", "terms", "map", "playableStart", "playableEnd")}})
            envelope = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                        "status": "succeeded", "operation": "speech", "requestId": "retained-fixture",
                        "requestSha256": request["sha256"], "hostContextSha256": context["sha256"],
                        "data": {"operation": "speech", "stage": "inferred-track", "qualified": False,
                                 "track": track, "evidence": evidence}}
            retained = put("retained.json", {"schemaVersion": REPORT, "case": "speech", "revision": revision,
                           "catalogueSha256": catalogue, "runtimeBuildSha256": build, "expectations": expectations,
                           "native": {"status": "executed", "envelope": envelope, "claim": claim}})
            binary = root / put("bundle/" + ("bubo.exe" if os.name == "nt" else "bubo"), b"fixture only")["path"]
            build_receipt = put("bundle/build-info.json", {"fixture": True})
            caps = {"performance": {"schemaVersions": {"request": "bubo-performance-request/v1"},
                                   "backends": [{"operation": "speech", "id": CASES["speech"][0]}]}}
            argv = ["fixture", "--case", "speech", "--disposable-fixture", "--root", str(root), "--bubo", str(binary),
                    "--revision", revision, "--catalogue", catalogue, "--build-receipt-sha256", build_receipt["sha256"],
                    "--request", request["path"], "--context", context["path"], "--expectations", expectations["path"],
                    "--retained-report", retained["path"], "--retained-report-sha256", retained["sha256"]]
            # Isolate machine and build admission. Consume the real retained
            # report, physical files and synthetic callback packet.
            with mock.patch.object(sys, "argv", argv), mock.patch.object(platform, "machine", return_value="x86_64"), \
                    mock.patch.object(sys.modules[__name__], "check_runtime", return_value=(binary, caps, build)), \
                    mock.patch.object(sys.modules[__name__], "check_provider", wraps=check_provider) as consumer, \
                    mock.patch.object(sys.modules[__name__], "dispatch_cli", side_effect=AssertionError("retained checks cannot launch a worker")):
                options = arguments()
                report = {}
                qualify(options, report)
                self.assertEqual(report["native"]["status"], "retained-evidence-checked")
                self.assertEqual(report["native"]["trackEventTicks"], {"closure": "0"})
                self.assert_private_qualification_documents_unread(root, options, (selection["wav"],))
                self.assertEqual(consumer.call_count, 1)
                self.assertEqual(consumer.call_args.args[-2], (installation, selection))
                wav_path = root / selection["wav"]["path"]
                open_file = Path.open
                def no_audio_open(file, *args, **kwargs):
                    self.assertNotEqual(file, wav_path, "A missing or foreign claim must not open private speech audio.")
                    return open_file(file, *args, **kwargs)

                original_claim = (root / claim_path).read_bytes()
                (root / claim_path).unlink()
                with mock.patch.object(Path, "open", no_audio_open), self.assertRaisesRegex(NotRun, "claim-"):
                    qualify(options, {})
                foreign_claim = json.loads(original_claim)
                foreign_claim["task"] = "other-task"
                changed_claim = put(claim_path, foreign_claim)
                result = json.loads((root / retained["path"]).read_bytes())
                result["native"]["claim"] = changed_claim
                mismatched = put("mismatched-claim-report.json", result)
                altered_options = argparse.Namespace(**dict(vars(options), retained_report=mismatched["path"],
                                                            retained_report_sha256=mismatched["sha256"]))
                with mock.patch.object(Path, "open", no_audio_open), self.assertRaisesRegex(ValueError, "never reserved"):
                    qualify(altered_options, {})
                (root / claim_path).write_bytes(original_claim)
                self.assertEqual(consumer.call_count, 1)
                rogue = tool + "/native/unlisted-dependency.dll"
                put(rogue, b"not declared in the retained installation")
                with self.assertRaisesRegex(ValueError, "Unexpected entry in the retained provider inventory: " + rogue):
                    qualify(options, {})
                self.assertEqual(consumer.call_count, 1)
                (root / rogue).unlink()

                physical_inventory = tool_inventory
                for ref in (selection["installation"], media, style, expectations):
                    with self.subTest(changed_during_first_inventory=ref["path"]):
                        victim = root / ref["path"]
                        former = victim.read_bytes()
                        scanned = []

                        def mutate_initial_inventory(*args):
                            physical_scan = physical_inventory(*args)

                            def scan():
                                checked = physical_scan()
                                if not scanned:
                                    victim.write_bytes(former + b" ")
                                scanned.append(victim)
                                return checked

                            return scan

                        try:
                            denied = {}
                            with mock.patch.object(Path, "open", no_audio_open), \
                                    mock.patch.object(sys.modules[__name__], "tool_inventory", side_effect=mutate_initial_inventory), \
                                    self.assertRaisesRegex(ValueError, "digest differs|Retained provider reference changed"):
                                qualify(options, denied)
                            self.assertEqual(scanned, [victim])
                            self.assertNotIn("native", denied)
                        finally:
                            victim.write_bytes(former)

                read_packet = read_speech_callbacks
                for changed in ("installation", "authorization", "inventory", "wav", "track", "receipt", "callbacks", "media-policy", "dependency"):
                    with self.subTest(changed_during_evidence=changed):
                        refs = {**selection, "inventory": {"path": rogue}, "track": track, "receipt": evidence,
                                "callbacks": callbacks, "media-policy": media, "dependency": dependency}
                        victim = root / refs[changed]["path"]
                        former = victim.read_bytes() if victim.exists() else None
                        times = victim.stat() if former else None
                        consumed = []

                        def mutate_after_packet(*args):
                            packet = read_packet(*args)
                            consumed.append(packet[1])
                            if former:
                                victim.write_bytes(bytes([former[0] ^ 1]) + former[1:])
                                os.utime(victim, ns=(times.st_atime_ns, times.st_mtime_ns))
                                self.assertEqual(victim.stat().st_mtime_ns, times.st_mtime_ns)
                            else:
                                victim.write_bytes(b"Undeclared dependency")
                            return packet

                        denied = {}
                        expected = ("Unexpected entry|digest differs|JSON artifact identity changed|retained provider inventory changed|"
                                    "Retained provider (input failed verification|reference changed|output changed)")
                        try:
                            with mock.patch.object(sys.modules[__name__], "read_speech_callbacks", side_effect=mutate_after_packet), \
                                    self.assertRaisesRegex(ValueError, expected):
                                qualify(options, denied)
                            self.assertEqual(consumed, [callbacks])
                            self.assertNotIn("native", denied)
                        finally:
                            if former is None:
                                victim.unlink()
                            else:
                                victim.write_bytes(former)

                for changed in ("installation", "authorization", "wav", "map", "claim", "media-policy", "dependency", "track", "receipt", "callbacks", "directory"):
                    with self.subTest(changed_during_closing_inventory=changed):
                        refs = {**selection, "claim": claim, "media-policy": media, "dependency": dependency,
                                "track": track, "receipt": evidence, "callbacks": callbacks, "directory": {"path": tool + "/native"}}
                        victim = root / refs[changed]["path"]
                        former = None if changed == "directory" else victim.read_bytes()
                        times = victim.stat()
                        consumed = []
                        changed_after_scan = []

                        def observe_packet(*args):
                            packet = read_packet(*args)
                            consumed.append(packet[1])
                            return packet

                        def observe_inventory(*args):
                            physical_scan = physical_inventory(*args)

                            def scan():
                                checked = physical_scan()
                                if consumed and not changed_after_scan:
                                    if former is None:
                                        (root / rogue).write_bytes(b"Introduced after enumerating its directory")
                                    else:
                                        victim.write_bytes(bytes([former[0] ^ 1]) + former[1:])
                                    os.utime(victim, ns=(times.st_atime_ns, times.st_mtime_ns))
                                    self.assertEqual(victim.stat().st_mtime_ns, times.st_mtime_ns)
                                    changed_after_scan.append(victim)
                                return checked

                            return scan

                        denied = {}
                        try:
                            with mock.patch.object(sys.modules[__name__], "read_speech_callbacks", side_effect=observe_packet), \
                                    mock.patch.object(sys.modules[__name__], "tool_inventory", side_effect=observe_inventory), \
                                    self.assertRaisesRegex(ValueError, "Retained provider (reference|output) changed during qualification"):
                                qualify(options, denied)
                            self.assertEqual(consumed, [callbacks])
                            self.assertEqual(changed_after_scan, [victim])
                            self.assertNotIn("native", denied)
                        finally:
                            if former is None:
                                (root / rogue).unlink()
                            else:
                                victim.write_bytes(former)

                recipe = put("baked/recipe.json", {"sources": [{"track": track}]})
                manifest = put("baked/manifest.json", {"recipe": recipe, "runtimeBuildSha256": build})
                gltf = b'{"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[]}]}'
                gltf += b" " * (-len(gltf) % 4)
                visual = struct.pack("<4sII I4s", b"glTF", 2, len(gltf) + 20, len(gltf), b"JSON") + gltf
                authored_glb = put("baked/authoring/performance.glb", visual)
                authored_bindings = put("baked/authoring/bindings.json", {"fixture": "actual exact package bytes"})
                package_glb = put("baked/portable/performance.glb", (root / authored_glb["path"]).read_bytes())
                package_bindings = put("baked/portable/bindings.json", (root / authored_bindings["path"]).read_bytes())
                verification = put("baked/verification.json", {"schemaVersion": "bubo-performance-blender-verification/v1",
                    "freshImport": True, "glb": authored_glb, "bindings": authored_bindings})
                package = put("baked/portable/package.json", {"schemaVersion": "hephaera-performance-package/v1",
                    "clip": "PerformanceFace", "clock": selection["clock"],
                    "glb": dict(package_glb, path="performance.glb", bytes=len(visual)),
                    "bindings": dict(package_bindings, path="bindings.json", bytes=(root / package_bindings["path"]).stat().st_size)})
                curves = put("baked/composition/curves.json", {"fixture": "synthetic curves"})
                persisted_mix = put("baked/composition/receipt.json", {"schemaVersion": "bubo-performance-composition/v1",
                    "manifest": manifest, "curves": curves})
                bake = put("baked/bake-receipt.json", {"manifest": manifest, "verification": verification, "package": package,
                    "curves": curves, "authoredGlb": authored_glb, "authoredBindings": authored_bindings,
                    **self.baked_rig_fixture(put, manifest)})
                package_request = put("package-request.json", {"schemaVersion": "bubo-performance-request/v1",
                    "requestId": "verify-fixture", "operation": "verify-package", "manifest": manifest, "bakeReceipt": bake})
                package_context = put("package-context.json", {"schemaVersion": "bubo-host-context/v1",
                    "projectRoot": str(root), "references": [dict(ref, kind="input") for ref in (package_request, manifest, bake)]})
                verified_data = {"stage": "baked", "valid": True, "manifest": manifest, "bakeReceipt": bake,
                                 "verification": verification, "package": package}
                package_argv = argv + ["--package-request", package_request["path"], "--package-context", package_context["path"]]
                package_reader = check_package
                for changed in (None, selection["wav"], callbacks, track, package_glb):
                    with self.subTest(changed_during_package_handoff=changed):
                        victim = root / changed["path"] if changed else None
                        former = victim.read_bytes() if victim else None
                        handed_off = []
                        closed_on = []

                        def handoff(_root, _data, _dispatch, exact_track, _build, **read_options):
                            self.assertEqual(exact_track, track)
                            if handed_off:
                                return package_reader(_root, _data, _dispatch, exact_track, _build, **read_options)
                            if changed == package_glb:
                                victim.write_bytes(former + b" ")
                            handed_off.append(exact_track)
                            accepted_package = package_reader(_root, _data, _dispatch, exact_track, _build, **read_options)
                            if victim and changed != package_glb:
                                victim.write_bytes(former + b" ")
                            return accepted_package

                        def watch_late_reads(file, *args, **kwargs):
                            if handed_off and victim and file == wav_path and "r" in kwargs.get("mode", args[0] if args else "r"):
                                closed_on.append(file)
                            return open_file(file, *args, **kwargs)

                        output = io.StringIO()
                        try:
                            with mock.patch.object(sys, "argv", package_argv), redirect_stdout(output), \
                                    mock.patch.object(Path, "open", watch_late_reads), \
                                    mock.patch.object(sys.modules[__name__], "dispatch_cli", return_value={"data": verified_data}), \
                                    mock.patch.object(sys.modules[__name__], "check_package", side_effect=handoff):
                                self.assertEqual(main(), int(victim is not None))
                            final = json.loads(output.getvalue())
                            self.assertEqual(handed_off, [track])
                            self.assertEqual(closed_on, [])
                            native_invalid = victim is not None and changed != package_glb
                            self.assertEqual(final["native"]["status"], "failed" if native_invalid else "retained-evidence-checked")
                            if native_invalid:
                                self.assertEqual(final["native"], {"status": "failed"})
                            self.assertEqual(final["package"]["status"], "not-run" if victim else "verified")
                        finally:
                            if victim:
                                victim.write_bytes(former)

                probes = put("contact-probes.json", {"schemaVersion": "bubo-performance-contact-probes/v1"})
                contact_report = put("contact-report.json", {"schemaVersion": "bubo-performance-contact-qa/v1"})
                annotations = put("timing-annotations.json", {"events": visible_events})
                timing_req = put("timing-request.json", {"schemaVersion": "bubo-performance-request/v1",
                    "requestId": "time-fixture", "operation": "contact-timing", "manifest": manifest, "bakeReceipt": bake,
                    "contactTiming": {"probes": probes, "report": contact_report, "annotations": annotations}})
                timing_ctx = put("timing-context.json", {"schemaVersion": "bubo-host-context/v1",
                    "projectRoot": str(root), "references": [dict(ref, kind="input") for ref in (timing_req, probes, contact_report, annotations)]})
                timing_counts = {"passed": True, "matchedEvents": len(visible_events), "missedEvents": 0, "ambiguousEvents": 0}
                timing_receipt = put("timing-receipt.json", {"schemaVersion": "bubo-performance-contact-timing/v1",
                    "package": package, "clock": selection["clock"], "clip": "PerformanceFace", "probes": probes,
                    "annotations": annotations, "contactReport": contact_report,
                    "metrics": {**timing_counts, "annotatedEvents": len(visible_events), "medianAbsoluteError": {"maximumMilliseconds": 1},
                        "p95AbsoluteError": {"maximumMilliseconds": 2}, "events": [dict(event, bracket={"fixture": True}) for event in visible_events]}})
                timing_data = {**timing_counts, "stage": "contact-timing-scored", "package": package, "manifest": manifest,
                               "bakeReceipt": bake, "evidence": timing_receipt}
                render = put("observed-frame.bin", b"Synthetic frame evidence")
                observation = {"schemaVersion": OBSERVED, "package": package, "track": track, "clip": "PerformanceFace",
                    "clock": selection["clock"], "observer": "Synthetic observation",
                    "events": [{"id": event["id"], "tick": "0"} for event in visible_events]}
                for change in ("unrelated timing failure", "fresh unrelated timing failure", "changed GLB", "changed visual artifact", "private artifact",
                               "private observation document", "fresh claim", "claim changed before observation", "closing GLB", "closing visual artifact",
                               "closing extra member", "closing visual after timing failure", "timing passed", "closing contact report",
                               "closing probes", "closing observations document", "closing authored GLB",
                               "closing authored bindings", "closing authored GLB after timing failure",
                               "closing authored bindings after timing failure", "closing composition curves",
                               "closing composition receipt", "closing composition inventory",
                               "closing composition curves after timing failure", "closing composition receipt after timing failure",
                               "closing composition inventory after timing failure"):
                    with self.subTest(later_stage=change):
                        observed = (selection["wav"] if change == "private observation document" else
                            put("observed.json", dict(observation, artifacts=[selection["wav"] if change == "private artifact" else render])))
                        closing_change = change.startswith("closing ")
                        timing_passes = change in ("timing passed", "closing contact report", "closing probes", "closing observations document")
                        check_timing = not closing_change or change.endswith("after timing failure") or timing_passes
                        timing_argv = package_argv + ["--observations", observed["path"], "--observations-sha256", observed["sha256"]]
                        if check_timing:
                            timing_argv += ["--timing-request", timing_req["path"], "--timing-context", timing_ctx["path"]]
                        fresh = change in ("fresh unrelated timing failure", "fresh claim", "claim changed before observation")
                        if fresh:
                            retained_flag = timing_argv.index("--retained-report")
                            timing_argv = timing_argv[:retained_flag] + timing_argv[retained_flag + 4:]
                        changed = {"changed GLB": package_glb, "changed visual artifact": render, "fresh claim": claim,
                                   "claim changed before observation": claim,
                                   "closing GLB": package_glb, "closing visual artifact": render,
                                   "closing visual after timing failure": render, "closing contact report": contact_report,
                                   "closing probes": probes, "closing observations document": observed,
                                   "closing authored GLB": authored_glb, "closing authored bindings": authored_bindings,
                                   "closing authored GLB after timing failure": authored_glb,
                                   "closing authored bindings after timing failure": authored_bindings,
                                   "closing composition curves": curves, "closing composition receipt": persisted_mix,
                                   "closing composition curves after timing failure": curves,
                                   "closing composition receipt after timing failure": persisted_mix}.get(change)
                        changed_path = (root / changed["path"] if changed else
                                        root / "baked/composition/added.json" if change.startswith("closing composition inventory") else
                                        root / "baked/portable/added.bin" if change == "closing extra member" else None)
                        original = changed_path.read_bytes() if changed_path and changed_path.exists() else None
                        launched = []
                        late_reads = []
                        closing_mutations = []
                        observed_stamp = path_stamp
                        provider_evidence = root / envelope["data"]["evidence"]["path"]

                        def mutate_during_close(file, *args, **kwargs):
                            result = observed_stamp(file, *args, **kwargs)
                            terminal_operation = "contact-timing" if check_timing else "verify-package"
                            if closing_change and terminal_operation in launched and file == provider_evidence and not closing_mutations:
                                changed_path.write_bytes((original or b"") + b"Changed during closing provider scan.")
                                closing_mutations.append(changed_path)
                            return result

                        def fixture_dispatch(_binary, _root, operation, _prepared, **_guards):
                            launched.append(operation)
                            if operation == "speech":
                                if change == "claim changed before observation":
                                    changed_path.write_bytes(original + b" ")
                                return envelope
                            if operation == "verify-package":
                                if change == "fresh claim":
                                    changed_path.write_bytes(original + b" ")
                                return {"data": verified_data}
                            if changed_path and not closing_change and change != "fresh claim":
                                changed_path.write_bytes(original + b" ")
                            if timing_passes:
                                return {"data": timing_data}
                            raise ValueError("Synthetic timing evidence rejected")

                        def watch_secondary_media(file, *args, **kwargs):
                            if "verify-package" in launched and file == wav_path and "r" in kwargs.get("mode", args[0] if args else "r"):
                                late_reads.append(file)
                            return open_file(file, *args, **kwargs)

                        output = io.StringIO()
                        try:
                            with mock.patch.object(sys, "argv", timing_argv), redirect_stdout(output), \
                                    mock.patch.object(Path, "open", watch_secondary_media), \
                                    mock.patch.object(sys.modules[__name__], "path_stamp", side_effect=mutate_during_close), \
                                    mock.patch.object(sys.modules[__name__], "dispatch_cli", side_effect=fixture_dispatch):
                                self.assertEqual(main(), 0 if change == "timing passed" else 1)
                            final = json.loads(output.getvalue())
                            self.assertEqual(late_reads, [])
                            native_ok = change not in ("fresh claim", "claim changed before observation")
                            self.assertEqual(final["native"]["status"], ("executed" if fresh else "retained-evidence-checked")
                                             if native_ok else "failed")
                            package_ok = native_ok and not change.startswith(("closing authored ", "closing composition ")) and change not in (
                                "changed GLB", "closing GLB", "closing extra member")
                            self.assertEqual(final["package"]["status"], "verified" if package_ok else "not-run")
                            visible_ok = (change in ("unrelated timing failure", "fresh unrelated timing failure")
                                          or timing_passes and change != "closing observations document")
                            self.assertEqual(final["visible"]["status"], "supplied-evidence-checked" if visible_ok else "not-run")
                            contact_ok = timing_passes and change not in ("closing contact report", "closing probes")
                            self.assertEqual(final["contactTiming"]["status"], "measured" if contact_ok else "not-run")
                            self.assertEqual("verify-package" in launched, change != "claim changed before observation")
                            self.assertEqual("contact-timing" in launched, check_timing and not change.startswith("private")
                                             and change != "claim changed before observation")
                            self.assertEqual("speech" in launched, fresh)
                            self.assertEqual(closing_mutations, [changed_path] if closing_change else [])
                        finally:
                            if changed_path and original is not None:
                                changed_path.write_bytes(original)
                            elif changed_path:
                                changed_path.unlink(missing_ok=True)

            empty = root / tool / "unlisted-empty-directory"
            empty.mkdir()
            with self.assertRaisesRegex(ValueError, "Unexpected entry in the retained provider inventory: .*unlisted-empty-directory"):
                provider_inputs(root, "speech", selection, roots, rehash=True)
            empty.rmdir()
            alias = root / "out-of-store-alias.bin"
            os.link(root / dependency["path"], alias)
            with self.assertRaisesRegex(ValueError, "lacks a single physical identity"):
                provider_inputs(root, "speech", selection, roots, rehash=True)
            alias.unlink()

            original_hash = hash_file

            def grow_tool_store(path, *args, **kwargs):
                size = original_hash(path, *args, **kwargs)
                if path == root / dependency["path"]:
                    put(rogue, b"added while verifying the retained dependency")
                return size

            with mock.patch.object(sys.modules[__name__], "hash_file", side_effect=grow_tool_store), \
                    mock.patch.object(Path, "open", no_audio_open):
                with self.assertRaisesRegex(ValueError, "Unexpected entry in the retained provider inventory: " + rogue):
                    provider_inputs(root, "speech", selection, roots, rehash=True)
            (root / rogue).unlink()
            for field, overlapping in (("state", tool), ("staging", "tools"), ("mediaState", tool + "/writable")):
                with self.subTest(field=field), self.assertRaisesRegex(ValueError, "separate from task, staging and media state"):
                    provider_inputs(root, "speech", selection, dict(roots, **{field: overlapping}), rehash=True)
            with self.assertRaisesRegex(ValueError, "exact declared host tool store"):
                provider_inputs(root, "speech", selection, dict(roots, tools=["another-toolstore"]), rehash=True)
            protected = root / selection["wav"]["path"]
            original_open = Path.open
            def watch_open(file, *args, **kwargs):
                if file == protected:
                    self.fail("Retained qualification opened the WAV after authority was denied.")
                return original_open(file, *args, **kwargs)

            for change, denial in (({"scope": "speech-animation"}, "purpose, scope or input"),
                                   ({"expiresAt": "2001-01-01T00:00:00Z"}, "authority expired"),
                                   ({"task": "other-task"}, "exact task"), ({"authorized": False}, "be authorized"),
                                   ({"source": dependency}, "purpose, scope or input")):
                with self.subTest(change=change), mock.patch.object(Path, "open", watch_open):
                    replacement = put("other-authorization.json", dict(grant, **change))
                    inputs = dict(selection, authorization=replacement)
                    protected_context = {"task": "fixture", "roots": roots, "references": [dict(replacement, kind="rights"),
                        dict(selection["terms"], kind="rights"), dict(selection["wav"], kind="input"), dict(selection["map"], kind="input"),
                        dict(selection["installation"], kind="input")]}
                    with self.assertRaisesRegex(ValueError, denial):
                        provider_inputs(root, "speech", inputs, roots, rehash=True, context=protected_context)
            expired_terms = put("expired-terms.json", dict(terms, expiresAt="2001-01-01T00:00:00Z"))
            protected_context["references"][:2] = [dict(selection["authorization"], kind="rights"), dict(expired_terms, kind="rights")]
            with mock.patch.object(Path, "open", watch_open), self.assertRaisesRegex(ValueError, "authority expired"):
                provider_inputs(root, "speech", dict(selection, terms=expired_terms), roots, rehash=True, context=protected_context)
            protected_context["references"][:2] = [dict(selection["authorization"], kind="consent"), dict(selection["terms"], kind="rights")]
            with mock.patch.object(Path, "open", watch_open), self.assertRaisesRegex(ValueError, "exact registered rights role"):
                provider_inputs(root, "speech", selection, roots, rehash=True, context=protected_context)
            protected_context["references"][:2] = [dict(selection["authorization"], kind="rights"), dict(selection["terms"], kind="rights")]
            missing_map = dict(protected_context, references=[item for item in protected_context["references"] if item["path"] != selection["map"]["path"]])
            with mock.patch.object(Path, "open", watch_open), self.assertRaisesRegex(ValueError, "registered input role: map.json"):
                provider_inputs(root, "speech", selection, roots, rehash=True, context=missing_map)
            self.assert_retained_expiry_boundaries(root, "speech", selection, protected_context, protected, {protected})
            grant_for_clock = put("changing-expiry.json", dict(grant, expiresAt="2030-01-01T00:00:00Z"))
            protected_context["references"][:2] = [dict(grant_for_clock, kind="rights"), dict(selection["terms"], kind="rights")]
            document_read = document
            clock = datetime(2029, 1, 1, tzinfo=timezone.utc)
            class Clock(datetime):
                @classmethod
                def now(cls, tz=None):
                    return clock

            def after_terms(*args, **kwargs):
                nonlocal clock
                result = document_read(*args, **kwargs)
                if args[1] == selection["terms"]:
                    clock = datetime(2031, 1, 1, tzinfo=timezone.utc)
                return result

            with mock.patch.object(Path, "open", watch_open), \
                    mock.patch.object(sys.modules[__name__], "datetime", Clock), \
                    mock.patch.object(sys.modules[__name__], "document", side_effect=after_terms), \
                    self.assertRaisesRegex(ValueError, "authority expired"):
                provider_inputs(root, "speech", dict(selection, authorization=grant_for_clock), roots, rehash=True, context=protected_context)
            outside = put("external.bin", b"outside the selected provider")
            selection["installation"] = put("installation.json", dict(installation, files=[dependency, outside]))
            with self.assertRaisesRegex(ValueError, "duplicate or out-of-root file: external.bin"):
                provider_inputs(root, "speech", selection, roots, rehash=True)

    def test_capture_reservation_guards_private_media(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()

            def put(name, value):
                raw = value if isinstance(value, bytes) else json.dumps(value).encode()
                file = root / name
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(raw)
                return {"path": name, "sha256": sha256(raw).hexdigest()}

            roots = {"tools": ["tools"], "state": "state", "staging": "stage", "mediaState": "media"}
            model = put("tools/gnm/model.bin", b"synthetic model")
            private = {key: put(key + ".bin", key.encode()) for key in ("original", "rgb", "timeline")}
            backend = CASES["capture"][0]
            installation = put("installation.json", {"toolRoot": "tools/gnm", "modelId": "fixture", "files": [model]})
            clock = {"rate": 24000, "length": "24000"}
            source = put("capture.json", {"clock": clock,
                "capture": dict(private, performer="synthetic-actor", preset="edge_xxs", accelerator="cpu")})
            lifetime = {"task": "fixture", "authorized": True, "expiresAt": "2099-01-01T00:00:00Z"}
            grant = put("consent.json", dict(lifetime, schemaVersion="bubo-gnm-source-authorization/v1", purpose=WORKFLOW,
                scope="gnm-capture", performer="synthetic-actor", source=source, original=private["original"]))
            terms = put("terms.json", dict(lifetime, schemaVersion="bubo-gnm-terms/v1", purpose="local-gnm-inference",
                installation=installation, modelId="fixture", backend=backend, sharedState=roots["mediaState"], maximumAttempts=1,
                expiresAt="2100-01-01T00:00:00Z"))
            chosen = {"backend": backend, "source": source, "installation": installation, "terms": terms, "authorization": grant}
            context = {"task": "fixture", "roots": roots, "references": [dict(terms, kind="rights"), dict(grant, kind="consent"),
                *(dict(ref, kind="input") for ref in (source, installation, *private.values()))]}
            attempt_id = "a" * 32
            attempt = roots["state"] + "/gnm/attempts/" + attempt_id
            build, request_id = "c" * 64, "retained-capture"
            dispatch = ({"requestId": request_id, "gnm": chosen}, None, context, None)
            claim_path = (roots["mediaState"] + "/model-to-performance/gnm/" + backend + "/" + private["original"]["sha256"]
                          + "/claim-" + attempt_id + ".json")
            claim_fields = {"attempt": attempt, "requestId": request_id, "runtimeBuildSha256": build, "task": "fixture",
                "installation": installation, "terms": terms, "source": source, "authorization": grant,
                "original": private["original"], "backend": backend}
            private_paths = {root / ref["path"] for ref in private.values()}
            opened = set()
            open_file = Path.open
            self.assert_retained_expiry_boundaries(root, "capture", chosen, context, root / private["original"]["path"], private_paths)

            def track_private_opens(file, *args, **kwargs):
                if file in private_paths:
                    opened.add(file)
                return open_file(file, *args, **kwargs)

            omitted_source = put("no-performer.json", {"capture": private})
            omitted_grant = put("no-performer-consent.json", dict(lifetime, schemaVersion="bubo-gnm-source-authorization/v1", purpose=WORKFLOW,
                scope="gnm-capture", source=omitted_source, original=private["original"]))
            omitted_context = dict(context, references=[ref for ref in context["references"] if ref["path"] not in {source["path"], grant["path"]}]
                                   + [dict(omitted_source, kind="input"), dict(omitted_grant, kind="consent")])
            with mock.patch.object(Path, "open", track_private_opens), self.assertRaisesRegex(ValueError, "explicit valid performer"):
                provider_inputs(root, "capture", dict(chosen, source=omitted_source, authorization=omitted_grant), roots,
                                rehash=True, context=omitted_context)
            self.assertEqual(opened, set())

            hash_original = hash_file
            source_path = root / source["path"]
            source_bytes = source_path.read_bytes()

            def mutate_source(file, *args, **kwargs):
                result = hash_original(file, *args, **kwargs)
                if file == root / model["path"]:
                    source_path.write_bytes(source_bytes + b" ")
                return result

            with mock.patch.object(Path, "open", track_private_opens), \
                    mock.patch.object(sys.modules[__name__], "hash_file", side_effect=mutate_source), \
                    self.assertRaisesRegex(ValueError, "JSON artifact identity changed"):
                provider_inputs(root, "capture", chosen, roots, rehash=True, context=context)
            self.assertEqual(opened, set())
            source_path.write_bytes(source_bytes)

            original = root / private["original"]["path"]
            rogue = root / "tools/gnm/added-during-capture.bin"
            physical_file = held_file
            attempts, counts = [], []

            @contextmanager
            def observe_capture(file, *args, **kwargs):
                with physical_file(file, *args, **kwargs) as stream:
                    if file != original:
                        yield stream
                        return

                    class Capture:
                        def read(self, length):
                            attempts.append(stream.tell())
                            data = stream.read(min(length, 1))
                            if data and not counts:
                                counts.append(len(data))
                                rogue.write_bytes(b"new dependency during the original video read")
                            return data

                    yield Capture()

            with mock.patch.object(Path, "open", track_private_opens), \
                    mock.patch.object(sys.modules[__name__], "held_file", side_effect=observe_capture), \
                    self.assertRaisesRegex(ValueError, "Retained provider reference changed during qualification: tools/gnm"):
                provider_inputs(root, "capture", chosen, roots, rehash=True, context=context)
            self.assertGreater(original.stat().st_size, 1)
            self.assertEqual(attempts, [0])
            self.assertEqual(counts, [1])
            self.assertEqual(opened, {original})
            rogue.unlink()
            opened.clear()

            for scenario in ("missing", "foreign", "exact"):
                with self.subTest(scenario=scenario), mock.patch.object(Path, "open", track_private_opens):
                    claim = put(claim_path, dict(claim_fields, authorization=terms) if scenario == "foreign" else claim_fields)
                    if scenario == "missing":
                        (root / claim_path).unlink()

                    def verify():
                        return provider_inputs(root, "capture", chosen, roots, rehash=True, context=context,
                            check_claim=lambda packet: provider_claim(root, "capture", attempt, dispatch, build, packet, claim))

                    if scenario == "exact":
                        _, closing_check = verify()
                        self.assertEqual(opened, private_paths)
                        closing_check()
                        source_path.write_bytes(source_bytes + b" ")
                        with self.assertRaisesRegex(ValueError, "JSON artifact identity changed"):
                            closing_check()
                        source_path.write_bytes(source_bytes)
                    else:
                        expected = (FileNotFoundError, "claim-") if scenario == "missing" else (ValueError, "never reserved")
                        with self.assertRaisesRegex(*expected):
                            verify()
                        self.assertEqual(opened, set())

            track_value = {"schemaVersion": "bubo-face-track/v1", "kind": "capture", "clock": clock, "channels": [
                {"id": "lid-left", "neutral": 0, "keys": [{"tick": "0", "value": .75}]}]}
            track = put(attempt + "/track.json", track_value)
            worker_track = put(attempt + "/worker-track.json", track_value)
            worker_request = put(attempt + "/worker-request.json", {"fixture": "protected capture packet"})
            producer = {"source": "synthetic-fixture"}
            observations = put(attempt + "/observations.json", {"producer": producer, "capturesAudio": False,
                "preset": "edge_xxs", "accelerator": "cpu", "workerRequestSha256": worker_request["sha256"],
                "workerTrackSha256": worker_track["sha256"]})
            receipt = put(attempt + "/receipt.json", {"schemaVersion": "bubo-performance-gnm/v1", "backend": backend,
                "operation": "capture", "runtimeBuildSha256": build, "track": track, "original": private["original"],
                "clock": clock, "qualification": "needs-native-and-runtime-qualification", "source": source,
                "installation": installation, "terms": terms, "authorization": grant, "observations": observations,
                "workerTrack": worker_track, "workerRequest": worker_request, "producer": producer})
            revision, catalogue = "a" * 40, "b" * 64
            request = put("request.json", {"schemaVersion": "bubo-performance-request/v1", "operation": "capture",
                "requestId": request_id, "gnm": chosen})
            media = put("MEDIA.md", b"Synthetic LOCAL media policy")
            context_ref = put("context.json", {**context, "schemaVersion": "bubo-host-context/v1", "projectRoot": str(root),
                "policy": {"pipeline": "LOCAL", "media": media},
                "references": [*context["references"], dict(request, kind="input"), dict(media, kind="policy")]})
            expectations = put("expectations.json", {"schemaVersion": EXPECTED, "case": "capture", "request": request,
                "events": [{"id": "left-wink", "channel": "lid-left", "earliestTick": "0", "latestTick": "0",
                           "minimumValue": .5, "maximumValue": 1}]})
            envelope = {"schemaVersion": "bubo-execution-result/v1", "apiVersion": 2, "workflow": WORKFLOW,
                "status": "succeeded", "operation": "capture", "requestId": request_id, "requestSha256": request["sha256"],
                "hostContextSha256": context_ref["sha256"], "data": {"operation": "capture", "stage": "inferred-track",
                    "qualified": False, "track": track, "evidence": receipt}}
            retained = put("retained.json", {"schemaVersion": REPORT, "case": "capture", "revision": revision,
                "catalogueSha256": catalogue, "runtimeBuildSha256": build, "expectations": expectations,
                "native": {"status": "executed", "envelope": envelope, "claim": claim}})
            binary = root / put("bundle/bubo", b"fixture only")["path"]
            build_receipt = put("bundle/build-info.json", {"fixture": True})
            caps = {"performance": {"schemaVersions": {"request": "bubo-performance-request/v1"},
                                    "backends": [{"operation": "capture", "id": backend}]}}
            argv = ["fixture", "--case", "capture", "--disposable-fixture", "--root", str(root), "--bubo", str(binary),
                "--revision", revision, "--catalogue", catalogue, "--build-receipt-sha256", build_receipt["sha256"],
                "--request", request["path"], "--context", context_ref["path"], "--expectations", expectations["path"],
                "--retained-report", retained["path"], "--retained-report-sha256", retained["sha256"]]
            with mock.patch.object(sys, "argv", argv), mock.patch.object(sys, "platform", "win32"), \
                    mock.patch.object(platform, "machine", return_value="x86_64"), \
                    mock.patch.object(sys.modules[__name__], "check_runtime", return_value=(binary, caps, build)), \
                    mock.patch.object(sys.modules[__name__], "dispatch_cli", side_effect=AssertionError("retained checks cannot launch a worker")):
                options = arguments()
                report = {}
                qualify(options, report)
                self.assertEqual(report["native"]["status"], "retained-evidence-checked")
                self.assertEqual(report["native"]["trackEventTicks"], {"left-wink": "0"})
                self.assert_private_qualification_documents_unread(root, options, tuple(private.values()))
                read_document = document
                policy_path = root / media["path"]
                policy_bytes = policy_path.read_bytes()
                for reference in private.values():
                    with self.subTest(moved_initial_capture=reference["path"]):
                        protected = root / reference["path"]
                        observed_source = moved = False
                        opened_after_move = []

                        def move_before_policy(_root, ref, *args, **kwargs):
                            nonlocal observed_source, moved
                            if observed_source and ref == request and not moved:
                                protected.replace(policy_path)
                                moved = True
                            value = read_document(_root, ref, *args, **kwargs)
                            if ref == source:
                                observed_source = True
                            return value

                        def track_policy_opens(file, *args, **kwargs):
                            if moved and file == policy_path:
                                opened_after_move.append(file)
                            return open_file(file, *args, **kwargs)

                        try:
                            with mock.patch.object(sys.modules[__name__], "document", side_effect=move_before_policy), \
                                    mock.patch.object(Path, "open", track_policy_opens), \
                                    self.assertRaisesRegex(ValueError, "private provider media"):
                                qualify(options, {})
                            self.assertTrue(moved)
                            self.assertEqual(opened_after_move, [])
                        finally:
                            if moved:
                                policy_path.replace(protected)
                                policy_path.write_bytes(policy_bytes)
                read_document = document
                for ref in (source, context_ref, private["rgb"], track, receipt, worker_track, worker_request, observations):
                    with self.subTest(changed_during_capture_observation=ref["path"]):
                        file = root / ref["path"]
                        baseline = file.read_bytes()
                        consumed = []
                        reopened = []

                        def mutate_during_worker_evidence(*args, **kwargs):
                            value = read_document(*args, **kwargs)
                            if args[1] == worker_request:
                                file.write_bytes(baseline + b" ")
                                consumed.append(value[1])
                            return value

                        def observe_late_media(name, *args, **kwargs):
                            if consumed and name in private_paths and "r" in kwargs.get("mode", args[0] if args else "r"):
                                reopened.append(name)
                            return open_file(name, *args, **kwargs)

                        denied = {}
                        try:
                            with mock.patch.object(Path, "open", observe_late_media), \
                                    mock.patch.object(sys.modules[__name__], "document", side_effect=mutate_during_worker_evidence), \
                                    self.assertRaisesRegex(ValueError, "JSON artifact identity changed|Retained provider (reference|output) changed"):
                                qualify(options, denied)
                            self.assertEqual(consumed, [worker_request])
                            self.assertEqual(reopened, [])
                            self.assertNotIn("native", denied)
                        finally:
                            file.write_bytes(baseline)

                physical_inventory = tool_inventory
                for ref in (source, context_ref, private["rgb"], private["timeline"], claim, media, model, track, receipt,
                            worker_track, worker_request, observations, {"path": "tools/gnm"}):
                    with self.subTest(changed_after_capture_closing_inventory=ref["path"]):
                        file = root / ref["path"]
                        baseline = None if file.is_dir() else file.read_bytes()
                        introduced = file / "unexpected.bin" if baseline is None else None
                        times = file.stat()
                        consumed, closing, reopened = [], [], []

                        def observe_worker_request(*args, **kwargs):
                            value = read_document(*args, **kwargs)
                            if args[1] == worker_request:
                                consumed.append(value[1])
                            return value

                        def observe_inventory(*args):
                            physical_scan = physical_inventory(*args)

                            def scan():
                                checked = physical_scan()
                                if consumed and not closing:
                                    if introduced:
                                        introduced.write_bytes(b"Added after the closing inventory scan")
                                    else:
                                        file.write_bytes(bytes([baseline[0] ^ 1]) + baseline[1:])
                                    os.utime(file, ns=(times.st_atime_ns, times.st_mtime_ns))
                                    closing.append((file, file.stat().st_mtime_ns))
                                return checked

                            return scan

                        def observe_late_media(name, *args, **kwargs):
                            if consumed and name in private_paths and "r" in kwargs.get("mode", args[0] if args else "r"):
                                reopened.append(name)
                            return open_file(name, *args, **kwargs)

                        denied = {}
                        try:
                            with mock.patch.object(Path, "open", observe_late_media), \
                                    mock.patch.object(sys.modules[__name__], "document", side_effect=observe_worker_request), \
                                    mock.patch.object(sys.modules[__name__], "tool_inventory", side_effect=observe_inventory), \
                                    self.assertRaisesRegex(ValueError, "Retained provider (reference|output) changed during qualification"):
                                qualify(options, denied)
                            self.assertEqual(consumed, [worker_request])
                            self.assertEqual(closing, [(file, times.st_mtime_ns)])
                            self.assertEqual(reopened, [])
                            self.assertNotIn("native", denied)
                        finally:
                            if introduced:
                                introduced.unlink()
                            else:
                                file.write_bytes(baseline)

            fresh = argparse.Namespace(**vars(options))
            fresh.retained_report = fresh.retained_report_sha256 = None
            receipt_path = root / receipt["path"]
            fresh_receipt = put(receipt["path"], dict(json_object(receipt_path.read_bytes()), claim=claim))
            fresh_envelope = dict(envelope, data=dict(envelope["data"], evidence=fresh_receipt))
            claim_file = root / claim["path"]
            claim_bytes = claim_file.read_bytes()
            for changed in (False, True):
                with self.subTest(fresh_capture_claim_changed_before_observation=changed):
                    dispatches = []

                    def fresh_capture(_binary, _root, operation, _dispatch, **_guards):
                        dispatches.append(operation)
                        if changed:
                            claim_file.write_bytes(claim_bytes + b" ")
                        return fresh_envelope

                    fresh_report = {}
                    try:
                        with mock.patch.object(sys, "platform", "win32"), \
                                mock.patch.object(platform, "machine", return_value="x86_64"), \
                                mock.patch.object(sys.modules[__name__], "check_runtime", return_value=(binary, caps, build)), \
                                mock.patch.object(sys.modules[__name__], "dispatch_cli", side_effect=fresh_capture):
                            if changed:
                                with self.assertRaisesRegex(ValueError, "JSON artifact identity changed"):
                                    qualify(fresh, fresh_report)
                                self.assertNotIn("native", fresh_report)
                            else:
                                qualify(fresh, fresh_report)
                                self.assertEqual(fresh_report["native"]["status"], "executed")
                                self.assertEqual(fresh_report["native"]["claim"], claim)
                        self.assertEqual(dispatches, ["capture"])
                    finally:
                        claim_file.write_bytes(claim_bytes)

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
                               (request, {}, context, {}), "f" * 64, {}, ({}, {}))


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
        if report["native"]["status"] == "not-run":
            report["native"] = {"status": "not-run", "reason": str(error)}
        else:
            report["failure"] = str(error)
        status = 77
    except QUALIFICATION_ERRORS as error:
        report["failure"] = str(error)
        if report["native"]["status"] == "not-run":
            report["native"] = {"status": "failed"}
        status = 1
    print(json.dumps(report, indent=2))
    return status


if __name__ == "__main__":
    sys.exit(main())
