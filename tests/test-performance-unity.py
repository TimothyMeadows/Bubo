"""Qualify a synthetic performance in an existing Unity Editor or its Win64 standalone player."""

import argparse
from contextlib import contextmanager
import hashlib
import json
import math
import os
import re
import secrets
import signal
import stat
import struct
import subprocess
import sys
import wave
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ENGINES = ROOT / "resources/model-to-performance/engines"
TEST = ROOT / "tests/performance-unity/UnityPerformanceQualification.cs"
SNAPSHOT = TEST.with_name("UnityImportedOutput.cs")
FOLDER = "BuboPerformanceQualification"
PACKAGE = {"package.json", "bindings.json", "performance.glb"}
SHA = re.compile(r"[0-9a-f]{64}\Z")
MAX_SEED_FILES = 8192
MAX_SEED_BYTES = 512 * 1024 * 1024
MAX_PLAYER_ENTRIES = 8192
MAX_PLAYER_BYTES = 2 * 1024 * 1024 * 1024
PLAYER_EXE = "BuboPerformanceQualification.exe"
PLAYER_PATH = "Player/" + PLAYER_EXE
BUILD_SCHEMA = "bubo-unity-performance-build/v1"
PLAYER_SCHEMA = "bubo-unity-performance-player/v1"
GUID = re.compile(r"[0-9a-f]{32}\Z")
PLAYBACK_CHECKS = {"split-primitive-deltas", "baked-neutral-and-peak-morphs", "two-independent-actors",
                   "body-root-hand-prop", "competing-body-jaw", "signed-jaw", "decoded-audio-clock",
                   "pause", "resume", "seek", "interrupt", "actor-retirement-and-rebind"}
STAGED_INPUTS = (("performance.glb", "glbSha256"), ("curves.json", "curvesSha256"), ("diagnostic.wav", "audioSha256"),
                 ("seed-inventory.json", "seedSha256"), ("PerformanceFaceDriver.cs", "driverSha256"),
                 (TEST.name, "fixtureSha256"), (SNAPSHOT.name, "snapshotSha256"), ("routes.json", "routesSha256"))
COMMON_BASIS = ("editorVersion", "editorSha256", "seedSha256", "packageSha256", "glbSha256",
                "rigFingerprint", "clip", "curvesSha256")
IMPORT_BASIS = ("importerType", "importerAssembly", "importerAsset", "importerAssetGuid",
                "importerSha256", "importedAssetDigest", "glbMetaSha256", "importedOutputSha256")
OUTPUT_SCHEMA = "bubo-unity-imported-output/v1"


def checked_path(path, *, directory=False):
    path = Path(os.path.abspath(path))
    for entry in reversed((path, *path.parents)):
        info = entry.lstat()
        if entry.is_symlink() or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Qualification paths must be physical files and directories: {entry}")
    if (directory and not path.is_dir()) or (not directory and not path.is_file()):
        raise ValueError(f"Unexpected qualification path type: {path}")
    return path


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def bounded_json(path, limit=1024 * 1024):
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    if len(data) > limit:
        raise ValueError(f"Oversized fixture document: {path.name}")
    return json.loads(data)


def write_json(path, value):
    with path.open("x", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2)
        stream.write("\n")


def read_exact_json(path, expected, limit=65_536):
    path = checked_path(path)
    with path.open("rb") as stream:
        raw = stream.read(limit + 1)
    if len(raw) > limit or hashlib.sha256(raw).hexdigest() != expected:
        raise ValueError(f"Qualification document differs from its exact reviewed bytes: {path.name}.")
    return json.loads(raw)


def verify_basis(basis, inputs):
    if not isinstance(basis, dict) or set(basis) != set(COMMON_BASIS + IMPORT_BASIS):
        raise ValueError("The qualification import basis has missing or unknown fields.")
    if any(not isinstance(basis[key], str) or not basis[key] for key in basis):
        raise ValueError("The qualification import basis needs complete string identities.")
    if (any(basis[key] != inputs[key] for key in COMMON_BASIS)
            or any(not SHA.fullmatch(basis[key]) for key in ("importerSha256", "glbMetaSha256", "importedOutputSha256"))
            or any(not re.fullmatch(r"[0-9a-f]{32}", basis[key]) for key in ("importedAssetDigest", "importerAssetGuid"))
            or not basis["importerAsset"].startswith("Assets/") or any(part in {"", ".", ".."} for part in basis["importerAsset"].split("/"))
            or "\\" in basis["importerAsset"]):
        raise ValueError("The reviewed basis differs from the selected Editor, physical seed, sealed package, or importer.")


def verify_imported_output(value, expected, *, require_body):
    if (not isinstance(value, dict) or set(value) != {"schemaVersion", "hierarchySha256", "forgeIdleSha256",
            "forgeIdlePresent", "forgeIdleBindings", "forgeIdleKeys", "renderers"} or value["schemaVersion"] != OUTPUT_SCHEMA):
        raise ValueError("Missing deterministic imported prefab, renderer and ForgeIdle observations.")
    for field in ("hierarchySha256", "forgeIdleSha256"):
        if not isinstance(value[field], str) or not SHA.fullmatch(value[field]):
            raise ValueError("Invalid imported hierarchy or body fingerprint.")
    present, bindings, keys = (value[key] for key in ("forgeIdlePresent", "forgeIdleBindings", "forgeIdleKeys"))
    if (type(present) is not bool or type(bindings) is not int or not 0 <= bindings <= 2048
            or type(keys) is not int or not 0 <= keys <= 100_000 or not present and (bindings or keys)
            or require_body and (not present or not bindings or not keys)):
        raise ValueError("Missing bounded evidence of the actual imported ForgeIdle curves.")
    lines = [OUTPUT_SCHEMA, value["hierarchySha256"], value["forgeIdleSha256"], f"{int(present)} {bindings} {keys}"]
    seen = set()
    renderers = value["renderers"]
    if not isinstance(renderers, list) or not 1 <= len(renderers) <= 256:
        raise ValueError("Missing bounded actual renderer observations.")
    for row in renderers:
        if (not isinstance(row, dict) or set(row) != {"path", "kind", "geometrySha256", "bindingSha256",
                "node", "ordinal", "vertices", "submeshes"} or not isinstance(row["path"], str)
                or not isinstance(row["kind"], str) or not row["kind"]
                or any(type(row[key]) is not int or not low <= row[key] <= high
                       for key, low, high in (("node", 0, 255), ("ordinal", 0, 255), ("vertices", 1, 65000), ("submeshes", 1, 128)))
                or any(not isinstance(row[key], str) or not SHA.fullmatch(row[key]) for key in ("geometrySha256", "bindingSha256"))):
            raise ValueError("Invalid actual imported renderer evidence.")
        slot = (row["node"], row["ordinal"])
        if slot in seen:
            raise ValueError("Repeated actual imported renderer identity.")
        seen.add(slot)
        lines.append(f"{row['geometrySha256']} {row['bindingSha256']}")
    fingerprint = hashlib.sha256(("\n".join(lines) + "\n").encode()).hexdigest()
    if fingerprint != expected:
        raise ValueError("The actual imported prefab, renderer or body fingerprints differ from the reviewed basis.")
    return value


def stage_reviewed_routes(route_file, route_hash, inspection_file, inspection_hash, assets, inputs):
    inspection = read_exact_json(inspection_file, inspection_hash, 1024 * 1024)
    observations = inspection.get("observations", {})
    basis = observations.get("bindingBasis")
    if (observations.get("schemaVersion") != "bubo-unity-performance-editor/v3" or observations.get("status") != "passed"
            or observations.get("inputs", {}).get("mode") != "inspect" or observations.get("checks") != ["actual-glb-import"]):
        raise ValueError("The route map requires a successful exact import inspection receipt.")
    verify_basis(basis, inputs)
    output = verify_imported_output(observations.get("importedOutput"), basis["importedOutputSha256"], require_body=True)
    routes = read_exact_json(route_file, route_hash)
    if routes.get("schemaVersion") != "bubo-unity-performance-routes/v3" or routes.get("bindingBasis") != basis:
        raise ValueError("The reviewed routes do not bind the same exact inspected import.")
    copy_file(route_file, assets / "routes.json", 65_536)
    if digest(assets / "routes.json") != route_hash:
        raise ValueError("The staged routes changed after independent review.")
    original_meta = checked_path(inspection_file).parent / "project" / "Assets" / FOLDER / "performance.glb.meta"
    copy_file(original_meta, assets / "performance.glb.meta", 65_536)
    if digest(assets / "performance.glb.meta") != basis["glbMetaSha256"]:
        raise ValueError("The original importer settings differ from the exact inspection.")
    return basis, output


def validate_playback(report):
    samples = report.get("advancingSamples", [])
    if (not isinstance(samples, list) or len(samples) != 3
            or any(type(sample) is not int or not 1200 < sample < 49200 for sample in samples)
            or sorted(set(samples)) != samples or report.get("audioSampleRate") != 24000
            or report.get("seekStart") != 25200 or not 25200 < report.get("seekPlaybackSample", 0) <= 30000):
        raise RuntimeError("Missing measured Unity audio playback and seek samples.")
    if (report.get("bodyClip") != "ForgeIdle" or report.get("bodyJawClip") != "SyntheticBodyJawCompetition"
            or not math.isclose(report.get("bodyJawDegrees", 0), -11, abs_tol=0.055)
            or not math.isclose(report.get("signedJawDegrees", 0), math.degrees(0.3), abs_tol=0.055)
            or not 0 <= report.get("publishedEquipmentDelta", 1) < 0.0001):
        raise RuntimeError("Missing competing body pose, signed jaw or equipment preservation evidence.")
    expected = {("blink.left", 0): (0, 0, 0), ("blink.left", 1): (0.004875, 0.053625, 0.04875),
                ("blink.right", 0): (0, 0.0064, 0.0064), ("blink.right", 1): (0, 0.0064, 0.0064)}
    surfaces = {}
    for measurement in report.get("bakedMorphs", []):
        key = (measurement.get("id"), measurement.get("primitive"))
        values = expected.pop(key, None)
        surface = (measurement.get("path"), measurement.get("submesh"))
        if (values is None or not isinstance(surface[0], str) or not surface[0] or type(surface[1]) is not int or surface[1] < 0
                or surfaces.setdefault(key[1], surface) != surface
                or any(not math.isclose(measurement.get(field, 1), value, abs_tol=0.0002)
                       for field, value in zip(("neutralDelta", "peakDelta", "changeDelta"), values))):
            raise RuntimeError("Missing independently measured baked morph evidence for an exact source primitive.")
    if expected or len(set(surfaces.values())) != 2:
        raise RuntimeError("Missing distinct actual submesh evidence for the two mapped source primitives.")


def copy_file(source, target, limit):
    source = checked_path(source)
    before = source.stat()
    if not before.st_ino or before.st_nlink != 1 or before.st_size > limit:
        raise ValueError(f"Linked or oversized fixture file: {source}")
    target.parent.mkdir(parents=True, exist_ok=True)
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    with os.fdopen(os.open(source, flags), "rb") as input_file, target.open("xb") as output_file:
        opened = os.fstat(input_file.fileno())
        if not stat.S_ISREG(opened.st_mode) or file_stamp(before) != file_stamp(opened):
            raise ValueError(f"Fixture file changed before staging: {source}")
        remaining = before.st_size
        while remaining:
            block = input_file.read(min(remaining, 1024 * 1024))
            if not block:
                raise ValueError(f"Fixture file was truncated: {source}")
            output_file.write(block)
            remaining -= len(block)
        if input_file.read(1):
            raise ValueError(f"Fixture file grew during staging: {source}")
        held = os.fstat(input_file.fileno())
    after = checked_path(source).stat()
    if (file_stamp(before) != file_stamp(held) or file_stamp(before) != file_stamp(after)
            or before.st_ctime_ns != after.st_ctime_ns or opened.st_ctime_ns != held.st_ctime_ns):
        raise ValueError(f"Fixture file changed during staging: {source}")
    return before.st_size


def file_stamp(info):
    # Windows CPython path and descriptor stat can report different ctime
    # semantics. Compare each ctime within its own API and birth time across.
    return (info.st_dev, info.st_ino, info.st_nlink, info.st_size, info.st_mtime_ns,
            getattr(info, "st_birthtime_ns", info.st_ctime_ns))


def physical_stamp(info):
    return file_stamp(info), info.st_ctime_ns


@contextmanager
def held_player_file(path, maximum, minimum=1):
    path = checked_path(path)
    before = path.lstat()
    if not before.st_ino or before.st_nlink != 1 or not minimum <= before.st_size <= maximum:
        raise ValueError(f"Linked, incomplete or oversized standalone output: {path}.")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    with os.fdopen(os.open(path, flags), "rb") as stream:
        opened = os.fstat(stream.fileno())
        if not stat.S_ISREG(opened.st_mode) or file_stamp(opened) != file_stamp(before):
            raise ValueError(f"Standalone output changed before its descriptor was opened: {path}.")
        yield stream, before
        held = os.fstat(stream.fileno())
        after = checked_path(path).lstat()
        if physical_stamp(opened) != physical_stamp(held) or physical_stamp(before) != physical_stamp(after):
            raise ValueError(f"Standalone output changed while being checked: {path}.")


def pe_architecture(stream):
    header = stream.read(64)
    if len(header) == 64 and header.startswith(b"MZ"):
        offset = struct.unpack_from("<I", header, 0x3C)[0]
        if 64 <= offset <= 1024 * 1024:
            stream.seek(offset)
            pe = stream.read(26)
            if len(pe) == 26 and pe.startswith(b"PE\0\0") and struct.unpack_from("<H", pe, 24)[0] == 0x020B:
                architecture = {0x8664: "x64", 0xAA64: "arm64"}.get(struct.unpack_from("<H", pe, 4)[0])
                if architecture:
                    return architecture
    raise ValueError("The standalone output must contain native Windows 64-bit PE executables.")


def bounded_digest(stream, size):
    checksum = hashlib.sha256()
    remaining = size
    while remaining:
        chunk = stream.read(min(1024 * 1024, remaining))
        if not chunk:
            raise ValueError("Standalone output was truncated while hashing the inventory.")
        checksum.update(chunk)
        remaining -= len(chunk)
    if stream.read(1):
        raise ValueError("Standalone output grew while hashing the inventory.")
    return checksum.hexdigest()


def physical_tree(directory, maximum_entries):
    pending = [directory]
    seen = set()
    while pending:
        current = pending.pop()
        with os.scandir(current) as entries:
            for entry in entries:
                path = current / entry.name
                relative = path.relative_to(directory).as_posix()
                folded = relative.casefold()
                if (len(seen) >= maximum_entries or folded in seen or entry.name.rstrip(" .") != entry.name
                        or any(character in entry.name for character in (":", "\\", "\r", "\n"))):
                    raise ValueError("The physical inventory exceeds its entry bound or contains aliased paths.")
                seen.add(folded)
                info = path.lstat()
                if stat.S_ISDIR(info.st_mode):
                    checked_path(path, directory=True)
                    if not info.st_ino or physical_stamp(path.lstat()) != physical_stamp(info):
                        raise ValueError(f"Physical directory changed while being checked: {relative}.")
                    pending.append(path)
                yield relative, path, info


def snapshot_player(directory):
    directory = checked_path(directory, directory=True)
    identities = {".": physical_stamp(directory.lstat())}
    inventory = {"files": {}, "directories": [], "architecture": None}
    files = inventory["files"]
    required = {PLAYER_EXE, "UnityPlayer.dll", "BuboPerformanceQualification_Data/globalgamemanagers"}
    remaining = MAX_PLAYER_BYTES
    architectures = {}
    for relative, path, info in physical_tree(directory, MAX_PLAYER_ENTRIES):
        if stat.S_ISDIR(info.st_mode):
            identities[relative] = physical_stamp(info)
            inventory["directories"].append(relative)
            continue
        with held_player_file(path, remaining, minimum=int(relative in required)) as (stream, stamp):
            if physical_stamp(stamp) != physical_stamp(info):
                raise ValueError(f"Standalone file changed before inventory verification: {relative}.")
            if relative in (PLAYER_EXE, "UnityPlayer.dll"):
                architectures[relative] = pe_architecture(stream)
                stream.seek(0)
            files[relative] = {"bytes": stamp.st_size, "sha256": bounded_digest(stream, stamp.st_size)}
            identities[relative] = physical_stamp(stamp)
            remaining -= stamp.st_size
    if not required.issubset(files) or len(set(architectures.values())) != 1:
        raise ValueError("The standalone player needs the matching native executable, UnityPlayer.dll and scene data.")
    for relative, previous in identities.items():
        path = checked_path(directory / relative, directory=relative not in files)
        if physical_stamp(path.lstat()) != previous:
            raise ValueError(f"Standalone inventory changed during verification: {relative}.")
    inventory["architecture"] = architectures[PLAYER_EXE]
    inventory["directories"].sort()
    inventory["files"] = dict(sorted(files.items()))
    return inventory, identities


def expected_standalone_assets(inventory_bytes, inputs, basis, inputs_hash):
    seed = json.loads(inventory_bytes)["files"]
    expected = {item["path"]: item["sha256"] for item in seed if item["path"].startswith(("Assets/", "Packages/"))}
    folder = f"Assets/{FOLDER}/"
    expected.update({folder + name: inputs[key] for name, key in STAGED_INPUTS})
    expected[folder + "inputs.json"] = inputs_hash
    expected[folder + "performance.glb.meta"] = basis["glbMetaSha256"]
    return expected


def check_standalone_assets(project, expected, before=None):
    files = {}
    directories = {}
    scene = f"Assets/{FOLDER}/Qualification.unity"
    allowed = set(expected)
    if before is not None:
        allowed.add(scene)
        allowed.update(path + ".meta" for path in set(expected) | set(before[0]) | {scene}
                       if path.startswith("Assets/") and not path.endswith(".meta"))
    remaining = MAX_SEED_BYTES + 192 * 1024 * 1024
    for owner in ("Assets", "Packages"):
        start = checked_path(project / owner, directory=True)
        owner_info = start.lstat()
        if not owner_info.st_ino:
            raise ValueError("The physical staged project directory identity is unavailable.")
        directories[owner] = physical_stamp(owner_info)
        for relative, path, info in physical_tree(start, MAX_SEED_FILES * 2 + 32):
            name = f"{owner}/{relative}"
            if stat.S_ISDIR(info.st_mode):
                directories[name] = physical_stamp(info)
                continue
            if name not in allowed:
                raise RuntimeError(f"Unexpected staged standalone source or generated asset: {name}.")
            with held_player_file(path, remaining, minimum=int(name not in expected)) as (stream, stamp):
                if physical_stamp(stamp) != physical_stamp(info):
                    raise ValueError(f"The staged standalone asset changed before hashing: {name}.")
                observed = bounded_digest(stream, stamp.st_size)
                if name in expected and observed != expected[name]:
                    raise RuntimeError(f"The exact staged standalone asset changed: {name}.")
                files[name] = observed, physical_stamp(stamp)
                remaining -= stamp.st_size
    for name, previous in directories.items():
        if physical_stamp(checked_path(project / name, directory=True).lstat()) != previous:
            raise ValueError(f"The staged standalone asset directory changed during verification: {name}.")
    for name, (_, previous) in files.items():
        if physical_stamp(checked_path(project / name).lstat()) != previous:
            raise ValueError(f"The staged standalone asset changed during verification: {name}.")
    if not set(expected).issubset(files) or before is not None and scene not in files:
        raise RuntimeError("The staged standalone inventory is missing an admitted source or the actual generated scene.")
    if before is not None:
        previous_directories, previous_files = before

        def directory_identity(stamp):
            fields, _ = stamp
            # Unity may add metadata inside an existing directory and change its timestamps.
            return fields[0], fields[1]

        if ({name: directory_identity(stamp) for name, stamp in directories.items()}
                != {name: directory_identity(stamp) for name, stamp in previous_directories.items()}
                or any(files[name] != observed for name, observed in previous_files.items())):
            raise RuntimeError("The physical staged standalone source inventory changed after Editor admission.")
    return directories, files


def strict_object(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Standalone evidence contains duplicate JSON keys.")
    return result


def reject_constant(value):
    raise ValueError(f"Standalone evidence contains an invalid numeric value: {value}.")


def player_file_evidence(path, maximum, *, document=False):
    with held_player_file(path, maximum) as (stream, stamp):
        content = stream.read(stamp.st_size + 1)
    if len(content) != stamp.st_size:
        raise ValueError(f"Standalone evidence changed while reading {path.name}.")
    identity = {"bytes": stamp.st_size, "sha256": hashlib.sha256(content).hexdigest()}
    if document:
        data = json.loads(content, object_pairs_hook=strict_object, parse_constant=reject_constant)
        if not isinstance(data, dict):
            raise ValueError(f"Missing standalone report object: {path.name}.")
        return data, identity, physical_stamp(stamp)
    return identity


def verify_standalone_report(report, inputs, basis, imported, *, building):
    schema = BUILD_SCHEMA if building else PLAYER_SCHEMA
    checks = {"actual-glb-import", "standalone-build"} if building else PLAYBACK_CHECKS | {"packaged-scene"}
    observed_checks = report.get("checks")
    if (report.get("schemaVersion") != schema or report.get("status") != "passed"
            or report.get("inputs") != inputs or report.get("editorVersion") != inputs["editorVersion"]
            or report.get("bindingBasis") != basis or report.get("importedOutput") != imported
            or not isinstance(observed_checks, list) or len(observed_checks) != len(checks)
            or any(not isinstance(check, str) for check in observed_checks) or set(observed_checks) != checks):
        raise RuntimeError("The standalone report lacks the exact inspected Unity import, input and native checks.")
    verify_basis(report["bindingBasis"], inputs)
    verify_imported_output(report["importedOutput"], basis["importedOutputSha256"], require_body=True)


def verify_player_build(report, inputs, basis, imported, nonce):
    verify_standalone_report(report, inputs, basis, imported, building=True)
    build_guid = report.get("buildGuid")
    if (report.get("nonce") != nonce or not isinstance(build_guid, str) or not GUID.fullmatch(build_guid)
            or build_guid == "0" * 32 or report.get("relativeExecutable") != PLAYER_PATH):
        raise RuntimeError("The Editor build did not bind the current nonce, build GUID and exact player executable.")
    return build_guid


def verify_player_surfaces(report, routes):
    channels = routes.get("channels")
    if not isinstance(channels, list) or len(channels) != 5 or any(not isinstance(row, dict) for row in channels):
        raise RuntimeError("The packaged player needs the five exact independently reviewed routes.")
    peaks = {"blink.left": 0.825, "blink.right": 0.16}
    reviewed = []
    for row in channels:
        if row.get("id") in peaks:
            key = (row["id"], row.get("primitive"), row.get("path"), row.get("submesh"))
            if (type(key[1]) is not int or not isinstance(key[2], str) or not key[2]
                    or type(key[3]) is not int or not 0 <= key[3] < 128):
                raise RuntimeError("The reviewed standalone routes have an invalid physical morph binding.")
            reviewed.append(key)
    if (len(reviewed) != 4 or {(row[0], row[1]) for row in reviewed}
            != {(side, index) for side in peaks for index in (0, 1)}
            or sum(row.get("id") == "jaw.open" for row in channels) != 1):
        raise RuntimeError("The reviewed standalone routes need both actual lid primitives and the jaw.")

    def finite(value):
        return type(value) in (int, float) and math.isfinite(value)

    measurements = report.get("bakedMorphs")
    if (not isinstance(measurements, list) or len(measurements) != 4
            or any(not isinstance(row, dict) or not isinstance(row.get("id"), str) or not isinstance(row.get("path"), str)
                   or type(row.get("primitive")) is not int or type(row.get("submesh")) is not int
                   or any(not finite(row.get(field)) or row[field] < 0 for field in ("neutralDelta", "peakDelta", "changeDelta"))
                   for row in measurements)
            or {(row["id"], row["primitive"], row["path"], row["submesh"]) for row in measurements} != set(reviewed)):
        raise RuntimeError("The packaged player measurements do not bind the exact reviewed morph surfaces and deltas.")
    weights = report.get("peakWeights")
    if (not isinstance(weights, list) or len(weights) != len(reviewed)
            or any(not finite(weight) or not math.isclose(weight, peaks[row[0]], rel_tol=0, abs_tol=0.0002)
                   for weight, row in zip(weights, reviewed, strict=True))):
        raise RuntimeError("The packaged player peak weights differ from the exact reviewed morph route order.")
    if any(not finite(report.get(field)) for field in ("bodyJawDegrees", "signedJawDegrees", "publishedEquipmentDelta")):
        raise RuntimeError("The packaged player reports invalid signed jaw or equipment deltas.")


def verify_player_runtime(report, inputs, basis, imported, routes, nonce, build_guid, executable_sha):
    verify_standalone_report(report, inputs, basis, imported, building=False)
    player = report.get("player")
    if (not isinstance(player, dict) or set(player) != {"nonce", "buildGuid", "executableSha256", "platform",
                                                         "graphicsDevice", "processorType"}
            or (player["nonce"], player["buildGuid"], player["executableSha256"], player["platform"])
            != (nonce, build_guid, executable_sha, "WindowsPlayer")
            or any(not isinstance(player[key], str) or not 1 <= len(player[key].strip()) <= 256
                   for key in ("graphicsDevice", "processorType"))
            or player["graphicsDevice"].strip().casefold().startswith(("null", "none", "headless", "no graphics"))):
        raise RuntimeError("The runtime report does not identify the launched executable and active Windows graphics device.")
    sample_keys = ("trim", "playStart", "pauseSample", "resumedSample", "seekStart", "seekPlaybackSample",
                   "audioSampleRate", "outputSampleRate")
    if any(type(report.get(key)) is not int for key in sample_keys):
        raise RuntimeError("The packaged player requires integer decoded audio positions and sample rates.")
    verify_player_surfaces(report, routes)
    validate_playback(report)
    samples = report["advancingSamples"]
    paused, resumed, output_rate = (report.get(key) for key in ("pauseSample", "resumedSample", "outputSampleRate"))
    if (report.get("trim") != 1200 or report.get("playStart") != samples[0]
            or not samples[-1] <= paused < resumed <= paused + 4800 or not resumed < 49200
            or not 8_000 <= output_rate <= 384_000):
        raise RuntimeError("The packaged player did not report valid advancing, paused and resumed decoded sample positions.")


def require_fresh_files(*paths):
    if any(os.path.lexists(path) for path in paths):
        raise ValueError("Standalone qualification requires fresh native output paths.")


def read_standalone_routes(path, inputs, basis):
    snapshot = player_file_evidence(path, 65_536, document=True)
    routes, identity, _ = snapshot
    if (identity["sha256"] != inputs["routesSha256"] or routes.get("schemaVersion") != "bubo-unity-performance-routes/v3"
            or routes.get("bindingBasis") != basis):
        raise RuntimeError("The staged standalone routes differ from the exact independently reviewed import.")
    return snapshot


def qualify_standalone(project, evidence, inputs, basis, imported, nonce, player_timeout, verify_sources):
    build_path = project / "player-build-result.json"
    result_path = project / "player-result.json"
    player_log = evidence / "player.log"
    build_snapshot = player_file_evidence(build_path, 1024 * 1024, document=True)
    build, build_identity, _ = build_snapshot
    build_guid = verify_player_build(build, inputs, basis, imported, nonce)
    routes_path = project / "Assets" / FOLDER / "routes.json"
    routes_snapshot = read_standalone_routes(routes_path, inputs, basis)
    player_root = project / "Player"
    inventory, ownership = snapshot_player(player_root)
    executable = player_root / PLAYER_EXE
    executable_sha = inventory["files"][PLAYER_EXE]["sha256"]
    work = evidence / "player-work"
    work.mkdir()
    require_fresh_files(result_path, player_log)
    source_snapshot = verify_sources()
    run([str(executable), f"-buboQualificationNonce={nonce}", f"-buboQualificationPlayerSha256={executable_sha}",
         "-logFile", str(player_log)], work, evidence / "player-launcher.log", player_timeout)
    if snapshot_player(player_root) != (inventory, ownership):
        raise RuntimeError("The physical standalone player inventory changed during runtime playback.")
    if verify_sources() != source_snapshot:
        raise RuntimeError("The sealed standalone project sources changed during playback.")
    if player_file_evidence(build_path, 1024 * 1024, document=True) != build_snapshot:
        raise RuntimeError("The Editor build receipt changed during standalone playback.")
    if read_standalone_routes(routes_path, inputs, basis) != routes_snapshot:
        raise RuntimeError("The staged standalone routes changed during playback.")
    report, report_identity, _ = player_file_evidence(result_path, 1024 * 1024, document=True)
    verify_player_runtime(report, inputs, basis, imported, routes_snapshot[0], nonce, build_guid, executable_sha)
    log_identity = player_file_evidence(player_log, 16 * 1024 * 1024)
    encoded_inventory = json.dumps(inventory, sort_keys=True, ensure_ascii=True, separators=(",", ":")).encode()
    return report, {"build": build, "executableSha256": executable_sha, "inventory": inventory,
                    "inventorySha256": hashlib.sha256(encoded_inventory).hexdigest(),
                    "editorBuildReport": build_identity, "playerReport": report_identity, "playerLog": log_identity}


def stage_seed(seed, project):
    """Copy only the declared offline project's source. Never share its Library."""
    inventory = []
    remaining = MAX_SEED_BYTES
    folders = 0
    for part in ("Assets", "Packages", "ProjectSettings"):
        source = checked_path(seed / part, directory=True)
        for directory, children, files in os.walk(source):
            children.sort()
            files.sort()
            current = checked_path(directory, directory=True)
            for name in children:
                checked_path(current / name, directory=True)
            folders += len(children) + len(files)
            if folders > MAX_SEED_FILES:
                raise ValueError("Unity seed inventory exceeds its entry bound.")
            target = project / current.relative_to(seed)
            target.mkdir(parents=True, exist_ok=True)
            for name in files:
                if part == "Assets" and current == source and name.casefold() == (FOLDER + ".meta").casefold():
                    raise ValueError("The Unity seed contains the reserved qualification asset name.")
                if part == "Packages" and current == source and name not in {"manifest.json", "packages-lock.json"}:
                    raise ValueError("Install the offline importer within the seed Assets directory.")
                output = target / name
                remaining -= copy_file(current / name, output, remaining)
                inventory.append({"path": output.relative_to(project).as_posix(), "sha256": digest(output)})
            if part == "Assets" and current == source and any(name.casefold() == FOLDER.casefold() for name in children):
                raise ValueError("The Unity seed contains the reserved qualification asset directory.")
            if part == "Packages" and children:
                raise ValueError("Install the offline importer within the seed Assets directory.")
    manifest = bounded_json(project / "Packages/manifest.json")
    dependencies = manifest.get("dependencies", {})
    if (set(manifest) != {"dependencies"} or not isinstance(dependencies, dict)
            or any(not re.fullmatch(r"com\.unity\.modules\.[a-z0-9]+", name) or version != "1.0.0"
                   for name, version in dependencies.items())):
        raise ValueError("The Unity seed needs a self-contained importer under Assets and only built-in module dependencies.")
    version_file = project / "ProjectSettings/ProjectVersion.txt"
    version = re.search(r"^m_EditorVersion: (6000\.0\.\d+f\d+)$", version_file.read_text(encoding="utf-8"), re.M)
    if not version:
        raise ValueError("Use a disposable seed pinned to a Unity 6.0 Editor release.")
    inventory_bytes = json.dumps({"files": inventory}, separators=(",", ":")).encode()
    return hashlib.sha256(inventory_bytes).hexdigest(), version.group(1), inventory_bytes


def verify_seed(project, inventory_bytes):
    for entry in json.loads(inventory_bytes)["files"]:
        if digest(checked_path(project / entry["path"])) != entry["sha256"]:
            raise RuntimeError(f"The actual staged seed changed: {entry['path']}.")


def stage_package(package, staged, expected):
    entries = list(package.iterdir())
    if {entry.name for entry in entries} != PACKAGE:
        raise ValueError("Use the exact three-file portable fixture inventory.")
    staged.mkdir()
    for name in sorted(PACKAGE):
        copy_file(package / name, staged / name, 64 * 1024 * 1024)
    if digest(staged / "package.json") != expected:
        raise ValueError("Staged package differs from the exact package digest.")
    sealed = bounded_json(staged / "package.json")
    if sealed.get("audio") is not None or sealed.get("clock") != {"rate": 24000, "length": "48000"}:
        raise ValueError("Use the unvoiced two-second synthetic Blender fixture.")
    for name, key in (("performance.glb", "glb"), ("bindings.json", "bindings")):
        if digest(staged / name) != sealed[key]["sha256"]:
            raise ValueError(f"The staged {name} differs from its authenticated package.")
    return sealed


def stage_wav(path):
    pcm = bytearray(50_500 * 2)
    for sample in range(1_200, 49_200):
        value = math.floor(3000 * math.sin(2 * math.pi * 220 * sample / 24_000) + 0.5)
        struct.pack_into("<h", pcm, sample * 2, value)
    with wave.open(str(path), "wb") as wav:
        wav.setparams((1, 2, 24_000, 0, "NONE", "not compressed"))
        wav.writeframes(pcm)


def run(command, cwd, log, timeout):
    with log.open("xb") as output, subprocess.Popen(
            command, cwd=cwd, stdout=output, stderr=subprocess.STDOUT, start_new_session=os.name != "nt") as process:
        try:
            code = process.wait(timeout)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            if process.poll() is None:
                if os.name == "nt":
                    taskkill = Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"
                    try:
                        subprocess.run([str(taskkill), "/pid", str(process.pid), "/t", "/f"], stdout=output,
                                       stderr=subprocess.STDOUT, timeout=10)
                    finally:
                        if process.poll() is None:
                            process.kill()
                else:
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
            raise
    if code != 0:
        raise RuntimeError(f"{log.name} failed with exit {code}; inspect {log}.")


def editor_command(engine, project, log, *, nonce=None):
    command = [str(engine), "-batchmode", "-noUpm", "-disable-assembly-updater", "-projectPath", str(project),
               "-executeMethod", "Bubo.Performance.UnityQualification.UnityPerformanceQualification.Execute",
               "-logFile", str(log)]
    if nonce is not None:
        command.extend(("-buildTarget", "Win64", f"-buboQualificationNonce={nonce}"))
    return command


def verify_staged_inputs(assets, inputs):
    for file, key in STAGED_INPUTS:
        if inputs[key] and digest(checked_path(assets / file)) != inputs[key]:
            raise RuntimeError(f"The Editor changed its admitted qualification input: {file}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", type=Path, required=True, help="Existing Unity 6.0 Editor executable")
    parser.add_argument("--seed-project", type=Path, required=True, help="Explicit offline Unity project with a reviewed Assets-based GLB importer")
    parser.add_argument("--package", type=Path, required=True, help="Synthetic sealed Blender package")
    parser.add_argument("--package-sha256", required=True)
    parser.add_argument("--evidence", type=Path, required=True, help="Fresh directory under an existing physical directory")
    parser.add_argument("--routes", type=Path, help="Reviewed importer-specific JSON map")
    parser.add_argument("--routes-sha256", help="Exact map digest")
    parser.add_argument("--inspection", type=Path, help="Prior exact qualification.json from --inspect-import")
    parser.add_argument("--inspection-sha256", help="Digest of the independently reviewed import receipt")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--inspect-import", action="store_true", help="Inspect the actual import before choosing explicit routes")
    mode.add_argument("--standalone-player", action="store_true", help="Build and run a separate native Windows 64-bit player")
    parser.add_argument("--timeout-seconds", type=int, default=240, help="Bounded Editor runtime between 60 and 1800 seconds")
    parser.add_argument("--player-timeout-seconds", type=int, default=60, help="Standalone runtime limit between 15 and 180 seconds")
    args = parser.parse_args()
    review = (args.routes, args.routes_sha256, args.inspection, args.inspection_sha256)
    if (not SHA.fullmatch(args.package_sha256) or (args.inspect_import and any(review)) or
            (not args.inspect_import and (not all(review) or not SHA.fullmatch(args.routes_sha256)
                                          or not SHA.fullmatch(args.inspection_sha256)))):
        parser.error("Supply the exact package digest and either --inspect-import or both reviewed routes and inspection with their digests.")
    if not 60 <= args.timeout_seconds <= 1800:
        parser.error("The Editor timeout must be between 60 and 1800 seconds.")
    if not 15 <= args.player_timeout_seconds <= 180:
        parser.error("The standalone player timeout must be between 15 and 180 seconds.")
    if args.standalone_player and os.name != "nt":
        parser.error("Standalone qualification needs a Windows Editor with existing StandaloneWindows64 build support.")
    engine = checked_path(args.unity)
    seed = checked_path(args.seed_project, directory=True)
    package = checked_path(args.package, directory=True)
    evidence = checked_path(args.evidence.parent, directory=True) / args.evidence.name
    if any(evidence == source or evidence.is_relative_to(source) for source in (seed, package, engine.parent)):
        raise ValueError("Place evidence outside the input project, package and editor installation.")
    editor_hash = digest(engine)
    evidence.mkdir()
    project = evidence / "project"
    project.mkdir()
    seed_hash, version, inventory_bytes = stage_seed(seed, project)
    staging = evidence / "portable"
    sealed = stage_package(package, staging, args.package_sha256)
    assets = project / "Assets" / FOLDER
    assets.mkdir()
    (assets / "seed-inventory.json").write_bytes(inventory_bytes)
    curves = assets / "curves.json"
    run([sys.executable, str(ENGINES / "export-native-curves.py"), "--package", str(staging),
         "--package-sha256", args.package_sha256, "--output", str(curves)], ROOT, evidence / "conversion.log", 90)
    for source, target in [(staging / "performance.glb", assets / "performance.glb"),
                           (ENGINES / "unity/PerformanceFaceDriver.cs", assets / "PerformanceFaceDriver.cs"),
                           (TEST, assets / TEST.name), (SNAPSHOT, assets / SNAPSHOT.name)]:
        copy_file(source, target, 64 * 1024 * 1024)
    stage_wav(assets / "diagnostic.wav")
    selected_mode = "standalone" if args.standalone_player else "inspect" if args.inspect_import else "playback"
    inputs = {"mode": selected_mode, "editorVersion": version, "editorSha256": editor_hash,
              "seedSha256": seed_hash, "packageSha256": args.package_sha256, "glbSha256": sealed["glb"]["sha256"],
              "rigFingerprint": sealed["rigFingerprint"], "clip": sealed["clip"], "curvesSha256": digest(curves),
              "driverSha256": digest(assets / "PerformanceFaceDriver.cs"), "fixtureSha256": digest(assets / TEST.name),
              "snapshotSha256": digest(assets / SNAPSHOT.name),
              "routesSha256": args.routes_sha256 or "", "inspectionSha256": args.inspection_sha256 or "",
              "audioSha256": digest(assets / "diagnostic.wav")}
    reviewed_basis, reviewed_output = (None, None) if args.inspect_import else stage_reviewed_routes(
        args.routes, args.routes_sha256, args.inspection, args.inspection_sha256, assets, inputs)
    write_json(assets / "inputs.json", inputs)
    if digest(checked_path(engine)) != editor_hash:
        raise ValueError("The selected Editor changed before launch.")
    verify_seed(project, inventory_bytes)
    nonce = secrets.token_hex(16) if args.standalone_player else None
    if args.standalone_player:
        require_fresh_files(project / "Player", project / "player-build-result.json", project / "player-result.json")
        inputs_hash = digest(assets / "inputs.json")
        expected_assets = expected_standalone_assets(inventory_bytes, inputs, reviewed_basis, inputs_hash)
        before_editor = check_standalone_assets(project, expected_assets)

        def verify_sources():
            verify_seed(project, inventory_bytes)
            for path, expected in ((engine, editor_hash), (args.routes, args.routes_sha256),
                                   (args.inspection, args.inspection_sha256)):
                if digest(checked_path(path)) != expected:
                    raise RuntimeError(f"The exact standalone qualification source changed: {path.name}.")
            return check_standalone_assets(project, expected_assets, before_editor)
    run(editor_command(engine, project, evidence / "editor.log", nonce=nonce), project, evidence / "launcher.log",
        args.timeout_seconds)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True, timeout=5).strip()
    if args.standalone_player:
        report, standalone = qualify_standalone(project, evidence, inputs, reviewed_basis, reviewed_output, nonce,
                                                args.player_timeout_seconds, verify_sources)
        write_json(evidence / "qualification.json", {"revision": revision, "editorSha256": editor_hash,
                                                      "observations": report, "standalone": standalone})
        print(f"PASS: Unity native Windows player synthetic qualification in {evidence}")
        return
    report = bounded_json(checked_path(project / "qualification-result.json"))
    verify_seed(project, inventory_bytes)
    checks = {"actual-glb-import"}
    if not args.inspect_import:
        checks.update(PLAYBACK_CHECKS)
    if (report.get("schemaVersion") != "bubo-unity-performance-editor/v3" or report.get("status") != "passed"
            or report.get("inputs") != inputs or report.get("editorVersion") != version or digest(engine) != editor_hash
            or set(report.get("checks", [])) != checks):
        raise RuntimeError("Missing evidence for this exact Unity Editor, import and fixture.")
    basis = report.get("bindingBasis")
    verify_basis(basis, inputs)
    output = verify_imported_output(report.get("importedOutput"), basis["importedOutputSha256"], require_body=not args.inspect_import)
    if ((reviewed_basis is not None and (basis != reviewed_basis or output != reviewed_output))
            or digest(checked_path(assets / "performance.glb.meta")) != basis["glbMetaSha256"]):
        raise RuntimeError("The actual Editor import differs from the independently reviewed basis.")
    verify_staged_inputs(assets, inputs)
    if not args.inspect_import:
        validate_playback(report)
    write_json(evidence / "qualification.json", {"revision": revision, "editorSha256": editor_hash, "observations": report})
    print(f"PASS: Unity Editor synthetic {inputs['mode']} in {evidence}")


if __name__ == "__main__":
    main()
