"""Build and qualify a disposable UE 5.6 Win64 cooked performance fixture."""

import argparse
import ctypes
import importlib.util
import json
import math
import os
from pathlib import Path, PureWindowsPath
import re
import secrets
import stat
import subprocess
import sys
import tempfile


HERE = Path(__file__).resolve()
spec = importlib.util.spec_from_file_location("bubo_unreal_editor_fixture", HERE.with_name("test-performance-unreal.py"))
unreal = importlib.util.module_from_spec(spec)
spec.loader.exec_module(unreal)
staging = unreal.staging
require = unreal.require
NAME = unreal.NAME
NONCE = re.compile(r"[0-9a-f]{32}\Z")
WINDOWS_TOOL_PATH = re.compile(r"[A-Za-z]:\\[A-Za-z0-9._ \\-]+\Z")
PLAYER_SCHEMA = "bubo-unreal-player-qualification/v1"
PLAYER_SOURCE = unreal.SOURCE / "player"
PLAYER_FILES = (
    f"Source/{NAME}.Target.cs", f"Source/{NAME}/BuboCookedPerformanceMode.h",
    f"Source/{NAME}/BuboCookedPerformanceMode.cpp", f"Source/{NAME}/CookedFaceProbe.h",
    f"Source/{NAME}/CookedFaceProbe.cpp", "Config/DefaultEngine.ini", "Config/DefaultGame.ini",
)
PLAYER_BINARY = f"Windows/{NAME}/Binaries/Win64/{NAME}.exe"
COOKED_PAYLOAD = f"Windows/{NAME}/Content/Paks/"
PROJECT_INPUT_FILES = ("basis.json", "curves.json", "routes.json", "performance.glb", "BuboFixtureTone.wav")
RUNTIME_INPUT_FILES = ("basis.json", "curves.json", "routes.json")
MAX_ARCHIVE_ENTRIES = 8192
MAX_ARCHIVE_BYTES = 8 * 1024**3
MAX_PROJECT_INPUTS = 80 * 1024**2


def file_identity(path, maximum, *, architecture=None, minimum=1):
    with staging.held_player_file(path, maximum, minimum=minimum) as (stream, stamp):
        if architecture is not None:
            require(staging.pe_architecture(stream) == architecture, f"Expected an actual inner Win64 x64 executable: {path.name}.")
            stream.seek(0)
        identity = {"sha256": staging.bounded_digest(stream, stamp.st_size), "bytes": stamp.st_size}
    return identity, staging.physical_stamp(stamp)


def tree_snapshot(root, maximum_entries, maximum_bytes, *, exact_files=None, executable=None):
    root = staging.checked_path(root, directory=True)
    files = {}
    directories = {".": staging.physical_stamp(root.lstat())}
    owners = {}
    remaining = maximum_bytes
    for name, path, info in staging.physical_tree(root, maximum_entries):
        if stat.S_ISDIR(info.st_mode):
            directories[name] = staging.physical_stamp(info)
            continue
        if exact_files is not None:
            require(name in exact_files, f"Unexpected Unreal staged file: {name}.")
        identity, owner = file_identity(path, remaining, architecture="x64" if name == executable else None,
                                        minimum=int(exact_files is not None or name == executable))
        require(owner == staging.physical_stamp(info), f"Unreal file changed before inventory verification: {name}.")
        files[name], owners[name] = identity, owner
        remaining -= identity["bytes"]
    if exact_files is not None:
        require(set(files) == set(exact_files), "The Unreal project or runtime input inventory is incomplete.")
    for name, owner in {**owners, **directories}.items():
        path = staging.checked_path(root / name, directory=name in directories)
        require(staging.physical_stamp(path.lstat()) == owner, f"Unreal inventory changed during verification: {name}.")
    return {"files": dict(sorted(files.items())), "directories": sorted(directories)}, (owners, directories)


def snapshot_archive(directory):
    inventory, owners = tree_snapshot(directory, MAX_ARCHIVE_ENTRIES, MAX_ARCHIVE_BYTES, executable=PLAYER_BINARY)
    files = inventory["files"]
    require(PLAYER_BINARY in files, "No actual inner Win64 game executable in the cooked archive.")
    data = {name[len(COOKED_PAYLOAD):]: entry["bytes"] for name, entry in files.items() if name.startswith(COOKED_PAYLOAD)
            and "/" not in name[len(COOKED_PAYLOAD):]}
    pak = {name[:-4] for name in data if name.endswith(".pak")}
    toc = {name[:-5] for name in data if name.endswith(".utoc")}
    stores = {name[:-5] for name in data if name.endswith(".ucas")}
    require(pak and toc == stores and all(size > 0 for name, size in data.items()
                                         if name.endswith((".pak", ".utoc", ".ucas"))),
            "The cooked game archive is missing a package or has incomplete IoStore pairs.")
    return inventory, owners


def source_inventory(project):
    expected = unreal.FIXTURE_FILES + tuple(f"Source/{NAME}/{name}" for name in unreal.RECEIVER_FILES) + PLAYER_FILES
    source = tuple(name.removeprefix("Source/") for name in expected if name.startswith("Source/"))
    config = tuple(name.removeprefix("Config/") for name in expected if name.startswith("Config/"))
    allowed_roots = {"Binaries", "Config", "Content", "DerivedDataCache", "Intermediate", "Saved", "Source",
                     unreal.INPUTS, f"{NAME}.uproject"}
    require(all(entry.name in allowed_roots for entry in project.iterdir()), "Unexpected Unreal project build input.")
    for name in ("Content", unreal.INPUTS, "Binaries", "DerivedDataCache", "Intermediate", "Saved"):
        if os.path.lexists(project / name):
            staging.checked_path(project / name, directory=True)
    return {
        "descriptor": file_identity(project / f"{NAME}.uproject", 65_536),
        "source": tree_snapshot(project / "Source", 64, 8 * 1024 * 1024, exact_files=source),
        "config": tree_snapshot(project / "Config", 16, 512 * 1024, exact_files=config),
    }


def stage_player_sources(project):
    # Room to change the fixture remains in the disposable project.
    for name in PLAYER_FILES:
        staging.copy_file(PLAYER_SOURCE / name, project / name, 65_536)
    return source_inventory(project)


def win_path(path):
    value = str(path)
    require(bool(WINDOWS_TOOL_PATH.fullmatch(value)) and PureWindowsPath(value).is_absolute()
            and not any(part in (".", "..") or part.rstrip(" .") != part
                        for part in PureWindowsPath(value).parts[1:]),
            "Use a direct Windows path without shell metacharacters for the selected Unreal tool and fixture.")
    return value


def system_command_processor():
    directory = ctypes.create_unicode_buffer(32768)
    length = ctypes.windll.kernel32.GetSystemDirectoryW(directory, len(directory))
    require(0 < length < len(directory), "The Windows system command processor could not be resolved.")
    return staging.checked_path(Path(directory.value) / "cmd.exe")


def system_command_identity(path):
    require(path == system_command_processor(), "Use only the Windows system command processor.")
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_ino and 0 < info.st_size <= 8 * 1024 * 1024,
            "The Windows command processor is not a valid physical system executable.")
    # Windows can hard-link this exact protected OS file into the component store.
    entry = unreal.inventory_entry(path, path.name, info)
    return {"sha256": entry["sha256"], "bytes": entry["bytes"]}, staging.physical_stamp(info)


def uat_command(cmd, tool, descriptor, archive):
    cmd, tool, descriptor, archive = map(win_path, (cmd, tool, descriptor, archive))
    prefix = subprocess.list2cmdline([cmd, "/d", "/s", "/v:off", "/c"])
    # /s strips the outer quotes. Only its fixed switches and restricted path values reach cmd.exe.
    switches = "-noP4 -unattended -targetplatform=Win64 -clientconfig=Development"
    stages = "-build -cook -stage -pak -package -archive"
    return f'{prefix} ""{tool}" BuildCookRun "-project={descriptor}" -target={NAME} {switches} {stages} "-archivedirectory={archive}""'


def player_command(player, handoff, report, log, user, nonce, basis_sha, executable_sha):
    player, handoff, report, log, user = map(win_path, (player, handoff, report, log, user))
    require(NONCE.fullmatch(nonce) and unreal.HEX.fullmatch(basis_sha) and unreal.HEX.fullmatch(executable_sha),
            "The cooked launch requires exact nonce, basis and executable identities.")
    args = [player, "-unattended", "-nosplash", "-windowed", "-ResX=800", "-ResY=600", "-stdout",
            "-FullStdOutLogOutput", f"-BuboNonce={nonce}", f"-BuboBasisSha256={basis_sha}",
            f"-BuboPlayerSha256={executable_sha}"]
    # Unreal reads path parameters from its raw Windows command line.
    return subprocess.list2cmdline(args) + f' -BuboPlayerInput="{handoff}" -BuboResult="{report}" -abslog="{log}" -UserDir="{user}"'


def verify_editor_audio(checked, staged_basis, project):
    audio = staged_basis["audio"]
    staged = file_identity(project / unreal.INPUTS / "BuboFixtureTone.wav", 110_000)[0]
    require(isinstance(checked, dict) and checked.get("schemaVersion") == "bubo-unreal-editor-qualification/v1"
            and all(checked["basis"].get(key) == value for key, value in staged_basis.items())
            and audio == {**unreal.PLAYER_AUDIO_CLOCK, "sha256": staged["sha256"]}
            and checked.get("observations", {}).get("audioImportVerified") is True,
            "The exact Editor import did not verify the declared SoundWave and its originating PCM bytes.")


def validate_player(report, basis, nonce, basis_sha, executable_sha):
    expected = {"schemaVersion": PLAYER_SCHEMA, "nonce": nonce, "basisSha256": basis_sha, "executableSha256": executable_sha,
                "engineVersion": basis["engineVersion"], "platform": "Win64"}
    require(all(report.get(key) == value for key, value in expected.items()),
            "The cooked Unreal report does not identify the exact launched native player and inputs.")
    observed = report.get("observations")
    flags = ("cookedActor", "morphSections", "twoActors", "bodyPreserved", "bodyPreservedAfterUnbind", "unbound", "audioPaused",
             "audioCancelled", "staleCallbacksRejected")
    require(isinstance(observed, dict) and all(observed.get(key) is True for key in flags),
            "The native player is missing cooked actor, AudioComponent or retirement evidence.")
    expected_pose = {"leftPeak": 0.825, "rightPeak": 0.16, "otherLeft": 0.075, "otherRight": 0.0,
                     "leftMid": 0.45, "rightMid": 0.08, "leftReset": 0.075, "rightReset": 0.0, "jawRadians": 0.3}
    require(all(unreal.close_number(observed.get(key), value) for key, value in expected_pose.items()),
            "The cooked actor did not reproduce the measured facial pose.")
    props = observed.get("propAttachmentPath")
    require(type(props) is list and 2 <= len(props) <= 128
            and all(type(name) is str and unreal.SAFE_NAME.fullmatch(name) for name in props),
            "The cooked prop has no measured attachment ancestry.")
    names = [name.lower() for name in props]
    motion = (observed.get(key) for key in ("handMotionCm", "propMotionCm"))
    require(names[0] == basis["prop"].lower() and names[-1] == basis["hand"].lower()
            and basis["root"].lower() not in names and len(set(names)) == len(names)
            and all(type(value) in (int, float) and math.isfinite(value) and 0.01 < value < 5000 for value in motion),
            "The cooked player lost the imported hand motion or prop attachment.")
    clock = basis["audio"]
    values = {"audioRate": clock["rate"], "audioChannels": 1, "soundFrames": clock["frames"],
              "playableStart": clock["playableStart"], "playableEnd": clock["playableEnd"], "seekStart": 25200}
    require(unreal.counters_match(observed, values), "The cooked decoded PCM or playable interval changed.")
    advancing = observed.get("advancingSamples")
    positions = ("pauseSample", "resumedSample", "seekFirstSample", "seekSample", "cancelSample", "callbackResolutionSamples")
    require(type(advancing) is list and len(advancing) == 3 and all(type(value) is int for value in advancing)
            and all(type(observed.get(key)) is int for key in positions),
            "The cooked AudioComponent did not report bounded integer audio positions.")
    first, second, last = advancing
    pause, resume, seek_first, seek, cancel, resolution = (observed[key] for key in positions)
    elapsed = observed.get("seekElapsedMs")
    require(clock["playableStart"] < first <= clock["playableStart"] + 4800
            and first < second < last <= pause < resume < clock["playableEnd"]
            and resume - pause <= 4800 and 25199 <= seek_first <= seek and 25200 < seek <= 30000
            and type(elapsed) in (int, float) and math.isfinite(elapsed) and 0 < elapsed <= 750
            and seek <= cancel < clock["playableEnd"]
            and max(second - first, last - second) <= resolution <= 4800,
            "The cooked audio clock did not advance, pause, resume, seek and retire within the authorized interval.")


def stage_handoff(output, project, basis):
    directory = output / "player-input"
    directory.mkdir()
    for name in RUNTIME_INPUT_FILES[1:]:
        staging.copy_file(project / unreal.INPUTS / name, directory / name, 8 * 1024 * 1024)
    staging.write_json(directory / "basis.json", basis)
    snapshot = tree_snapshot(directory, 8, 9 * 1024 * 1024, exact_files=RUNTIME_INPUT_FILES)
    for name, key in (("routes.json", "routesSha256"), ("curves.json", "curvesSha256")):
        require(snapshot[0]["files"][name]["sha256"] == basis[key], "The external player handoff differs from the verified inputs.")
    return directory, snapshot


def run_player(output, archive, archive_snapshot, directory, handoff_snapshot, basis, timeout, verify_sources):
    inventory = archive_snapshot[0]
    executable_sha = inventory["files"][PLAYER_BINARY]["sha256"]
    basis_sha = handoff_snapshot[0]["files"]["basis.json"]["sha256"]
    nonce = secrets.token_hex(16)
    result, log = output / "player-result.json", output / "player.log"
    work = output / "player-work"
    work.mkdir()
    user = output / "player-user"
    user.mkdir()
    require(not any(os.path.lexists(path) for path in (result, log)), "Use fresh exterior player result and log paths.")
    verify_sources()
    require(snapshot_archive(archive) == archive_snapshot
            and tree_snapshot(directory, 8, 9 * 1024 * 1024, exact_files=RUNTIME_INPUT_FILES) == handoff_snapshot,
            "Cooked archive or player handoff changed before playback.")
    command = player_command(archive / PLAYER_BINARY, directory, result, log, user, nonce, basis_sha, executable_sha)
    staging.run(command, work, output / "player-launcher.log", timeout)
    verify_sources()
    require(snapshot_archive(archive) == archive_snapshot
            and tree_snapshot(directory, 8, 9 * 1024 * 1024, exact_files=RUNTIME_INPUT_FILES) == handoff_snapshot,
            "Cooked archive or player handoff changed during playback.")
    native, result_id, _ = staging.player_file_evidence(result, 65_536, document=True)
    validate_player(native, basis, nonce, basis_sha, executable_sha)
    return native, result_id, file_identity(log, 32 * 1024 * 1024)[0]


def verify_portable(output, basis):
    directory = output / "portable"
    inventory, _ = tree_snapshot(directory, 8, 70 * 1024 * 1024, exact_files=staging.PACKAGE)
    files = inventory["files"]
    sealed = unreal.strict_json(directory / "package.json")
    require(files["package.json"]["sha256"] == basis["packageSha256"]
            and files["performance.glb"]["sha256"] == basis["glbSha256"]
            and files["bindings.json"]["sha256"] == sealed["bindings"]["sha256"],
            "The original sealed performance handoff changed during Unreal qualification.")
    return inventory


def compile_cook_editor(ubt, project, output, timeout, verify_sources):
    descriptor = project / f"{NAME}.uproject"
    verify_sources()
    staging.run([str(ubt), NAME + "Editor", "Win64", "Development",
                 f"-Project={descriptor}", "-NoHotReloadFromIDE", "-NoUBTMakefiles", "-WaitMutex"],
                project, output / "cook-editor-build.log", timeout)
    verify_sources()


def build_cooked_archive(ubt, command, project, output, archive, args, verify_sources):
    compile_cook_editor(ubt, project, output, args.timeout, verify_sources)
    require(not os.path.lexists(archive), "Use a fresh cooked archive directory.")
    staging.run(command, project, output / "cook.log", args.cook_timeout)
    verify_sources()
    return snapshot_archive(archive)


def cook_and_run(args, output, project, basis, content, editor, ubt):
    engine = staging.checked_path(args.engine, directory=True)
    uat = staging.checked_path(engine / "Build/BatchFiles/RunUAT.bat")
    cmd = system_command_processor()
    tools = {"runUat": (uat, 256 * 1024), "editor": (editor, 512 * 1024 * 1024),
             "unrealBuildTool": (ubt, 128 * 1024 * 1024),
             "engineVersion": (engine / "Build/Build.version", 65_536)}

    def read_tools():
        return {name: file_identity(path, size) for name, (path, size) in tools.items()} | {
            "commandProcessor": system_command_identity(cmd)}

    tools_identity = read_tools()
    archive = output / "archive"
    command = uat_command(cmd, uat, project / f"{NAME}.uproject", archive)
    project_inputs = project / unreal.INPUTS
    sources_before_editor = tree_snapshot(project_inputs, 16, MAX_PROJECT_INPUTS, exact_files=PROJECT_INPUT_FILES)
    editor_evidence = output / "editor"
    editor_evidence.mkdir()
    checked = unreal.execute_editor(args, editor_evidence, project, basis, content, editor, ubt)
    verify_editor_audio(checked, basis, project)
    require(tree_snapshot(project_inputs, 16, MAX_PROJECT_INPUTS, exact_files=PROJECT_INPUT_FILES) == sources_before_editor,
            "The real Unreal Editor changed admitted project inputs.")
    editor_report = editor_evidence / "qualification.json"
    editor_identity = file_identity(editor_report, 65_536)
    require(unreal.strict_json(editor_report, 65_536) == checked, "The retained Editor receipt differs from its actual result.")
    source, portable = stage_player_sources(project), verify_portable(output, basis)

    def verify_sources():
        require(source_inventory(project) == source and verify_portable(output, basis) == portable
                and unreal.inspect_content(project / "Content") == content
                and tree_snapshot(project_inputs, 16, MAX_PROJECT_INPUTS, exact_files=PROJECT_INPUT_FILES) == sources_before_editor
                and file_identity(editor_report, 65_536) == editor_identity
                and read_tools() == tools_identity,
                "The exact Unreal source, Content, Editor evidence, package or build tools changed.")
        unreal.verify_converter_digests(basis)

    archive_snapshot = build_cooked_archive(ubt, command, project, output, archive, args, verify_sources)
    source_files = {"descriptor": source["descriptor"][0], "source": source["source"][0], "config": source["config"][0]}
    player_basis = {**checked["basis"], "editorQualificationSha256": editor_identity[0]["sha256"],
                    "cookedSourceSha256": unreal.sha(unreal.canonical(source_files)),
                    "cookedArchiveSha256": unreal.sha(unreal.canonical(archive_snapshot[0])),
                    "runUatSha256": tools_identity["runUat"][0]["sha256"]}
    directory, handoff = stage_handoff(output, project, player_basis)
    native, result_id, log = run_player(output, archive, archive_snapshot, directory, handoff,
                                        player_basis, args.player_timeout, verify_sources)
    staging.write_json(output / "qualification.json", {
        "schemaVersion": "bubo-unreal-cooked-performance-evidence/v1", "status": "passed",
        "editor": editor_identity[0], "basis": player_basis, "player": native, "playerReport": result_id, "playerLog": log,
        "archive": archive_snapshot[0], "handoff": handoff[0], "tools": {name: info[0] for name, info in tools_identity.items()},
        "scope": "synthetic cooked Win64 fixture and Unreal AudioComponent clock", "assetAcceptance": False,
    })


def write_fixture_audio(path):
    path = Path(os.path.abspath(path))
    require(path.name == "BuboFixtureTone.wav", "Name the original synthetic source BuboFixtureTone.wav.")
    staging.checked_path(path.parent, directory=True)
    with tempfile.TemporaryDirectory(prefix="bubo-tone-", dir=path.parent) as scratch:
        generated = Path(scratch) / path.name
        staging.stage_wav(generated)
        staging.copy_file(generated, path, 110_000)
    return {**unreal.PLAYER_AUDIO_CLOCK, "sha256": file_identity(path, 110_000)[0]["sha256"]}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--engine", type=Path, help="Existing UE 5.6 Engine directory with offline Win64 tools.")
    mode.add_argument("--prepare-only", action="store_true", help="Stage synthetic inputs, with no Editor, cook or device run.")
    mode.add_argument("--inspect-content", action="store_true", help="Inspect the reviewed synthetic Content candidates.")
    mode.add_argument("--write-audio", type=Path, help="Write the original synthetic BuboFixtureTone.wav to a fresh path.")
    for option in ("--content", "--package", "--routes", "--output"):
        parser.add_argument(option, type=Path)
    for option in ("--content-sha256", "--package-sha256", "--routes-sha256"):
        parser.add_argument(option)
    parser.add_argument("--timeout", type=int, default=900, help="Seconds per Editor build and import.")
    parser.add_argument("--cook-timeout", type=int, default=1800)
    parser.add_argument("--player-timeout", type=int, default=90)
    args = parser.parse_args(argv)
    try:
        if args.write_audio is not None:
            print(json.dumps(write_fixture_audio(args.write_audio), indent=2))
            return 0
        require(args.content is not None, "Provide the reviewed synthetic Content directory.")
        if args.inspect_content:
            inventory = unreal.inspect_content(args.content)
            print(json.dumps({"sha256": unreal.sha(unreal.canonical(inventory)), "files": inventory}, indent=2))
            return 0
        require(args.prepare_only or os.name == "nt", "The actual cooked Win64 fixture needs an existing Windows Unreal toolchain.")
        values = (args.content_sha256, args.package_sha256, args.routes_sha256)
        require(all(value and unreal.HEX.fullmatch(value) for value in values)
                and all(path is not None for path in (args.package, args.routes, args.output)),
                "Supply explicit Content, portable package, reviewed routes, exact digests and a fresh output.")
        require(10 <= args.timeout <= 1800 and 60 <= args.cook_timeout <= 3600 and 10 <= args.player_timeout <= 240,
                "Set bounded Editor, cook and player deadlines.")
        output = Path(os.path.abspath(args.output))
        staging.checked_path(output.parent, directory=True)
        require(all(not output.is_relative_to(staging.checked_path(path, directory=True))
                    for path in (args.content, args.package, args.engine) if path is not None),
                "Place cooked evidence outside the existing engine and the protected inputs.")
        output.mkdir()
        project, basis, content = unreal.stage_inputs(args, output, player_audio=True)
        if args.prepare_only:
            stage_player_sources(project)
            staging.write_json(output / "preparation.json", {
                "schemaVersion": "bubo-unreal-cooked-performance-preparation/v1", "status": "staged",
                "editor": "not-run", "cook": "not-run", "player": "not-run", "basis": basis,
            })
            print(f"STAGED synthetic Unreal game fixture in {project}. Editor, cook and native player were not run.")
            return 0
        editor, ubt = unreal.get_tool_paths(args.engine, basis["engineVersion"])
        cook_and_run(args, output, project, basis, content, editor, ubt)
        print(f"PASS synthetic UE 5.6 cooked Win64 player: {output / 'qualification.json'}")
        return 0
    except (AttributeError, KeyError, OSError, RuntimeError, TypeError, ValueError, OverflowError,
            subprocess.TimeoutExpired) as error:
        print(f"Unreal cooked qualification incomplete: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
