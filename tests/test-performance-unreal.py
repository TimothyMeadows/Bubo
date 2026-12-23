#!/usr/bin/env python3
"""Stage the synthetic Unreal fixture or run it with an explicitly selected offline editor."""
import argparse
import hashlib
import importlib.util
import json
import math
import os
from pathlib import Path
import re
import secrets
import stat
import subprocess
import sys

TESTS = Path(__file__).resolve().parent
ROOT = TESTS.parent
SOURCE = TESTS / "performance-unreal"
ENGINES = ROOT / "resources/model-to-performance/engines"
NAME = "BuboPerformanceFixture"
TEST_NAME = "Bubo.Performance.ImportedActor"
INPUTS = "BuboPerformanceInput"
PLAYER_AUDIO_NAME = "BuboFixtureTone.wav"
PLAYER_AUDIO_ASSET = "BuboFixtureTone.uasset"
PLAYER_AUDIO_CLOCK = {"object": "/Game/BuboFixtureTone.BuboFixtureTone", "rate": 24000,
                      "frames": 50500, "playableStart": 1200, "playableEnd": 49200}
CONTENT_SUFFIXES = {".uasset", ".uexp", ".ubulk", ".uptnl"}
SAFE_NAME = re.compile(r"[A-Za-z0-9_]+\Z")
SAFE_PATH = re.compile(r"/Game/(?:[A-Za-z0-9_]+/)*([A-Za-z0-9_]+)\.\1\Z")
SAFE_CONTENT = re.compile(r"(?:[A-Za-z0-9_]+/)*[A-Za-z0-9_]+\.[a-z]+\Z")
HEX = re.compile(r"[0-9a-f]{64}\Z")
VERSION = re.compile(r"5\.6\.[0-9]{1,2}\Z")
FIXTURE_FILES = (
    "BuboPerformanceFixture.uproject",
    "Source/BuboPerformanceFixtureEditor.Target.cs",
    "Source/BuboPerformanceFixture/BuboPerformanceFixture.Build.cs",
    "Source/BuboPerformanceFixture/ImportedActor.cpp",
)
RECEIVER_FILES = ("BuboPerformanceFaceComponent.h", "BuboPerformanceFaceComponent.cpp")
CONVERTER_FILES = {"converterSha256": "engines/export-native-curves.py",
                   "converterSupportSha256": "blender/performance_glb.py"}
EXPECTED_ROUTES = {
    ("blink.left", 10, "SmithFace", "BlinkLeft", 0, 0),
    ("blink.left", 10, "SmithFace", "BlinkLeft", 1, 0),
    ("blink.right", 10, "SmithFace", "BlinkRight", 0, 1),
    ("blink.right", 10, "SmithFace", "BlinkRight", 1, 1),
    ("jaw.open", 2, "Jaw", "Jaw", None, None),
}
# Share the guarded staging and native process ports with the existing Unity fixture.
sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("performance_qualification_staging", TESTS / "test-performance-unity.py")
staging = importlib.util.module_from_spec(spec)
spec.loader.exec_module(staging)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def canonical(value):
    return (json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False) + "\n").encode("ascii")


def sha(value):
    return hashlib.sha256(value).hexdigest()


def strict_pairs(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate JSON field: {key}")
        result[key] = value
    return result


def strict_json(path, limit=1024 * 1024):
    path = staging.checked_path(path)
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    require(len(data) <= limit, f"Oversized fixture JSON: {path.name}")
    return json.loads(data, object_pairs_hook=strict_pairs)


def inventory_entry(entry, relative, info):
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    with os.fdopen(os.open(entry, flags), "rb") as stream:
        opened = os.fstat(stream.fileno())
        require(staging.file_stamp(info) == staging.file_stamp(opened), f"Content changed before hashing: {relative}")
        remaining = info.st_size
        hasher = hashlib.sha256()
        while remaining:
            chunk = stream.read(min(remaining, 1024 * 1024))
            require(chunk, f"Content was truncated while hashing: {relative}")
            remaining -= len(chunk)
            hasher.update(chunk)
        held = os.fstat(stream.fileno())
        require(not stream.read(1) and staging.file_stamp(opened) == staging.file_stamp(held)
                and opened.st_ctime_ns == held.st_ctime_ns, f"Content changed while hashing: {relative}")
    current = staging.checked_path(entry).stat()
    require(staging.file_stamp(current) == staging.file_stamp(info) and current.st_ctime_ns == info.st_ctime_ns,
            f"Content was replaced while hashing: {relative}")
    return {"path": relative, "bytes": info.st_size, "sha256": hasher.hexdigest()}


def inspect_content(root):
    root = staging.checked_path(root, directory=True)
    pending = [root]
    rows = []
    aliases = set()
    total = 0
    entry_count = 0
    while pending:
        for entry in pending.pop().iterdir():
            entry_count += 1
            require(entry_count <= 4096, "Imported Content has too many files or directories.")
            info = entry.lstat()
            require(not entry.is_symlink() and not getattr(info, "st_file_attributes", 0)
                    & stat.FILE_ATTRIBUTE_REPARSE_POINT, "Imported Content contains a link.")
            relative = entry.relative_to(root).as_posix()
            require(len(relative) <= 180 and relative.lower() not in aliases,
                    "Imported Content contains a path alias or oversized name.")
            aliases.add(relative.lower())
            if stat.S_ISDIR(info.st_mode):
                require(SAFE_NAME.fullmatch(entry.name), "Invalid imported Content directory name.")
                pending.append(entry)
                continue
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1
                    and SAFE_CONTENT.fullmatch(relative) and entry.suffix in CONTENT_SUFFIXES,
                    f"Unexpected imported Content file: {relative}")
            total += info.st_size
            require(0 < info.st_size <= 64 * 1024 * 1024 and total <= 256 * 1024 * 1024,
                    "Imported Content exceeds the byte budget.")
            rows.append(inventory_entry(staging.checked_path(entry), relative, info))
    require(rows, "Imported Content is empty.")
    return sorted(rows, key=lambda row: row["path"])


def stage_content(source, target, expected):
    inventory = inspect_content(source)
    require(sha(canonical(inventory)) == expected, "Imported Content differs from its reviewed inventory.")
    for row in inventory:
        staging.copy_file(source / row["path"], target / row["path"], row["bytes"])
    require(inventory == inspect_content(target) == inspect_content(source),
            "Imported Content changed during staging.")
    return inventory


def unit_vector(value, size):
    return (isinstance(value, list) and len(value) == size
            and all(type(x) in (int, float) and math.isfinite(x) and abs(x) <= 1.000001 for x in value)
            and abs(sum(x * x for x in value) - 1) < 1e-5)


def route_identity(route):
    return (route.get("id"), route.get("node"), route.get("nodeName"), route.get("name"),
            route.get("primitive"), route.get("targetIndex"))


def validate_routes(receipt, package_hash, glb_hash, asset_hash, converted, content):
    keys = {"schemaVersion", "engineVersion", "packageSha256", "glbSha256", "contentSha256",
            "mesh", "body", "root", "hand", "prop", "routes"}
    require(type(receipt) is dict and set(receipt) == keys and receipt["schemaVersion"] == "bubo-unreal-routes/v1",
            "Unexpected Unreal route receipt schema.")
    require(type(receipt["engineVersion"]) is str and VERSION.fullmatch(receipt["engineVersion"]),
            "Verify an exact Unreal Engine 5.6 patch version.")
    require((receipt["packageSha256"], receipt["glbSha256"], receipt["contentSha256"])
            == (package_hash, glb_hash, asset_hash), "The Unreal route receipt has stale inputs.")
    files = {row["path"] for row in content}
    for identity in (receipt["mesh"], receipt["body"]):
        require(type(identity) is str and SAFE_PATH.fullmatch(identity)
                and identity[6:].rsplit(".", 1)[0] + ".uasset" in files,
                "Unreal asset object path is missing from reviewed Content.")
    require(receipt["mesh"] != receipt["body"] and receipt["body"].endswith("/ForgeIdle.ForgeIdle"),
            "Use the distinct imported ForgeIdle body animation.")
    bones = (receipt["root"], receipt["hand"], receipt["prop"])
    require(all(type(bone) is str and SAFE_NAME.fullmatch(bone) for bone in bones)
            and len({bone.lower() for bone in bones}) == 3, "Root, hand and prop bindings must be distinct.")
    routes = receipt["routes"]
    require(type(routes) is list and len(routes) == 5 and len(converted["channels"]) == 5,
            "Use the five exact source bindings from the split-face fixture.")
    primitive_sections = {}
    morph_slots = {}
    identities = []
    for route, channel in zip(routes, converted["channels"], strict=True):
        require(type(route) is dict and type(route.get("node")) is int
                and type(route.get("importedTarget")) is str and SAFE_NAME.fullmatch(route["importedTarget"]),
                "Invalid native target or source node in route.")
        identity = route_identity(route)
        require(identity == route_identity(channel), "Unreal route differs from the exact source binding.")
        identities.append(identity)
        base = {"id", "node", "nodeName", "name", "importedTarget"}
        if channel["kind"] == "boneRotation":
            require(set(route) == base | {"importedBoneRest", "axialBasis", "jawAxis"}
                    and all(unit_vector(route[key], 4) for key in ("importedBoneRest", "axialBasis"))
                    and unit_vector(route["jawAxis"], 3)
                    and route["importedTarget"].lower() not in {bone.lower() for bone in bones},
                    "Invalid or protected imported jaw binding.")
            continue
        require(set(route) == base | {"primitive", "targetIndex", "section"}
                and all(type(route[key]) is int and 0 <= route[key] < 128
                        for key in ("primitive", "targetIndex", "section")), "Invalid split morph section binding.")
        primitive = route["primitive"]
        section = route["section"]
        require(primitive_sections.setdefault(primitive, section) == section,
                "Unreal routes for one primitive disagree on its section.")
        target = route["importedTarget"].lower()
        require(morph_slots.setdefault(target, route["id"]) == route["id"],
                "An imported morph target is reused by opposing controls.")
    require(set(identities) == EXPECTED_ROUTES and len(set(primitive_sections.values())) == 2,
            "Expected two distinct imported mesh sections and five exact fixture routes.")


def get_tool_paths(engine, expected_version):
    engine = staging.checked_path(engine, directory=True)
    version = strict_json(engine / "Build/Build.version", 65_536)
    require(".".join(str(version[key]) for key in ("MajorVersion", "MinorVersion", "PatchVersion"))
            == expected_version, "The selected Unreal Engine installation differs from the reviewed patch.")
    editor = staging.checked_path(engine / "Binaries/Win64/UnrealEditor-Cmd.exe")
    ubt = staging.checked_path(engine / "Binaries/DotNET/UnrealBuildTool/UnrealBuildTool.exe")
    return editor, ubt


def fixed_file_digest(path):
    path = staging.checked_path(path)
    info = path.stat()
    require(info.st_nlink == 1 and 0 < info.st_size <= 256 * 1024, f"Linked or oversized fixture file: {path}")
    return inventory_entry(path, path.name, info)["sha256"]


def fixture_source_digest(project):
    paths = FIXTURE_FILES + tuple(f"Source/{NAME}/{name}" for name in RECEIVER_FILES)
    source = staging.checked_path(project / "Source", directory=True)
    module = staging.checked_path(source / NAME, directory=True)
    require({p.name for p in source.iterdir()} == {NAME, f"{NAME}Editor.Target.cs"}
            and {p.name for p in module.iterdir()} == {Path(p).name for p in paths if Path(p).parent.name == NAME},
            "Unexpected staged Unreal Source inventory.")
    return sha(canonical({path: fixed_file_digest(project / path) for path in paths}))


def converter_digests():
    return {key: fixed_file_digest(ENGINES.parent / path) for key, path in CONVERTER_FILES.items()}


def verify_converter_digests(basis):
    require(converter_digests() == {key: basis[key] for key in CONVERTER_FILES},
            "The shared native converter or its GLB reader changed during qualification.")


def convert_package(package, expected, curves, log):
    identity = converter_digests()
    converter = ENGINES.parent / CONVERTER_FILES["converterSha256"]
    staging.run([sys.executable, "-I", "-B", str(converter), "--package", str(package),
                 "--package-sha256", expected, "--output", str(curves)], ROOT, log, 60)
    verify_converter_digests(identity)
    return identity


def stage_inputs(args, output, *, player_audio=False):
    project = output / "project"
    project.mkdir()
    package = output / "portable"
    sealed = staging.stage_package(staging.checked_path(args.package, directory=True), package, args.package_sha256)
    glb_hash = sealed["glb"]["sha256"]
    content = stage_content(staging.checked_path(args.content, directory=True),
                            project / "Content", args.content_sha256)
    require(not player_audio or any(row["path"] == PLAYER_AUDIO_ASSET for row in content),
            "Cooked-player qualification requires the reviewed BuboFixtureTone SoundWave in Content.")
    (output / "content-inventory.json").write_bytes(canonical(content))

    inputs = project / INPUTS
    inputs.mkdir()
    curves = inputs / "curves.json"
    conversion_source = convert_package(package, args.package_sha256, curves, output / "converter.log")
    converted = strict_json(curves, 8 * 1024 * 1024)
    require(converted["schemaVersion"] == "hephaera-performance-native-curves/v1"
            and converted["packageSha256"] == args.package_sha256,
            "The shared native conversion returned a different source package.")
    for name in FIXTURE_FILES:
        staging.copy_file(SOURCE / name, project / name, 65_536)
    for name in RECEIVER_FILES:
        staging.copy_file(ENGINES / "unreal" / name, project / "Source" / NAME / name, 65_536)
    receipt_file = inputs / "routes.json"
    staging.copy_file(args.routes, receipt_file, 65_536)
    require(staging.digest(receipt_file) == args.routes_sha256, "The Unreal route receipt differs from its reviewed digest.")
    receipt = strict_json(receipt_file, 65_536)
    validate_routes(receipt, args.package_sha256, glb_hash, args.content_sha256, converted, content)
    staging.copy_file(package / "performance.glb", inputs / "performance.glb", 64 * 1024 * 1024)
    basis = {
        "engineVersion": receipt["engineVersion"],
        "packageSha256": args.package_sha256,
        "contentSha256": args.content_sha256,
        "fixtureSourceSha256": fixture_source_digest(project),
        **conversion_source,
        "routesSha256": args.routes_sha256,
        "curvesSha256": staging.digest(curves),
        "glbSha256": glb_hash,
        "rigFingerprint": converted["rigFingerprint"],
        "clip": converted["clip"],
        "mesh": receipt["mesh"],
        "body": receipt["body"],
        "root": receipt["root"],
        "hand": receipt["hand"],
        "prop": receipt["prop"],
    }
    if player_audio:
        wav = inputs / PLAYER_AUDIO_NAME
        staging.stage_wav(wav)
        basis["audio"] = PLAYER_AUDIO_CLOCK | {"sha256": staging.digest(wav)}
    staging.write_json(inputs / "basis.json", basis)
    return project, basis, content


def close_number(value, expected, tolerance=0.001):
    return (type(value) in (int, float) and math.isfinite(value) and abs(value - expected) <= tolerance)


def counters_match(report, expected):
    return all(type(report.get(key)) is int and report[key] == value for key, value in expected.items())


def verify_editor_report(automation, native, basis, nonce):
    cases = automation.get("tests")
    require(type(cases) is list and len(cases) == 1 and type(cases[0]) is dict
            and cases[0].get("fullTestPath") == TEST_NAME and cases[0].get("state") == "Success"
            and counters_match(automation, {"succeeded": 1, "succeededWithWarnings": 0,
                                            "failed": 0, "notRun": 0, "inProcess": 0})
            and counters_match(cases[0], {"errors": 0, "warnings": 0}),
            "The named Unreal automation test did not complete successfully.")
    entries = cases[0].get("entries")
    require(type(entries) is list and all(type(entry) is dict and type(entry.get("event")) is dict
                                         and entry["event"].get("type") == "Info" for entry in entries),
            "The Unreal automation report contains malformed events, warnings or errors.")
    require(native.get("schemaVersion") == "bubo-unreal-editor-qualification/v1" and native.get("nonce") == nonce
            and native.get("basis") == basis, "Unreal observation belongs to a different launch or source.")
    measures = native.get("observations")
    require(isinstance(measures, dict)
            and all(measures.get(key) is True for key in
                    ("sourceImportVerified", "twoActors", "sectionDeltas", "bodyPreserved",
                     "unbound", "bodyPreservedAfterUnbind")),
            "Missing Unreal imported actor observations.")
    if "audio" in basis:
        require(measures.get("audioImportVerified") is True,
                "The imported SoundWave lacks exact source PCM verification.")
    for key, expected in {"leftPeak": 0.825, "rightPeak": 0.16, "otherLeft": 0.075, "otherRight": 0.0,
                          "leftMid": 0.45, "rightMid": 0.08, "leftReset": 0.075, "rightReset": 0.0,
                          "jawRadians": 0.3}.items():
        require(close_number(measures.get(key), expected), f"Unexpected Unreal measurement: {key}")
    path = measures.get("propAttachmentPath")
    require(type(path) is list and 2 <= len(path) <= 128
            and all(type(name) is str and SAFE_NAME.fullmatch(name) for name in path),
            "The imported prop has no measured attachment path.")
    identities = [name.lower() for name in path]
    require(identities[0] == basis["prop"].lower() and identities[-1] == basis["hand"].lower()
            and basis["root"].lower() not in identities and len(set(identities)) == len(identities),
            "The imported prop attachment does not descend from the reviewed hand.")
    for key in ("handMotionCm", "propMotionCm"):
        motion = measures.get(key)
        require(type(motion) in (int, float) and math.isfinite(motion) and 0.01 < motion < 5000,
                f"The imported body animation did not produce bounded movement for {key}.")


def editor_command(editor, descriptor, report, nonce, basis_hash, engine_hashes):
    require(not any(char in str(report) for char in '\"\r\n'), "The report path cannot be quoted for Unreal.")
    prefix = subprocess.list2cmdline([str(editor), str(descriptor), "-unattended", "-nosplash", "-NoSound", "-NullRHI",
                                      "-nop4", "-stdout", "-FullStdOutLogOutput", "-ddc=noshared"])
    # Unreal parses quoted parameter values from the raw Windows command line.
    flags = [f'-ExecCmds="Automation RunTests {TEST_NAME}"', '-TestExit="Automation Test Queue Empty"',
             f'-ReportExportPath="{report}"', f"-BuboNonce={nonce}", f"-BuboBasisSha256={basis_hash}",
             f"-BuboEditorSha256={engine_hashes['editorSha256']}", f"-BuboUbtSha256={engine_hashes['ubtSha256']}"]
    return " ".join([prefix, *flags])


def execute_editor(args, output, project, basis, content, editor, ubt):
    descriptor = project / (NAME + ".uproject")
    inputs = project / INPUTS
    input_hashes = {p.name: staging.digest(p) for p in inputs.iterdir()}
    engine_hashes = {"editorSha256": staging.digest(editor), "ubtSha256": staging.digest(ubt)}
    basis = basis | engine_hashes
    nonce = secrets.token_hex(16)
    budget = args.timeout
    verify_converter_digests(basis)
    require(basis["fixtureSourceSha256"] == fixture_source_digest(project),
            "Staged Unreal Source changed before build.")
    staging.run([str(ubt), NAME + "Editor", "Win64", "Development",
                 f"-Project={descriptor}", "-NoHotReloadFromIDE", "-NoUBTMakefiles", "-WaitMutex"],
                project, output / "build.log", budget)
    require(content == inspect_content(project / "Content")
            and basis["fixtureSourceSha256"] == fixture_source_digest(project)
            and input_hashes == {p.name: staging.digest(staging.checked_path(p)) for p in inputs.iterdir()},
            "The Unreal build changed fixture inputs.")
    report = output / "automation"
    report.mkdir()
    staging.run(editor_command(editor, descriptor, report, nonce, input_hashes["basis.json"], engine_hashes),
                project, output / "editor.log", budget)
    strict_basis = strict_json(inputs / "basis.json") | engine_hashes
    require(strict_basis == basis and content == inspect_content(project / "Content")
            and basis["fixtureSourceSha256"] == fixture_source_digest(project)
            and input_hashes == {p.name: staging.digest(staging.checked_path(p)) for p in inputs.iterdir()}
            and engine_hashes == {"editorSha256": staging.digest(editor), "ubtSha256": staging.digest(ubt)},
            "Unreal qualification inputs or tools changed during execution.")
    native = strict_json(project / "Saved/BuboPerformanceObservation.json", 65_536)
    verify_editor_report(strict_json(report / "index.json"), native, basis, nonce)
    verify_converter_digests(basis)
    staging.write_json(output / "qualification.json", native)
    return native


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--content", type=Path, help="reviewed imported Unreal Content directory")
    parser.add_argument("--inspect-content", action="store_true", help="print the dry-run inventory and digest")
    parser.add_argument("--content-sha256")
    parser.add_argument("--package", type=Path)
    parser.add_argument("--package-sha256")
    parser.add_argument("--routes", type=Path)
    parser.add_argument("--routes-sha256")
    parser.add_argument("--output", type=Path)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--prepare-only", action="store_true")
    modes.add_argument("--engine", type=Path, help="existing Unreal 5.6 Engine directory for Win64 Editor mode")
    parser.add_argument("--timeout", default=900, type=int)
    args = parser.parse_args()

    try:
        require(args.content is not None, "--content is required.")
        if args.inspect_content:
            require(not args.prepare_only and args.engine is None, "--inspect-content runs by itself.")
            rows = inspect_content(args.content)
            print(json.dumps({"sha256": sha(canonical(rows)), "files": rows}, indent=2))
            return 0
        require(args.prepare_only or args.engine is not None, "Select --prepare-only or an existing --engine.")
        require(args.prepare_only or os.name == "nt", "The opted-in Unreal Editor fixture targets Win64.")
        require(all(path is not None for path in (args.package, args.routes, args.output))
                and all(value and HEX.fullmatch(value)
                        for value in (args.content_sha256, args.package_sha256, args.routes_sha256)),
                "Provide Content, portable package, routes, output and their exact reviewed digests.")
        require(10 <= args.timeout <= 1800, "Use a native timeout between 10 and 1800 seconds per phase.")
        output = Path(os.path.abspath(args.output))
        staging.checked_path(output.parent, directory=True)
        require(all(not output.is_relative_to(staging.checked_path(path, directory=True))
                    for path in (args.content, args.package, args.engine) if path is not None),
                "Output must remain outside source inputs and the engine installation.")
        output.mkdir()
        project, basis, content = stage_inputs(args, output)
        if args.prepare_only:
            print(f"PREPARED synthetic Unreal fixture: {project}; editor and device checks not run.")
            return 0
        editor, ubt = get_tool_paths(args.engine, basis["engineVersion"])
        execute_editor(args, output, project, basis, content, editor, ubt)
        print(f"PASS Unreal Editor imported synthetic actor: {output / 'qualification.json'}")
        return 0
    except (AttributeError, KeyError, OSError, RuntimeError, subprocess.TimeoutExpired, TypeError, ValueError) as error:
        print(f"Unreal qualification incomplete: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
