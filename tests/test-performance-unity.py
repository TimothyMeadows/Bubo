"""Run Unity Editor qualification with an existing offline GLB importer and synthetic package."""

import argparse
import hashlib
import json
import math
import os
import re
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
    parser.add_argument("--inspect-import", action="store_true", help="Inspect the actual import before choosing explicit routes")
    parser.add_argument("--timeout-seconds", type=int, default=240, help="Bounded Editor runtime between 60 and 1800 seconds")
    args = parser.parse_args()
    review = (args.routes, args.routes_sha256, args.inspection, args.inspection_sha256)
    if (not SHA.fullmatch(args.package_sha256) or (args.inspect_import and any(review)) or
            (not args.inspect_import and (not all(review) or not SHA.fullmatch(args.routes_sha256)
                                          or not SHA.fullmatch(args.inspection_sha256)))):
        parser.error("Supply the exact package digest and either --inspect-import or both reviewed routes and inspection with their digests.")
    if not 60 <= args.timeout_seconds <= 1800:
        parser.error("The Editor timeout must be between 60 and 1800 seconds.")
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
    inputs = {"mode": "inspect" if args.inspect_import else "playback", "editorVersion": version, "editorSha256": editor_hash,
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
    run([str(engine), "-batchmode", "-noUpm", "-disable-assembly-updater", "-projectPath", str(project),
         "-executeMethod", "Bubo.Performance.UnityQualification.UnityPerformanceQualification.Execute",
         "-logFile", str(evidence / "editor.log")], project, evidence / "launcher.log", args.timeout_seconds)
    report = bounded_json(checked_path(project / "qualification-result.json"))
    verify_seed(project, inventory_bytes)
    checks = {"actual-glb-import"}
    if not args.inspect_import:
        checks.update({"split-primitive-deltas", "baked-neutral-and-peak-morphs", "two-independent-actors", "body-root-hand-prop",
                       "competing-body-jaw", "signed-jaw",
                       "decoded-audio-clock", "pause", "resume", "seek", "interrupt", "actor-retirement-and-rebind"})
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
    for file, key in (("performance.glb", "glbSha256"), ("curves.json", "curvesSha256"), ("diagnostic.wav", "audioSha256"),
                      ("seed-inventory.json", "seedSha256"),
                      ("PerformanceFaceDriver.cs", "driverSha256"), (TEST.name, "fixtureSha256"),
                      (SNAPSHOT.name, "snapshotSha256"), ("routes.json", "routesSha256")):
        if inputs[key] and digest(checked_path(assets / file)) != inputs[key]:
            raise RuntimeError(f"The Editor changed its admitted qualification input: {file}.")
    if not args.inspect_import:
        validate_playback(report)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True, timeout=5).strip()
    write_json(evidence / "qualification.json", {"revision": revision, "editorSha256": editor_hash, "observations": report})
    print(f"PASS: Unity Editor synthetic {inputs['mode']} in {evidence}")


if __name__ == "__main__":
    main()
