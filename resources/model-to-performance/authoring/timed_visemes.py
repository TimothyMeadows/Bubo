"""Convert explicit, sample-timed viseme poses to a Bubo speech track."""

import argparse
from decimal import Decimal, InvalidOperation
import json
import re
import sys
from typing import NamedTuple


SCHEMA = "bubo-performance-timed-visemes/v1"
MAX_INPUT_BYTES = 4 * 1024 * 1024
MAX_CHANNELS = 256
MAX_VISEMES = 512
MAX_KEYS = 600_000
SEMANTIC_ID = re.compile(r"(?=.{1,64}\Z)[a-z][a-z0-9]*(?:[-._][a-z0-9]+)*")
SAMPLE = re.compile(r"0|[1-9][0-9]{0,12}")


class DecimalToken(NamedTuple):
    text: str


def unique_properties(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("The input contains a duplicate JSON property.")
        result[key] = value
    return result


def bad_constant(_):
    raise ValueError("The input contains a non-finite JSON number.")


def bounded_integer(value):
    if len(value) > 11:
        raise ValueError("The input contains an out-of-range JSON integer.")
    return int(value)


def fields(value, keys, label):
    if not isinstance(value, dict) or value.keys() != keys:
        raise ValueError(f"{label} requires exactly {', '.join(sorted(keys))}.")


def sample(value, maximum, label):
    if not isinstance(value, str) or not SAMPLE.fullmatch(value) or int(value) > maximum:
        raise ValueError(f"{label} must be a canonical decimal sample string within the clock.")
    return int(value)


def control_map(value, label, minimum):
    if not isinstance(value, dict) or not minimum <= len(value) <= MAX_CHANNELS:
        raise ValueError(f"{label} has an invalid number of controls.")
    controls = {}
    for channel, weight in value.items():
        if not SEMANTIC_ID.fullmatch(channel):
            raise ValueError(f"{label} has an invalid semantic channel ID.")
        if isinstance(weight, DecimalToken):
            weight = float(weight.text)
        if type(weight) not in (float, int) or not -1 <= weight <= 1:
            raise ValueError(f"{label} requires finite control values between -1 and 1.")
        controls[channel] = weight
    return controls


def compile_track(document):
    fields(document, {"schemaVersion", "clock", "neutral", "visemes", "cues"}, "Timed visemes")
    if document["schemaVersion"] != SCHEMA:
        raise ValueError(f"The input schema must be {SCHEMA}.")

    clock = document["clock"]
    fields(clock, {"rate", "length"}, "Clock")
    declared_rate = clock["rate"]
    if isinstance(declared_rate, DecimalToken):
        try:
            declared_rate = Decimal(declared_rate.text)
        except InvalidOperation:
            raise ValueError("Clock rate is outside the supported integer range.") from None
    if (type(declared_rate) not in (int, Decimal) or not 1 <= declared_rate <= 1_000_000_000
            or declared_rate != int(declared_rate)):
        raise ValueError("Clock rate must be an integer from 1 to 1000000000 samples per second.")
    rate = int(declared_rate)
    length = sample(clock["length"], rate * 3600, "Clock length")
    if length == 0:
        raise ValueError("Clock length must be positive.")

    neutral = control_map(document["neutral"], "Neutral pose", 1)
    table = document["visemes"]
    if not isinstance(table, dict) or not 1 <= len(table) <= MAX_VISEMES:
        raise ValueError("The table requires between 1 and 512 named visemes.")
    visemes = {}
    for name, pose in table.items():
        if not SEMANTIC_ID.fullmatch(name):
            raise ValueError("The table contains an invalid viseme ID.")
        controls = control_map(pose, f"Viseme {name}", 0)
        if controls.keys() - neutral.keys():
            raise ValueError(f"Viseme {name} writes a channel without a declared neutral.")
        visemes[name] = controls

    cues = document["cues"]
    if not isinstance(cues, list) or not 1 <= len(cues) <= MAX_KEYS // len(neutral):
        raise ValueError("The cue list is empty or exceeds the track key budget.")
    poses = []
    previous = -1
    for cue in cues:
        fields(cue, {"sample", "viseme"}, "Cue")
        position = sample(cue["sample"], length, "Cue sample")
        if position <= previous:
            raise ValueError("Cue samples must be strictly increasing.")
        name = cue["viseme"]
        if not isinstance(name, str) or name not in visemes:
            raise ValueError("A cue selects an unknown viseme.")
        poses.append((cue["sample"], visemes[name]))
        previous = position

    if poses[0][0] != "0":
        poses.insert(0, ("0", {}))
    if previous != length:
        poses.append((clock["length"], {}))
    if len(poses) * len(neutral) > MAX_KEYS:
        raise ValueError("The generated track exceeds the key budget including neutral endpoints.")

    channels = [
        {
            "id": name,
            "neutral": base,
            "keys": [{"tick": tick, "value": pose.get(name, base)} for tick, pose in poses],
        }
        for name, base in sorted(neutral.items())
    ]
    return {
        "schemaVersion": "bubo-face-track/v1", "kind": "speech",
        "clock": {"rate": rate, "length": clock["length"]}, "channels": channels,
    }


def main():
    argparse.ArgumentParser(description=__doc__, epilog="Read JSON from stdin and write one speech track to stdout.").parse_args()
    try:
        raw = sys.stdin.buffer.read(MAX_INPUT_BYTES + 1)
        if len(raw) > MAX_INPUT_BYTES:
            raise ValueError("The cue sheet exceeds the 4 MiB input limit.")
        document = json.loads(
            raw.decode("utf-8"), object_pairs_hook=unique_properties,
            parse_constant=bad_constant, parse_int=bounded_integer, parse_float=DecimalToken,
        )
        track = compile_track(document)
        serialized = json.dumps(track, ensure_ascii=True, sort_keys=True, separators=(",", ":"), allow_nan=False)
    except (ValueError, RecursionError) as error:
        print(f"timed_visemes: {error}", file=sys.stderr)
        return 2
    sys.stdout.buffer.write(serialized.encode("ascii") + b"\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
