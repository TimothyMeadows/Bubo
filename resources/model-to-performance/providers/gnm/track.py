"""Normalize GNM OpenXR results into the bounded Bubo face-track contract."""

from dataclasses import dataclass
from fractions import Fraction
import re


SOURCE_REVISION = "c665e65c75c016c48e118fa160d2d3db5fcf3de4"
EXPRESSION_DIMENSION = 383
OPENXR_DIMENSION = 68
LANDMARK_COUNT = 729
MAX_FRAMES = 6000
MAX_KEYS = 600_000
MAX_NEIGHBOR_MS = 80
EXPRESSION_LABELS = (
    "SURPRISE", "DISGUST", "SUCK", "COMPRESS_FACE", "STRETCH_FACE", "HAPPY",
    "SQUINT", "PLATYSMA", "BLOW", "FUNNELER", "SMILE_WIDE", "CORNERS_DOWN",
    "PUCKER", "WINK_LEFT", "WINK_RIGHT", "MOUTH_LEFT", "MOUTH_RIGHT",
    "LIPS_ROLL_IN", "SNARL", "TONGUE_CENTER",
)
SEMANTIC_ID = re.compile(r"(?=.{1,64}\Z)[a-z][a-z0-9]*(?:[-._][a-z0-9]+)*")
OPENXR_NAME = re.compile(r"[a-z][a-z0-9_]{0,95}")


@dataclass(frozen=True)
class Binding:
    provider_name: str
    semantic_id: str
    neutral: float = 0.0


@dataclass(frozen=True)
class Observation:
    pts: int
    shot: str
    weights: tuple[float, ...] | None
    observed_eyes: bool = False


def checked_ticks(value):
    if type(value) is not int or not -(2**63) <= value < 2**63:
        raise ValueError("Presentation positions must be signed 64-bit integers.")
    return value


def checked_number(value, minimum, maximum):
    if type(value) not in (int, float) or not minimum <= value <= maximum:
        raise ValueError("GNM coefficients or channel limits are outside their declared range.")
    return float(value)


def validate_clock(rate, length):
    if (type(rate) is not int or not 1 <= rate <= 1_000_000_000
            or type(length) is not int or not 1 <= length <= rate * 3600):
        raise ValueError("GNM needs a valid bounded Bubo clock.")


def master_ticks(pts, origin, timebase, rate, offset=0):
    """Convert each original absolute PTS with the Bubo half-away-from-zero rule."""
    if not isinstance(timebase, Fraction) or timebase <= 0 or timebase > 1:
        raise ValueError("Expected a positive rational presentation time base.")
    if type(rate) is not int or not 1 <= rate <= 1_000_000_000:
        raise ValueError("Invalid master clock rate.")
    raw = (checked_ticks(pts) - checked_ticks(origin)) * timebase * rate
    whole, remainder = divmod(abs(raw.numerator), raw.denominator)
    rounded = whole + (remainder * 2 >= raw.denominator)
    return checked_ticks((-rounded if raw < 0 else rounded) + checked_ticks(offset))


def bind_names(names, bindings):
    if (not 1 <= len(names) <= OPENXR_DIMENSION
            or any(not isinstance(name, str) or not OPENXR_NAME.fullmatch(name) for name in names)
            or len(set(names)) != len(names)):
        raise ValueError("GNM output needs unique, declared OpenXR names.")
    if not 1 <= len(bindings) <= len(names):
        raise ValueError("GNM needs explicit provider-to-semantic bindings.")
    indices = {name: index for index, name in enumerate(names)}
    seen_ids, seen_names = set(), set()
    resolved = []
    for binding in bindings:
        if (not isinstance(binding, Binding) or not isinstance(binding.semantic_id, str)
                or not SEMANTIC_ID.fullmatch(binding.semantic_id)
                or not isinstance(binding.provider_name, str) or binding.provider_name not in indices
                or binding.semantic_id in seen_ids or binding.provider_name in seen_names):
            raise ValueError("GNM mapping is ambiguous or references an unknown control.")
        seen_ids.add(binding.semantic_id)
        seen_names.add(binding.provider_name)
        resolved.append((binding, indices[binding.provider_name], checked_number(binding.neutral, -1, 1)))
    return resolved


def mapped_row(names, resolved, weights, observed_eyes):
    if type(observed_eyes) is not bool or (weights is None and observed_eyes):
        raise ValueError("Eye validity must follow an actual observation.")
    if weights is None:
        return (None,) * len(resolved)
    if len(weights) != len(names):
        raise ValueError("GNM output width does not match its named metadata.")
    values = tuple(checked_number(value, 0, 1) for value in weights)
    return tuple(values[index] if observed_eyes or not binding.provider_name.startswith("eyes_look_") else None
                 for binding, index, _ in resolved)


def track_document(kind, rate, length, resolved, rows):
    if len(rows) * len(resolved) > MAX_KEYS:
        raise ValueError("GNM track exceeds the Bubo source-key budget.")
    return {
        "schemaVersion": "bubo-face-track/v1", "kind": kind,
        "clock": {"rate": rate, "length": str(length)},
        "channels": [
            {"id": binding.semantic_id, "neutral": neutral,
             "keys": [{"tick": str(tick), "value": values[index]} for tick, _, values, _ in rows]}
            for index, (binding, _, neutral) in enumerate(resolved)
        ],
    }


def capture_track(observations, names, bindings, *, rate, length, timebase, origin, offset=0, gap_ms=80):
    """Normalize a selected take, retaining explicit loss, cuts and inferred short gaps."""
    validate_clock(rate, length)
    resolved = bind_names(names, bindings)
    if not 1 <= len(observations) <= MAX_FRAMES or type(gap_ms) is not int or not 0 <= gap_ms <= MAX_NEIGHBOR_MS:
        raise ValueError("Invalid capture frame budget or short-gap policy.")
    if len(observations) * len(resolved) > MAX_KEYS:
        raise ValueError("GNM capture exceeds the Bubo source-key budget.")
    missing = (None,) * len(resolved)
    rows = []
    closed_shots = set()
    previous = None
    ordered = sorted(observations, key=lambda observation: checked_ticks(observation.pts))
    for observation in ordered:
        if not isinstance(observation.shot, str) or not SEMANTIC_ID.fullmatch(observation.shot):
            raise ValueError("Each capture frame needs its declared shot identity.")
        tick = master_ticks(observation.pts, origin, timebase, rate, offset)
        if not 0 <= tick < length or previous is not None and tick <= previous[0]:
            raise ValueError("Capture positions collapse, repeat or fall outside the playable interval.")
        if previous is not None and previous[1] != observation.shot:
            closed_shots.add(previous[1])
        if observation.shot in closed_shots:
            raise ValueError("A closed shot cannot resume later in the same capture.")
        values = mapped_row(names, resolved, observation.weights, observation.observed_eyes)
        row = (tick, observation.shot, values, "fitted" if observation.weights is not None else "lost")
        rows.append(row)
        previous = row
    if not any(state == "fitted" for _, _, _, state in rows):
        raise ValueError("GNM capture has no reliable fitted observations.")

    # A loss only interpolates between two reliable measurements of the same shot.
    before = None
    after_index = 0
    for index, (tick, shot, values, state) in enumerate(rows):
        if state == "fitted":
            before = rows[index]
            continue
        after_index = max(after_index, index + 1)
        while after_index < len(rows) and rows[after_index][3] == "lost":
            after_index += 1
        after = rows[after_index] if after_index < len(rows) else None
        if before is not None and after is not None and before[1] == shot == after[1]:
            span = after[0] - before[0]
            if span * 1000 <= gap_ms * rate:
                fraction = (tick - before[0]) / span
                values = tuple(left + (right - left) * fraction if left is not None and right is not None else None
                               for left, right in zip(before[2], after[2], strict=True))
                rows[index] = (tick, shot, values, "interpolated")

    guarded = []
    previous = None
    for row in rows:
        if previous is not None and row[0] - previous[0] > 1:
            cut = previous[1] != row[1]
            gap = (row[0] - previous[0]) * 1000 > MAX_NEIGHBOR_MS * rate
            if cut or gap:
                guarded.append((previous[0] + 1, row[1], missing, "cut" if cut else "timestamp-gap"))
        guarded.append(row)
        previous = row
    if guarded[0][0] != 0:
        guarded.insert(0, (0, "", missing, "leading-gap"))
    if (length - guarded[-1][0]) * 1000 > MAX_NEIGHBOR_MS * rate:
        guarded.append((guarded[-1][0] + 1, guarded[-1][1], missing, "trailing-gap"))
    # The decoded interval is half-open. Preserve the final observation only across a normal frame interval.
    if guarded[-1][0] < length:
        guarded.append((length, guarded[-1][1], guarded[-1][2], "terminal"))
    evidence = [{"tick": str(tick), "shot": shot, "state": state} for tick, shot, _, state in guarded]
    return track_document("capture", rate, length, resolved, guarded), evidence


def authored_pose_track(names, bindings, weights, cue, *, rate, length):
    """Apply one sampled pose to an explicit sparse intensity envelope."""
    validate_clock(rate, length)
    resolved = bind_names(names, bindings)
    values = mapped_row(names, resolved, weights, False)
    if not 2 <= len(cue) <= 4096:
        raise ValueError("An authored pose needs a bounded sequence of cue keys.")
    rows = []
    for tick, intensity in cue:
        checked_ticks(tick)
        amount = checked_number(intensity, 0, 1)
        if not 0 <= tick <= length or rows and tick <= rows[-1][0]:
            raise ValueError("Authored pose keys must be ordered within the master clock.")
        scaled = tuple(neutral + (value - neutral) * amount if value is not None else None
                       for value, (_, _, neutral) in zip(values, resolved, strict=True))
        rows.append((tick, "", scaled, "authored"))
    return track_document("authored", rate, length, resolved, rows)
