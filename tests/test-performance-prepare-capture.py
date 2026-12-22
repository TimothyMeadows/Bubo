"""Synthetic native qualification for the protected pre-init FFmpeg receiver."""

import argparse
from copy import deepcopy
from datetime import datetime, timedelta, timezone
from hashlib import sha256
import json
import os
from pathlib import Path
import platform
import stat
import re
import struct
import subprocess
from tempfile import TemporaryDirectory


ROOT = Path(__file__).resolve().parents[1]


def guard_record(attempt, index):
    diagnostics = (attempt / "decode.log").read_text().replace("stderr: ", "")
    assert re.search(rf"\[showinfo@bubo_capture_guard @ (?:0[xX])?[0-9a-fA-F]+\] n:\s+{index}\b", diagnostics)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--ffmpeg", type=Path, required=True, help="Exact existing FFmpeg 8 executable")
    parser.add_argument("--expected-cli-sha256", help="Candidate bubo.dll digest from the build receipt")
    parser.add_argument("--expected-ffmpeg-sha256", help="Independently recorded decoder executable digest")
    parser.add_argument("--validate-schema", action="store_true", help="Validate the native fixture with the installed jsonschema package")
    args = parser.parse_args()
    if bool(args.expected_cli_sha256) != bool(args.expected_ffmpeg_sha256):
        parser.error("pass both independent digest pins to bind a qualification run")
    cli, ffmpeg = args.cli.resolve(strict=True), args.ffmpeg.resolve(strict=True)
    cli_command = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    binary_hash = sha256(ffmpeg.read_bytes()).hexdigest()
    managed_cli = cli if cli.suffix == ".dll" else cli.with_name("bubo.dll")
    cli_hash = sha256(managed_cli.read_bytes()).hexdigest()
    if args.expected_ffmpeg_sha256 is not None:
        assert binary_hash == args.expected_ffmpeg_sha256, "The decoder differs from its qualification pin"
    if args.expected_cli_sha256 is not None:
        assert cli_hash == args.expected_cli_sha256, "The Bubo assembly differs from its qualification pin"
    capability = json.loads(subprocess.check_output([*cli_command, "capabilities", "--api-version", "2"], timeout=20))
    build = capability["build"]
    assert build["cliSha256"] == cli_hash
    catalog_hash = sha256((ROOT / "resources/catalog.json").read_bytes()).hexdigest()
    assert build["resourceCatalogSha256"] == catalog_hash
    validate_schema = None
    if args.validate_schema:
        from jsonschema import Draft202012Validator

        schema = json.loads((ROOT / "resources/model-to-performance/schemas/contracts.schema.json").read_bytes())
        Draft202012Validator.check_schema(schema)
        validate_schema = Draft202012Validator(schema).validate
    ffmpeg_release = subprocess.check_output([str(ffmpeg), "-version"], text=True, timeout=20).splitlines()[0]
    temporary = ROOT / ".bubo/test-temp"
    temporary.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix="prepared-capture-", dir=temporary) as folder:
        root = Path(folder)
        (root / "input").mkdir()
        original = root / "input/rotated.mov"

        def fixture_ffmpeg(*options):
            subprocess.run([str(ffmpeg), "-hide_banner", "-loglevel", "error", "-nostdin", *options],
                           check=True, capture_output=True, cwd=root, timeout=45)

        left = [bytes((255 - 9 * index, 0, 0)) for index in range(7)]
        right = [bytes((0, 0, 255 - 9 * index)) for index in range(7)]
        (root / "source.rgb").write_bytes(b"".join((a * 2 + b * 2) * 2 for a, b in zip(left, right, strict=True)))
        fixture_ffmpeg("-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "4x2", "-framerate", "20",
                       "-i", "source.rgb", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=24000:duration=0.3",
                       "-map", "0:v:0", "-map", "1:a:0", "-vf", "select='eq(n,0)+eq(n,2)+eq(n,5)',setsar=2/1",
                       "-fps_mode", "passthrough", "-c:v", "png", "-threads:v", "1", "-c:a", "pcm_s16le",
                       "-video_track_timescale", "1000", "source.mov")
        fixture_ffmpeg("-display_rotation", "90", "-i", "source.mov", "-map", "0", "-c", "copy",
                       "-video_track_timescale", "1000", "-movflags", "+faststart", str(original))

        def reference(path):
            return {"path": path, "sha256": sha256((root / path).read_bytes()).hexdigest()}

        def write(path, value):
            (root / path).write_bytes(json.dumps(value).encode())
            return reference(path)

        clip = reference("input/rotated.mov")
        clock = {"rate": 24000, "length": "24000"}
        timebase = {"numerator": 1, "denominator": 1000}
        rows = [{"pts": "0", "shot": "opening", "roi": [1, 0, 3, 4]},
                {"pts": "100", "shot": "opening", "roi": None},
                {"pts": "250", "shot": "reaction", "roi": [1, 4, 3, 8]}]
        selection_value = {"schemaVersion": "bubo-performance-capture-selection/v1",
                           "original": clip, "performer": "synthetic-selection", "videoStream": 0,
                           "width": 4, "height": 8, "timebase": timebase, "origin": "0", "offset": "0",
                           "clock": clock, "mirrored": False, "frames": [rows[2], rows[0], rows[1]]}
        selection = write("input/selection.json", selection_value)
        future = datetime.now(timezone.utc) + timedelta(minutes=15)
        consent = {"schemaVersion": "bubo-performance-capture-preparation-consent/v1", "task": "fixture",
                   "purpose": "model-to-performance", "scope": "prepare-gnm-capture", "original": clip,
                   "selection": selection, "performer": "synthetic-selection", "decoderSha256": binary_hash,
                   "expiresAt": future.astimezone(timezone(timedelta(hours=5, minutes=30))).isoformat(), "authorized": True}
        if validate_schema is not None:
            validate_schema(selection_value)
            validate_schema(consent)
        policy = write("input/style.json", {"fixture": True})
        state = ".hephaera/.cache/tasks/fixture/performance-capture"
        context = {"schemaVersion": "bubo-host-context/v1", "projectRoot": str(root), "task": "fixture",
                   "roots": {"state": state, "staging": "stage", "tools": [], "inputs": ["input"], "outputs": []},
                   "policy": {"pipeline": "BLENDER", "styleSha256": policy["sha256"], "libraries": [],
                              "engine": {"effectiveEngine": "THREEJS", "selectionSource": "default",
                                         "definitionSha256": "a" * 64, "registrySha256": "b" * 64}},
                   "tools": [{"path": str(ffmpeg), "sha256": binary_hash}],
                   "budgets": {"timeoutSeconds": 60, "maxLogBytes": 1_048_576},
                   "permissions": {"promotion": False, "provisioning": False}}

        def invoke(request_id, grant, chosen_selection=selection):
            authorization = write("input/consent.json", grant)
            chosen_clip = grant["original"]
            request_value = {"schemaVersion": "bubo-performance-request/v1", "operation": "prepare-capture", "requestId": request_id,
                             "prepareCapture": {"original": chosen_clip, "selection": chosen_selection, "authorization": authorization,
                                                "ffmpeg": str(ffmpeg)}}
            if validate_schema is not None:
                validate_schema(request_value)
            request = write("input/request.json", request_value)
            refs = [dict(chosen_clip, kind="input"), dict(chosen_selection, kind="input"), dict(authorization, kind="consent"),
                    dict(request, kind="input"), dict(policy, kind="policy")]
            host = write("context.json", dict(context, references=refs))
            run = subprocess.run([*cli_command, "model-to-performance", "prepare-capture", "--api-version", "2",
                                  "--root", str(root), "--host-context", host["path"], "--request", request["path"]],
                                 capture_output=True, text=True, timeout=90,
                                 env={**os.environ, "FFREPORT": "file=unexpected.log:level=48"},
                                 **({"umask": 0} if os.name != "nt" else {}))
            return run, json.loads(run.stdout)

        run, rejected = invoke("wrong-decoder", dict(consent, decoderSha256="0" * 64))
        assert run.returncode and "consent must authorize" in rejected["error"], rejected
        assert not (root / state / "attempts").exists()
        for case, expiry in (("offset-free", future.replace(tzinfo=None).isoformat()), ("date-only", future.date().isoformat())):
            run, rejected = invoke(case, dict(consent, expiresAt=expiry))
            assert run.returncode and "explicit UTC designator or numeric offset" in rejected["error"], rejected
            assert not (root / state / "attempts").exists(), "Ambiguous consent expiry reached decoder reservation"
        expired = datetime.now(timezone.utc) - timedelta(minutes=1)
        for offset in (0, -8):
            expiry = expired.astimezone(timezone(timedelta(hours=offset))).isoformat()
            run, rejected = invoke(f"expired-{abs(offset)}", dict(consent, expiresAt=expiry))
            assert run.returncode and "consent expired" in rejected["error"], rejected
            assert not (root / state / "attempts").exists(), "Expired consent reached decoder reservation"
        for fields in (("frames", 2, "roi"), ("videoStream",), ("mirrored",), ("timebase",),
                       ("timebase", "numerator"), ("timebase", "denominator"), ("origin",), ("offset",),
                       ("clock",), ("clock", "rate"), ("clock", "length")):
            missing = deepcopy(selection_value)
            parent = missing
            for key in fields[:-1]:
                parent = parent[key]
            del parent[fields[-1]]
            selected = write("input/incomplete-selection.json", missing)
            request_id = "missing-" + "-".join(str(field) for field in fields)
            run, rejected = invoke(request_id, dict(consent, selection=selected), selected)
            assert run.returncode and "required" in rejected["error"] and fields[-1] in rejected["error"], rejected
            assert not (root / state / "attempts").exists(), "Incomplete selection reached decoder reservation"
        run, result = invoke("rotated-fixture", consent)
        assert run.returncode == 0, (result, run.stderr)
        assert run.stderr == "", run.stderr
        output = result["data"]
        assert output["stage"] == "prepared-capture"
        for label in ("rgb", "timeline", "evidence"):
            assert reference(output[label]["path"]) == output[label]
        if os.name != "nt":
            attempt = (root / output["evidence"]["path"]).parent
            assert stat.S_IMODE(attempt.stat().st_mode) == 0o700, "The attempt must remain private with umask 000"
            for name in ("frames.rgb", "decoded-timestamps.txt", "capture.npy", "timeline.json", "decode.log",
                         "request-receipt.json", "completed.json"):
                assert stat.S_IMODE((attempt / name).stat().st_mode) == 0o600, f"{name} must remain private with umask 000"
        timeline = json.loads((root / output["timeline"]["path"]).read_bytes())
        assert timeline == {"schemaVersion": "bubo-gnm-prepared-timeline/v1", "timebase": timebase,
                            "origin": "0", "offset": "0", "mirrored": False, "frames": rows}, timeline
        npy = (root / output["rgb"]["path"]).read_bytes()
        assert npy.startswith(b"\x93NUMPY\x01\x00")
        data_start = 10 + struct.unpack_from("<H", npy, 8)[0]
        assert b"(3, 8, 4, 3)" in npy[:data_start]
        pixels = npy[data_start:]
        assert len(pixels) == 3 * 8 * 4 * 3
        # 4x2 with SAR 2:1 has a 4:1 display aspect ratio. After display rotation
        # its square-pixel content is 2x8, centered in the 4x8 prepared raster.
        black = bytes(3)
        for frame, source_index in enumerate((0, 2, 5)):
            start = frame * 8 * 4 * 3
            scanlines = [pixels[offset:offset + 12] for offset in range(start, start + 96, 12)]
            assert all(row[:3] == black and row[-3:] == black for row in scanlines), scanlines
            assert scanlines[0][3:9] == right[source_index] * 2, scanlines
            assert scanlines[-1][3:9] == left[source_index] * 2, scanlines
        receipt = json.loads((root / output["evidence"]["path"]).read_bytes())
        assert receipt["original"] == clip and receipt["audioExtracted"] is False and reference(clip["path"]) == clip
        attempt = (root / output["rgb"]["path"]).parent
        assert {file.name for file in attempt.iterdir()} == {
            "prepare.lock", "request-receipt.json", "frames.rgb", "decoded-timestamps.txt",
            "decode.log", "capture.npy", "timeline.json", "completed.json"
        }
        guard_record(attempt, 0)
        assert receipt["nativeTimeline"] == reference(receipt["nativeTimeline"]["path"])
        timestamps = (root / receipt["nativeTimeline"]["path"]).read_text().splitlines()
        assert timestamps == ["0 0 0 1/1000 96", "1 1 100 1/1000 96", "2 2 250 1/1000 96"]
        repeated, _ = invoke("rotated-fixture", consent)
        assert repeated.returncode and reference(output["evidence"]["path"]) == output["evidence"]
        boundary = root / "input/boundary.mov"
        fixture_ffmpeg("-f", "lavfi", "-i", "color=red:size=2x2:rate=100", "-frames:v", "6001",
                       "-c:v", "png", "-threads:v", "1", "-video_track_timescale", "1000", "-movflags", "+faststart", str(boundary))
        boundary_clip = reference("input/boundary.mov")
        boundary_rows = [{"pts": str(i * 10), "shot": "boundary", "roi": [0, 0, 2, 2] if i == 0 else None}
                         for i in range(6000)]
        boundary_selection = write("input/boundary-selection.json", {
            "schemaVersion": "bubo-performance-capture-selection/v1", "original": boundary_clip,
            "performer": "synthetic-selection", "videoStream": 0, "width": 2, "height": 2, "timebase": timebase,
            "origin": "0", "offset": "0", "clock": {"rate": 24000, "length": "1464000"},
            "mirrored": False, "frames": boundary_rows
        })
        run, rejected = invoke("frame-overflow", dict(consent, original=boundary_clip, selection=boundary_selection), boundary_selection)
        assert run.returncode and "fewer or more frames" in rejected["error"], (rejected, run.stderr)
        excess = root / state / "attempts" / "frame-overflow"
        assert (excess / "frames.rgb").stat().st_size == 6000 * 2 * 2 * 3
        guard_record(excess, 1)
        assert not (excess / "completed.json").exists() and not (excess / "capture.npy").exists()
        (root / "input/broken.mov").write_bytes(b"Invalid synthetic MOV. No private content.")
        broken = reference("input/broken.mov")
        broken_selection = write("input/broken-selection.json", dict(selection_value, original=broken))
        bad, rejected = invoke("decoder-error", dict(consent, original=broken, selection=broken_selection), broken_selection)
        assert bad.returncode and "protected native decoder exited" in rejected["error"], (rejected, bad.stderr)
        assert bad.stderr.splitlines() == [rejected["error"]] and str(root) not in rejected["error"]
        private_log = root / state / "attempts/decoder-error/decode.log"
        assert private_log.is_file() and private_log.stat().st_size
    print(json.dumps({"platform": platform.system(), "architecture": platform.machine(), "build": build,
                      "publishedSchemaValidated": validate_schema is not None,
                      "independentPinsChecked": bool(args.expected_cli_sha256), "ffmpegSha256": binary_hash,
                      "ffmpegVersion": ffmpeg_release}))
    print("PASS: protected FFmpeg VFR and anamorphic rotation, exact ROI/cut handoff and hard RGB frame ceiling.")


if __name__ == "__main__":
    main()
