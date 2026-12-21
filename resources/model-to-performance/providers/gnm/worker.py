"""Execute audited GNM adapter functions from one protected local attempt."""

from contextlib import ExitStack
from fractions import Fraction
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import sys
from tempfile import TemporaryDirectory

if __package__ in (None, ""):
    # Python isolated mode omits the audited script's directory from sys.path.
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import native
from track import Binding, EXPRESSION_LABELS, MAX_FRAMES, OPENXR_DIMENSION, SOURCE_REVISION, bind_names, checked_ticks, validate_clock


PACKET_LIMIT = 2 * 1024 * 1024
RESULT_LIMIT = 64 * 1024 * 1024
DECIMAL = re.compile(r"0|-?[1-9][0-9]{0,19}")
DIGEST = re.compile(r"[a-f0-9]{64}")


def fields(value, required):
    if not isinstance(value, dict) or value.keys() != set(required.split()):
        raise ValueError("The GNM packet contains missing or inapplicable fields.")
    return value


def canonical_file(value, *, write=False, directory=False):
    if not isinstance(value, (str, Path)):
        raise ValueError("An exact absolute local GNM path is required.")
    file = Path(value)
    if not file.is_absolute() or ".." in file.parts:
        raise ValueError("An exact absolute local GNM path is required.")
    for part in (file, *file.parents):
        if part.is_symlink() or (hasattr(part, "is_junction") and part.is_junction()):
            raise ValueError("GNM inputs and outputs cannot traverse links.")
    if write:
        if file.exists() or not file.parent.is_dir():
            raise ValueError("GNM outputs require fresh files inside a reserved attempt directory.")
    elif not (file.is_dir() if directory else file.is_file()):
        raise ValueError("An admitted GNM input is unavailable.")
    return file


def strict_json(file, digest=None):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError("Duplicate GNM packet field.")
            result[key] = value
        return result

    def nonfinite(_):
        raise ValueError("Non-finite GNM packet number.")

    with canonical_file(file).open("rb") as stream:
        data = stream.read(PACKET_LIMIT + 1)
    if len(data) > PACKET_LIMIT:
        raise ValueError("GNM worker input exceeds its private packet bound.")
    if digest is not None and (not isinstance(digest, str) or not DIGEST.fullmatch(digest) or sha256(data).hexdigest() != digest):
        raise ValueError("The GNM request bytes differ from the exact protected dispatch.")
    return json.loads(data.decode("utf-8"), object_pairs_hook=unique, parse_constant=nonfinite)


def decimal(value):
    if not isinstance(value, str) or not DECIMAL.fullmatch(value):
        raise ValueError("GNM presentation positions and seeds require canonical decimal strings.")
    return int(value)


def map_inputs(rows):
    if not isinstance(rows, list) or not 1 <= len(rows) <= OPENXR_DIMENSION:
        raise ValueError("Supply a bounded explicit GNM channel mapping.")
    entries = []
    for row in rows:
        fields(row, "providerName semanticId neutral")
        entries.append(Binding(row["providerName"], row["semanticId"], row["neutral"]))
    return entries


def capture_timeline(file):
    value = fields(strict_json(file), "schemaVersion timebase origin offset mirrored frames")
    if value["schemaVersion"] != "bubo-gnm-prepared-timeline/v1" or type(value["mirrored"]) is not bool:
        raise ValueError("The declared presentation timeline and orientation must be explicit.")
    timebase = fields(value["timebase"], "numerator denominator")
    if any(type(n) is not int or not 1 <= n <= 1_000_000_000 for n in timebase.values()):
        raise ValueError("GNM capture requires a positive bounded rational time base.")
    rows = value["frames"]
    if not isinstance(rows, list) or not 1 <= len(rows) <= MAX_FRAMES:
        raise ValueError("The prepared GNM presentation timeline exceeds its frame bound.")
    frames = []
    for item in rows:
        fields(item, "pts shot roi")
        roi = item["roi"]
        if roi is not None and (not isinstance(roi, list) or len(roi) != 4 or any(type(v) not in (int, float) for v in roi)):
            raise ValueError("Each GNM capture frame requires one four-coordinate ROI or explicit loss.")
        frames.append(native.CaptureFrame(checked_ticks(decimal(item["pts"])), item["shot"], tuple(roi) if roi is not None else None))
    return frames, Fraction(timebase["numerator"], timebase["denominator"]), checked_ticks(decimal(value["origin"])), \
        checked_ticks(decimal(value["offset"])), value["mirrored"]


def capture_buffer(file):
    file = canonical_file(file)
    if file.suffix != ".npy" or file.stat().st_size > native.MAX_CAPTURE_BYTES + 4096:
        raise ValueError("Supply a bounded prepared NPY RGB buffer from the admitted private capture.")
    import numpy as np

    with file.open("rb") as stream:
        np.lib.format.read_magic(stream)
    frames = np.load(file, mmap_mode="r", allow_pickle=False, max_header_size=4096)
    if (frames.dtype != np.uint8 or frames.ndim != 4 or not 1 <= frames.shape[0] <= MAX_FRAMES
            or frames.shape[-1] != 3 or frames.offset + frames.nbytes != file.stat().st_size):
        raise ValueError("The prepared capture is not an exact uint8 RGB buffer.")
    return frames


def snapshot(file, target, reference, limit, leases):
    fields(reference, "path sha256")
    source = canonical_file(file)
    size = source.stat().st_size
    expected = reference["sha256"]
    if not isinstance(expected, str) or not DIGEST.fullmatch(expected) or not 0 < size <= limit:
        raise ValueError("Invalid authorized GNM producer file identity or length.")
    if native.disk_usage(target.parent).free < size:
        raise ValueError("Insufficient local disk space to snapshot the authorized GNM input.")
    native.verify_checkpoint_file(source, target, size, expected, "the authorized OpenXR producer")
    return native.pin_snapshot(target, size, expected, leases)


def run(packet, *, checkpoint_parent=None):
    operation = packet.get("operation") if isinstance(packet, dict) else None
    if operation not in ("poses", "capture"):
        raise ValueError("Select one supported GNM operation.")
    source = "pose" if operation == "poses" else "capture"
    fields(packet, "schemaVersion operation models clock bindings producer " + source)
    if packet["schemaVersion"] != "bubo-gnm-worker-request/v2":
        raise ValueError("Unsupported GNM worker request version.")
    clock = fields(packet["clock"], "rate length")
    rate, length = clock["rate"], decimal(clock["length"])
    validate_clock(rate, length)
    bindings = map_inputs(packet["bindings"])
    models = fields(packet["models"], "headBasis mapper decoder" if operation == "poses" else "headBasis mapper glr gmr")
    producer = fields(packet["producer"], "schemaVersion attempt sourceRevision modelId selection files openxrNames")
    selected = fields(producer["selection"], "backend installation terms source authorization")
    expected_backend = "gnm-head" if operation == "poses" else "gnm-prediction"
    if (producer["schemaVersion"] != "bubo-gnm-producer/v1" or producer["sourceRevision"] != SOURCE_REVISION
            or selected["backend"] != expected_backend):
        raise ValueError("The GNM request names another authorized producer.")
    names = producer["openxrNames"]
    if not isinstance(names, list) or len(names) != OPENXR_DIMENSION:
        raise ValueError("The authorized GNM mapper must declare its exact OpenXR output names.")
    bind_names(names, bindings)
    files = fields(producer["files"], "headBasis mapper mapperMetadata decoder" if operation == "poses" else
                   "headBasis mapper mapperMetadata glrMetadata glrWeights gmrMetadata gmrWeights rgb timeline")
    if checkpoint_parent is None:
        raise ValueError("GNM requires a reserved attempt directory for verified input snapshots.")
    checkpoint_parent = canonical_file(checkpoint_parent, directory=True)
    with ExitStack() as ancestors:
        native.pin_snapshot_ancestors(checkpoint_parent, ancestors)
        with TemporaryDirectory(prefix="gnm-inputs-", dir=checkpoint_parent) as scratch, ExitStack() as leases:
            scratch = Path(scratch)
            native.pin_snapshot_directory(scratch, leases)
            track, evidence = run_verified(packet, models, files, bindings, names, rate, length, scratch, leases)
    if tuple(evidence.get("openxrNames", ())) != tuple(names):
        raise ValueError("GNM observations were produced by a different OpenXR channel layout.")
    return track, {**evidence, "producer": producer}


def run_verified(packet, models, files, bindings, names, rate, length, scratch, leases):
    basis = snapshot(models["headBasis"], scratch / "head.npz", files["headBasis"], 8 * 1024**3, leases)
    mapper_path = canonical_file(models["mapper"])
    mapper = snapshot(mapper_path, scratch / "model.tflite", files["mapper"], RESULT_LIMIT, leases)
    metadata = snapshot(mapper_path.with_name("metadata.json"), scratch / "metadata.json", files["mapperMetadata"],
                        1024 * 1024, leases)
    if packet["operation"] == "poses":
        pose = fields(packet["pose"], "label seed cue")
        seed = decimal(pose["seed"])
        if pose["label"] not in EXPRESSION_LABELS or not 0 <= seed < 2**64:
            raise ValueError("Select a declared GNM semantic label and unsigned 64-bit seed.")
        if not isinstance(pose["cue"], list) or not 2 <= len(pose["cue"]) <= 4096:
            raise ValueError("A pose needs bounded editable key timings.")
        cue = [(checked_ticks(decimal(key["tick"])), key["value"]) for key in
               (fields(item, "tick value") for item in pose["cue"])]
        decoder = snapshot(models["decoder"], scratch / "decoder.npz", files["decoder"], 8 * 1024**3, leases)
        return native.sample_pose(basis.path, mapper, metadata, decoder.path, openxr_names=names, label=pose["label"], seed=seed,
                                  bindings=bindings, cue=cue, rate=rate, length=length)

    capture = fields(packet["capture"], "rgb timeline accelerator preset minimumLandmarks captureEyes maximumGapMs")
    timeline = snapshot(capture["timeline"], scratch / "timeline.json", files["timeline"], PACKET_LIMIT, leases)
    rgb = snapshot(capture["rgb"], scratch / "capture.npy", files["rgb"], native.MAX_CAPTURE_BYTES + 4096, leases)
    frames, timebase, origin, offset, mirrored = capture_timeline(timeline.path)
    glr, gmr = (canonical_file(models[key], directory=True) for key in ("glr", "gmr"))
    preset = native.GLR_PRESETS.get(capture["preset"])
    pinned = {"glrMetadata": native.GLR_METADATA, "glrWeights": preset,
              "gmrMetadata": native.GMR_METADATA, "gmrWeights": native.GMR_CHECKPOINT}
    for role, pin in pinned.items():
        fields(files[role], "path sha256")
        if pin is None or files[role]["sha256"] != pin[1]:
            raise ValueError("The original capture authorization does not bind the pinned checkpoint producer.")
    return native.fit_capture(capture_buffer(rgb.path), frames, basis.path, mapper, metadata, glr, gmr,
                              openxr_names=names, bindings=bindings, rate=rate, length=length,
                              timebase=timebase, origin=origin, offset=offset, mirrored=mirrored,
                              accelerator=capture["accelerator"], glr_preset=capture["preset"],
                              minimum_landmarks=capture["minimumLandmarks"], capture_eyes=capture["captureEyes"],
                              maximum_gap_ms=capture["maximumGapMs"], checkpoint_workspace=scratch, leases=leases)


def publish(file, result):
    payload = json.dumps(result, allow_nan=False, separators=(",", ":")).encode("utf-8") + b"\n"
    if len(payload) > RESULT_LIMIT:
        raise ValueError("GNM worker output exceeds its private packet bound.")
    with file.open("xb") as stream:
        stream.write(payload)
        stream.flush()
        os.fsync(stream.fileno())
    return sha256(payload).hexdigest()


def main(args):
    if len(args) != 4:
        raise ValueError("The protected GNM runner supplies request, track and evidence paths and the protected request digest.")
    track_file, evidence_file = (canonical_file(item, write=True) for item in args[1:3])
    if track_file.parent != evidence_file.parent or track_file == evidence_file:
        raise ValueError("GNM outputs must share one reserved attempt directory.")
    os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_DATASETS_OFFLINE="1",
                      HF_HUB_DISABLE_TELEMETRY="1", JAX_ENABLE_COMPILATION_CACHE="0")
    request_sha256 = args[3]
    track, evidence = run(strict_json(args[0], request_sha256), checkpoint_parent=track_file.parent)
    track_sha256 = publish(track_file, track)
    publish(evidence_file, {**evidence, "workerRequestSha256": request_sha256, "workerTrackSha256": track_sha256})


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Exception as exc:
        print(f"GNM attempt failed: {type(exc).__name__}", file=sys.stderr)
        raise SystemExit(1) from None
