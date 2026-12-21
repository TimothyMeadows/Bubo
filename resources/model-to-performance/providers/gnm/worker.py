"""Execute audited GNM adapter functions from one protected local attempt."""

from fractions import Fraction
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
from track import Binding, EXPRESSION_LABELS, MAX_FRAMES, OPENXR_DIMENSION, checked_ticks, validate_clock


PACKET_LIMIT = 2 * 1024 * 1024
RESULT_LIMIT = 64 * 1024 * 1024
DECIMAL = re.compile(r"0|-?[1-9][0-9]{0,19}")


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


def strict_json(file):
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


def run(packet, *, checkpoint_parent=None):
    operation = packet.get("operation") if isinstance(packet, dict) else None
    if operation not in ("poses", "capture"):
        raise ValueError("Select one supported GNM operation.")
    source = "pose" if operation == "poses" else "capture"
    fields(packet, "schemaVersion operation models clock bindings " + source)
    if packet["schemaVersion"] != "bubo-gnm-worker-request/v1":
        raise ValueError("Unsupported GNM worker request version.")
    clock = fields(packet["clock"], "rate length")
    rate, length = clock["rate"], decimal(clock["length"])
    validate_clock(rate, length)
    bindings = map_inputs(packet["bindings"])
    models = fields(packet["models"], "headBasis mapper decoder" if operation == "poses" else "headBasis mapper glr gmr")
    if operation == "poses":
        pose = fields(packet["pose"], "label seed cue")
        seed = decimal(pose["seed"])
        if pose["label"] not in EXPRESSION_LABELS or not 0 <= seed < 2**64:
            raise ValueError("Select a declared GNM semantic label and unsigned 64-bit seed.")
        if not isinstance(pose["cue"], list) or not 2 <= len(pose["cue"]) <= MAX_FRAMES:
            raise ValueError("A pose needs bounded editable key timings.")
        cue = [(checked_ticks(decimal(key["tick"])), key["value"]) for key in
               (fields(item, "tick value") for item in pose["cue"])]
        basis, mapper, decoder = (canonical_file(models[key]) for key in ("headBasis", "mapper", "decoder"))
        return native.sample_pose(basis, mapper, decoder, label=pose["label"], seed=seed,
                                  bindings=bindings, cue=cue, rate=rate, length=length)

    capture = fields(packet["capture"], "rgb timeline accelerator preset minimumLandmarks captureEyes maximumGapMs")
    frames, timebase, origin, offset, mirrored = capture_timeline(capture["timeline"])
    basis, mapper = (canonical_file(models[key]) for key in ("headBasis", "mapper"))
    glr, gmr = (canonical_file(models[key], directory=True) for key in ("glr", "gmr"))
    if checkpoint_parent is None:
        raise ValueError("GNM capture requires a reserved attempt directory for verified model snapshots.")
    checkpoint_parent = canonical_file(checkpoint_parent, directory=True)
    with TemporaryDirectory(prefix="gnm-checkpoints-", dir=checkpoint_parent) as checkpoints:
        return native.fit_capture(capture_buffer(capture["rgb"]), frames, basis, mapper, glr, gmr,
                                  bindings=bindings, rate=rate, length=length, timebase=timebase, origin=origin, offset=offset,
                                  mirrored=mirrored, accelerator=capture["accelerator"], glr_preset=capture["preset"],
                                  minimum_landmarks=capture["minimumLandmarks"], capture_eyes=capture["captureEyes"],
                                  maximum_gap_ms=capture["maximumGapMs"], checkpoint_workspace=checkpoints)


def publish(file, result):
    payload = json.dumps(result, allow_nan=False, separators=(",", ":")).encode("utf-8") + b"\n"
    if len(payload) > RESULT_LIMIT:
        raise ValueError("GNM worker output exceeds its private packet bound.")
    with file.open("xb") as stream:
        stream.write(payload)
        stream.flush()
        os.fsync(stream.fileno())


def main(args):
    if len(args) != 3:
        raise ValueError("The protected GNM runner supplies request, track and evidence paths.")
    track_file, evidence_file = (canonical_file(item, write=True) for item in args[1:])
    if track_file.parent != evidence_file.parent or track_file == evidence_file:
        raise ValueError("GNM outputs must share one reserved attempt directory.")
    os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_DATASETS_OFFLINE="1",
                      HF_HUB_DISABLE_TELEMETRY="1", JAX_ENABLE_COMPILATION_CACHE="0")
    track, evidence = run(strict_json(args[0]), checkpoint_parent=track_file.parent)
    publish(track_file, track)
    publish(evidence_file, evidence)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Exception as exc:
        print(f"GNM attempt failed: {type(exc).__name__}", file=sys.stderr)
        raise SystemExit(1) from None
