#!/usr/bin/env python3
"""CPU fixtures for GNM's named source boundary. No inference weights or footage."""

from fractions import Fraction
from contextlib import ExitStack
from hashlib import sha256
import json
import os
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from types import SimpleNamespace
from unittest import mock


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "resources/model-to-performance/providers/gnm"))
sys.path.insert(0, str(ROOT / "tests/fixtures"))
from gnm_window_fitter import POSE_SHAPES, RecordingGnm, frame_pose
from native import (CaptureFrame, FitBoundary, MAX_WINDOW_FRAMES, OVERLAP_FRAMES, WindowFit,
                    create_window_fitter, fit_overlapping_windows, fitter_device, overlap_seed_indices, source_rois,
                    verified_checkpoint)
from track import Binding, Observation, authored_pose_track, capture_track, master_ticks
import worker


NAMES = ("eyes_closed_r", "eyes_look_right_l", "eyes_closed_l", "jaw_drop")
BINDINGS = (Binding("eyes_closed_l", "blink-left"), Binding("eyes_closed_r", "blink-right"),
            Binding("eyes_look_right_l", "gaze-right-left-eye"), Binding("jaw_drop", "jaw", 0.1))


def fitted(pts, shot="line", left=0.8, eyes=False):
    return Observation(pts, shot, (0.1, 0.2 if eyes else 0.0, left, 0.4), eyes)


def loss(pts, shot="line"):
    return Observation(pts, shot, None)


def capture(frames, length=200, names=NAMES, bindings=BINDINGS, **options):
    return capture_track(frames, names, bindings, rate=1000, length=length,
                         timebase=Fraction(1, 1000), origin=0, **options)


def channel(track, name):
    matches = [entry for entry in track["channels"] if entry["id"] == name]
    if len(matches) != 1:
        raise AssertionError(name)
    return {int(key["tick"]): key["value"] for key in matches[0]["keys"]}

def fixture_directory():
    directory = ROOT / ".bubo/test-temp"
    directory.mkdir(parents=True, exist_ok=True)
    return TemporaryDirectory(prefix="gnm-fixture-", dir=directory)


class GnmTrackFixtures(unittest.TestCase):
    def test_long_shot_fits_bounded_exact_frames_within_existing_capture_budget(self):
        frames = [CaptureFrame(index * 23, "long", (0, 0, 2, 2)) for index in range(6000)]
        calibration = object()
        calls = []

        def provider(start, stop, prior, boundary):
            self.assertEqual(stop - start, min(MAX_WINDOW_FRAMES, len(frames) - start))
            self.assertIs(prior, calibration if calls else None)
            if calls:
                self.assertEqual(calls[-1][1] - start, OVERLAP_FRAMES)
                self.assertEqual(boundary, tuple(frame.pts for frame in frames[start:start + OVERLAP_FRAMES]))
            else:
                self.assertIsNone(boundary)
            calls.append((start, stop))
            result = [fitted(frame.pts, shot="long") for frame in frames[start:stop]]
            return WindowFit(result, [729] * len(result), calibration,
                             tuple(row.pts for row in result[-OVERLAP_FRAMES:]), OVERLAP_FRAMES if start else 0)

        rows, counts, evidence = fit_overlapping_windows(frames, NAMES, provider)
        self.assertEqual(len(calls), 28)
        self.assertEqual(sum(stop - start for start, stop in calls), 6000 + 27 * OVERLAP_FRAMES)
        self.assertEqual([row.pts for row in rows], [frame.pts for frame in frames])
        self.assertEqual(counts, [729] * 6000)
        self.assertEqual([window["retainedCalibration"] for window in evidence["windows"]], [False] + [True] * 27)
        self.assertTrue(all(seam["maxWeightDelta"] == 0 for seam in evidence["seams"]))

    def test_seam_blends_on_vfr_pts_and_preserves_actual_eye_and_loss_masks(self):
        times = [0, 10, 20, 30, 40, 45, 75, 90, 115, 140]
        frames = [CaptureFrame(pts, "line", (0, 0, 2, 2)) for pts in times]
        previous = [fitted(pts, left=0.2, eyes=False) for pts in times[:8]]
        incoming = [fitted(pts, left=0.8, eyes=True) for pts in times[4:]]
        previous[7] = loss(90)
        incoming[2] = loss(75)
        incoming[3] = loss(90)

        def provider(start, stop, prior, boundary):
            samples, count = (incoming, 410) if start else (previous, 600)
            return WindowFit(samples, [count if row.weights is not None else 0 for row in samples])

        rows, counts, evidence = fit_overlapping_windows(frames, NAMES, provider, window_frames=8, overlap=4)
        track, _ = capture(rows, length=160, gap_ms=0)
        self.assertAlmostEqual(channel(track, "blink-left")[45], 0.26)
        self.assertEqual(channel(track, "blink-right")[45], 0.1)
        self.assertEqual(channel(track, "gaze-right-left-eye")[45], 0.2)
        self.assertIsNone(channel(track, "gaze-right-left-eye")[75])
        self.assertIsNone(channel(track, "blink-left")[90])
        self.assertEqual(counts[4:9], [600, 600, 600, 0, 410])
        seam, = evidence["seams"]
        self.assertEqual((seam["firstPts"], seam["lastPts"]), ("40", "90"))
        self.assertEqual((seam["bothFitted"], seam["singleFitted"], seam["neitherFitted"]), (2, 1, 1))
        self.assertEqual(seam["comparedWeights"], 6)
        self.assertAlmostEqual(seam["maxWeightDelta"], 0.6)
        self.assertAlmostEqual(seam["meanAbsoluteWeightDelta"], 0.2)

    def test_cut_restarts_fitter_and_only_reliable_shared_pose_is_seeded(self):
        frames = [CaptureFrame(index * 19, "first" if index < 6 else "next", None) for index in range(12)]
        prior_values = object()
        calls = []

        def provider(shot):
            def fit(start, stop, prior, boundary):
                calls.append((shot[0].shot, start, prior, boundary))
                seeded = overlap_seed_indices(boundary, [True, False, True])
                self.assertEqual(seeded, [0] if start else [])
                return WindowFit([loss(frame.pts, frame.shot) for frame in shot[start:stop]], [0] * (stop - start),
                                 prior_values, FitBoundary((True, True, False), ()), len(seeded))
            return fit

        for shot in (frames[:6], frames[6:]):
            _, _, report = fit_overlapping_windows(shot, NAMES, provider(shot), window_frames=5, overlap=2)
            self.assertEqual([window["seededFrames"] for window in report["windows"]], [0, 1])
            self.assertIsNone(report["seams"][0]["maxWeightDelta"])
        self.assertEqual(calls[0], ("first", 0, None, None))
        self.assertEqual(calls[2], ("next", 0, None, None))
        with self.assertRaisesRegex(ValueError, "one shot"):
            fit_overlapping_windows(frames, NAMES, provider(frames))

    def test_native_window_adapter_supplies_reliable_pose_and_frozen_calibration(self):
        first_frames = list(range(MAX_WINDOW_FRAMES))
        final_start = MAX_WINDOW_FRAMES - OVERLAP_FRAMES
        final_frames = list(range(final_start, MAX_WINDOW_FRAMES + 2))
        previous_missing, next_missing = final_start + 1, final_start + 3
        recording = RecordingGnm()

        def run(fit, frames, missing, calibration=None, boundary=None):
            return fit(frames, [(0, 0, 2, 2)] * len(frames), [frame != missing for frame in frames],
                       calibration, boundary, 500)

        with mock.patch.dict(sys.modules, recording.modules()):
            fit = create_window_fitter(recording.head, object(), object())
            _, _, _, calibration, boundary, seeded = run(fit, first_frames, previous_missing)
            self.assertEqual(seeded, 0)
            identity, camera = calibration
            self.assertFalse(identity.optimize)
            self.assertFalse(camera.focal_length.optimize)
            self.assertEqual(identity.value.values, (0.25, 0.75))
            self.assertEqual(camera.focal_length.value.values, (216.0, 217.0))
            self.assertEqual(len(boundary.reliable), OVERLAP_FRAMES)
            self.assertFalse(boundary.reliable[1])

            expression, rotations, counts, returned_calibration, _, seeded = run(
                fit, final_frames, next_missing, calibration, boundary)
            self.assertEqual(seeded, OVERLAP_FRAMES - 2)
            self.assertEqual(expression.shape, (len(final_frames), 383))
            self.assertEqual(rotations.shape, (len(final_frames), 3, 3))
            self.assertEqual(counts.shape, (len(final_frames),))
            self.assertEqual(returned_calibration, calibration)
            self.assertIs(recording.gmr_cameras[1], camera)
            self.assertIs(recording.pnp_identities[1], identity)
            stages, frames, initial = recording.calls[1]
            self.assertEqual(recording.calls[0][0], ("calibration", "temporal_fitting"))
            self.assertEqual(stages, ("temporal_fitting",))
            self.assertEqual(frames, tuple(final_frames))
            self.assertIs(initial.gnm.identity, identity)
            self.assertIs(initial.camera, camera)

            for index, frame in enumerate(final_frames):
                expected_bases = (10, 30, 50) if frame < MAX_WINDOW_FRAMES and frame not in (
                    previous_missing, next_missing) else (-500, -600, -900)
                for name, base in zip(POSE_SHAPES, expected_bases, strict=True):
                    self.assertEqual(frame_pose(initial, name, index)[0], base + frame, (name, frame))
                    self.assertEqual(frame_pose(initial, name, index)[-1],
                                     base + frame + (len(frame_pose(initial, name, index)) - 1) / 10)

            for drift in ("identity", "focal"):
                with self.subTest(drift=drift), self.assertRaisesRegex(ValueError, "changed the frozen shot"):
                    recording.drift = drift
                    run(fit, final_frames, next_missing, calibration, boundary)

    def test_preset_requires_matching_checkpoint_and_explicit_fitter_device(self):
        with fixture_directory() as directory:
            temporary = Path(directory)
            root = temporary / "models"
            root.mkdir()
            metadata, binary = b"fixture model metadata", b"fixture model bytes"
            (root / "metadata.json").write_bytes(metadata)
            (root / "model.tflite").write_bytes(binary)
            def identity(value):
                return len(value), sha256(value).hexdigest()
            snapshot = temporary / "verified"
            self.assertEqual(verified_checkpoint(root, identity(metadata), identity(binary), snapshot), str(snapshot))
            (root / "model.tflite").write_bytes(binary[::-1])
            self.assertEqual((snapshot / "model.tflite").read_bytes(), binary)
            with self.assertRaisesRegex(ValueError, "pinned official preset"):
                verified_checkpoint(root, identity(metadata), identity(binary), temporary / "bad-snapshot")
        device = SimpleNamespace(platform="cpu")
        fake_jax = SimpleNamespace(devices=lambda backend: [device] if backend == "cpu" else [])
        self.assertIs(fitter_device(fake_jax, "cpu"), device)
        with self.assertRaisesRegex(ValueError, "requested GNM fitting device"):
            fitter_device(fake_jax, "gpu")

    def test_canonical_ids_and_coarse_terminal_gap(self):
        track, evidence = capture_track([fitted(0)], NAMES, (
            Binding("eyes_closed_l", "blink.left"), Binding("jaw_drop", "jaw_open"),
        ), rate=10, length=1, timebase=Fraction(1, 10), origin=0)
        self.assertEqual([row["tick"] for row in evidence], ["0", "1"])
        self.assertEqual(track["channels"][0]["id"], "blink.left")
        self.assertEqual(track["channels"][0]["keys"][-1], {"tick": "1", "value": None})
        with self.assertRaisesRegex(ValueError, "mapping"):
            capture([fitted(0)], bindings=(Binding("eyes_closed_l", "blink--left"),))

    def test_convert_absolute_positions_with_signed_half_ties(self):
        rate = Fraction(1001, 30_000)
        self.assertEqual([master_ticks(index, 0, rate, 24_000) for index in range(5)],
                         [0, 801, 1602, 2402, 3203])
        self.assertEqual(master_ticks(-1, 0, Fraction(1, 2), 1), -1)
        self.assertEqual(master_ticks(1, 0, Fraction(1, 2), 1), 1)
        self.assertEqual(master_ticks(10_100, 10_000, Fraction(1, 1000), 24_000, -600), 1800)
        self.assertEqual(master_ticks(600_000, 0, Fraction(1, 1000), 24_000), 14_400_000)
        with self.assertRaisesRegex(ValueError, "signed 64-bit"):
            master_ticks(2**63, 0, rate, 24_000)

    def test_capture_recovers_ordered_pts_and_preserves_anatomical_left(self):
        original = [fitted(71), fitted(0, eyes=True), fitted(27, left=0.92)]
        track, evidence = capture(original, length=100)
        reordered = [Observation(frame.pts, frame.shot, tuple(reversed(frame.weights)), frame.observed_eyes)
                     for frame in original]
        result, _ = capture(reordered, 100, tuple(reversed(NAMES)))
        self.assertEqual(track, result)
        self.assertEqual(track["clock"], {"rate": 1000, "length": "100"})
        self.assertEqual(track["schemaVersion"], "bubo-face-track/v1")
        self.assertEqual(track["kind"], "capture")
        self.assertEqual(channel(track, "blink-left")[27], 0.92)
        self.assertEqual(channel(track, "blink-right")[27], 0.1)
        self.assertEqual(channel(track, "gaze-right-left-eye")[0], 0.2)
        self.assertIsNone(channel(track, "gaze-right-left-eye")[27])
        self.assertEqual([record["tick"] for record in evidence], ["0", "27", "71", "100"])
        self.assertEqual(json.loads(json.dumps(track, allow_nan=False)), track)

    def test_short_gap_uses_a_reliable_same_shot_bracket_and_eyes_can_be_missing(self):
        track, evidence = capture([fitted(0, left=0.2, eyes=True), loss(25), loss(43), fitted(60, left=0.8)],
                                  length=90)
        self.assertAlmostEqual(channel(track, "blink-left")[25], 0.45)
        self.assertAlmostEqual(channel(track, "blink-left")[43], 0.63)
        self.assertIsNone(channel(track, "gaze-right-left-eye")[25])
        self.assertEqual([row["state"] for row in evidence], ["fitted", "interpolated", "interpolated",
                                                              "fitted", "terminal"])

    def test_loss_cut_and_discontinuity_stay_missing(self):
        track, evidence = capture([fitted(0), loss(42), fitted(83), fitted(111, "cut"), fitted(220, "cut")],
                                  length=400)
        keys = channel(track, "blink-left")
        for tick in (42, 84, 112, 221, 400):
            self.assertIsNone(keys[tick])
        self.assertIn("lost", {row["state"] for row in evidence})
        self.assertIn("cut", {row["state"] for row in evidence})
        self.assertIn("timestamp-gap", {row["state"] for row in evidence})
        self.assertIn("trailing-gap", {row["state"] for row in evidence})

    def test_disable_gap_filling_without_removing_normal_observations(self):
        track, _ = capture([fitted(0), loss(20), fitted(34), fitted(71)], length=90, gap_ms=0)
        values = channel(track, "blink-left")
        self.assertIsNone(values[20])
        self.assertNotIn(35, values)
        self.assertEqual(values[34], values[71])

    def test_capture_rejects_duplicate_pts_collapsed_ticks_and_cross_shot_reentry(self):
        for frames in ([fitted(0), fitted(0)], [fitted(0), fitted(20, "cut"), fitted(60)]):
            with self.subTest(frames=frames), self.assertRaises(ValueError):
                capture(frames)
        with self.assertRaisesRegex(ValueError, "collapse"):
            capture_track([fitted(0), fitted(1)], NAMES, BINDINGS, rate=1, length=2,
                          timebase=Fraction(1, 10_000), origin=0)

    def test_capture_rejects_malformed_controls_and_missing_only_input(self):
        with self.assertRaisesRegex(ValueError, "no reliable"):
            capture([loss(0)])
        with self.assertRaisesRegex(ValueError, "outside their declared range"):
            capture([Observation(0, "line", (0.1, float("nan"), 0.8, 0.4))])
        with self.assertRaisesRegex(ValueError, "unique"):
            capture([fitted(0)], names=("eyes_closed_l",) * len(NAMES))
        with self.assertRaisesRegex(ValueError, "ambiguous"):
            capture([fitted(0)], bindings=(BINDINGS[0], BINDINGS[0]))

    def test_authored_pose_is_reusable_with_explicit_neutral_and_mask(self):
        cue = [(0, 0), (25, 0.5), (50, 1), (75, 0.5), (100, 0)]
        first = authored_pose_track(NAMES, BINDINGS, (0.0, 0.0, 0.85, 0.4), cue, rate=1000, length=100)
        second = authored_pose_track(NAMES, (Binding("eyes_closed_l", "different-rig-lid"),),
                                     (0.0, 0.0, 0.85, 0.4), cue, rate=1000, length=100)
        self.assertEqual(channel(first, "blink-left"), channel(second, "different-rig-lid"))
        self.assertAlmostEqual(channel(first, "jaw")[25], 0.25)
        self.assertEqual(channel(first, "jaw")[100], 0.1)
        self.assertTrue(all(value is None for value in channel(first, "gaze-right-left-eye").values()))
        with self.assertRaisesRegex(ValueError, "ordered"):
            authored_pose_track(NAMES, BINDINGS, (0.0, 0.0, 0.85, 0.4), [(10, 1), (10, 0)], rate=1000, length=100)

    def test_prepared_roi_unmirrors_pixels_without_swapping_semantic_names(self):
        frames = [CaptureFrame(0, "line", (11, 4, 31, 22)), CaptureFrame(37, "line", None)]
        boxes, observed = source_rois(frames, 100, 50, True)
        self.assertEqual(boxes[0], (69, 4, 89, 22))
        self.assertEqual(observed, [True, False])
        with self.assertRaisesRegex(ValueError, "one prepared"):
            source_rois([CaptureFrame(0, "line", (0, 0, 20, 30, 10, 20, 30, 50))], 100, 50, False)


class GnmWorkerFixtures(unittest.TestCase):
    def test_isolated_bootstrap_does_not_process_site_hooks_and_denies_network(self):
        with fixture_directory() as temporary:
            folder = Path(temporary)
            package_dir = folder / "packages"
            package_dir.mkdir()
            (package_dir / "should_not_run.pth").write_text("import pathlib; pathlib.Path('site-ran').touch()", encoding="utf-8")
            fake_worker = folder / "synthetic.py"
            fake_worker.write_text(
                "import socket, sys\nfrom pathlib import Path\n"
                "assert sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode\n"
                "try:\n    socket.socket()\nexcept PermissionError:\n    Path(sys.argv[2]).write_text('network denied')\n"
                "else:\n    raise RuntimeError('network guard did not run')\n",
                encoding="utf-8")
            bootstrap = Path(worker.__file__).with_name("bootstrap.py")
            version = ".".join(str(value) for value in sys.version_info[:3])
            track = folder / "track.json"
            label = [str(bootstrap), version, sys.base_prefix, str(package_dir), str(fake_worker),
                     "fixture-request", str(track), "fixture-evidence", "0" * 64]
            command = [sys.executable, "-I", "-B", "-S", *label]
            outcome = subprocess.run(command, cwd=folder, capture_output=True, text=True, timeout=15)
            self.assertEqual(outcome.returncode, 0, outcome.stderr)
            self.assertEqual(track.read_text(encoding="utf-8"), "network denied")
            self.assertFalse((folder / "site-ran").exists())
            command[5] = "3.12.not-current"
            wrong_version = subprocess.run(command, cwd=folder, capture_output=True, text=True, timeout=15)
            self.assertNotEqual(wrong_version.returncode, 0)

    def test_pose_worker_has_a_private_exact_output_and_explicit_seed(self):
        with fixture_directory() as temporary:
            folder = Path(temporary)
            packet = self.pose_packet(folder)
            request = folder / "request.json"
            track_file, evidence_file = folder / "track.json", folder / "evidence.json"
            request.write_text(json.dumps(packet), encoding="utf-8")
            digest = sha256(request.read_bytes()).hexdigest()
            result = {"openxrNames": packet["producer"]["openxrNames"]}
            with mock.patch.object(worker.native, "sample_pose", return_value=({"kind": "authored"}, result)) as native_pose:
                with self.assertRaisesRegex(ValueError, "exact protected dispatch"):
                    worker.main([request, track_file, evidence_file, "0" * 64])
                native_pose.assert_not_called()
                worker.main([request, track_file, evidence_file, digest])
                self.assertEqual(native_pose.call_args.kwargs["seed"], 2**64 - 1)
                self.assertEqual(native_pose.call_args.kwargs["length"], 100)
                self.assertNotEqual(native_pose.call_args.args[1].path, Path(packet["models"]["mapper"]))
                self.assertEqual(json.loads(track_file.read_text(encoding="utf-8")), {"kind": "authored"})
                self.assertEqual(json.loads(evidence_file.read_text(encoding="utf-8")), {
                    **result, "producer": packet["producer"], "workerRequestSha256": digest,
                    "workerTrackSha256": sha256(track_file.read_bytes()).hexdigest()
                })
                with self.assertRaisesRegex(ValueError, "fresh files"):
                    worker.main([request, track_file, evidence_file, digest])
            packet["pose"]["seed"] = "-1"
            with self.assertRaisesRegex(ValueError, "64-bit seed"):
                worker.run(packet, checkpoint_parent=folder)

    @staticmethod
    def pose_packet(folder):
        models, files = {}, {}
        names = [*NAMES, *(f"test_{index}" for index in range(64))]
        for role, filename in {"headBasis": "head.npz", "mapper": "model.tflite", "decoder": "decoder.npz",
                               "mapperMetadata": "metadata.json"}.items():
            file = folder / filename
            payload = json.dumps({"output_expression_names": names}).encode() if role == "mapperMetadata" else role.encode()
            file.write_bytes(payload)
            if role != "mapperMetadata":
                models[role] = str(file)
            files[role] = {"path": filename, "sha256": sha256(payload).hexdigest()}
        selection = dict.fromkeys(("installation", "terms", "source", "authorization"), files["headBasis"])
        return {"schemaVersion": "bubo-gnm-worker-request/v2", "operation": "poses", "models": models,
                "clock": {"rate": 1000, "length": "100"},
                "producer": {"schemaVersion": "bubo-gnm-producer/v1", "attempt": "fixture", "sourceRevision": worker.SOURCE_REVISION,
                             "modelId": "fixture", "selection": {**selection, "backend": "gnm-head"},
                             "files": files, "openxrNames": names},
                "bindings": [{"providerName": "eyes_closed_l", "semanticId": "blink-left", "neutral": 0}],
                "pose": {"label": "WINK_LEFT", "seed": str(2**64 - 1),
                         "cue": [{"tick": "0", "value": 0}, {"tick": "100", "value": 0}]}}

    def test_compatible_mapper_and_order_substitutions_fail_before_publication(self):
        with fixture_directory() as temporary:
            folder = Path(temporary)
            for role in ("mapper", "mapperMetadata"):
                with self.subTest(role=role), mock.patch.object(worker.native, "sample_pose") as native_pose:
                    packet = self.pose_packet(folder)
                    file = folder / packet["producer"]["files"][role]["path"]
                    file.write_bytes(file.read_bytes() + b" ")
                    with self.assertRaisesRegex(ValueError, "authorized OpenXR producer"):
                        worker.run(packet, checkpoint_parent=folder)
                    native_pose.assert_not_called()
            packet = self.pose_packet(folder)
            order = packet["producer"]["openxrNames"]
            other_names = [order[1], order[0], *order[2:]]
            with mock.patch.object(worker.native, "sample_pose", return_value=({"kind": "authored"}, {"openxrNames": other_names})):
                with self.assertRaisesRegex(ValueError, "different OpenXR channel layout"):
                    worker.run(packet, checkpoint_parent=folder)

    def test_post_snapshot_compatible_mapper_is_never_consumed(self):
        with fixture_directory() as temporary:
            folder = Path(temporary)
            packet = self.pose_packet(folder)
            original = Path(packet["models"]["mapper"]).read_bytes()
            replacement = folder / "compatible.tflite"
            replacement.write_bytes(original.upper())
            names = tuple(packet["producer"]["openxrNames"])
            basis_names = tuple(f"pca_{index}" for index in range(383))
            version = SimpleNamespace(V4="fixture-v4")
            geometry = SimpleNamespace(major_version=version.V4, variant=SimpleNamespace(name="HEAD"),
                                       expression_names=basis_names)
            metadata = SimpleNamespace(gnm_shape_version=SimpleNamespace(name="V4_0"),
                                       input_expression_names=basis_names, output_expression_names=names)
            mapper = SimpleNamespace(input_dimension=383, output_dimension=68, metadata=metadata)
            from_bytes = mock.Mock(return_value=mapper)
            upstream = {
                "gnm": SimpleNamespace(gnm_specs=SimpleNamespace(GNMMajorVersion=version)),
                "gnm.shape": SimpleNamespace(gnm_numpy=SimpleNamespace(
                    GNM=SimpleNamespace(from_custom_file=lambda _: geometry))),
                "gnm.shape.conversion.openxr.pca_to_openxr": SimpleNamespace(
                    expression_mapper=SimpleNamespace(ExpressionMapper=SimpleNamespace(from_tflite_bytes=from_bytes)),
                    expression_mapper_metadata=SimpleNamespace(ExpressionMapperMetadata=SimpleNamespace(
                        from_json_dict=lambda _: metadata))),
            }

            def consume(head, snapshot, metadata_snapshot, _decoder, **selected):
                with mock.patch.dict(sys.modules, upstream):
                    return_value = worker.native.load_basis_and_mapper(head, snapshot, metadata_snapshot,
                                                                      selected["openxr_names"])
                self.assertEqual(return_value[2], names)
                return {"kind": "authored"}, {"openxrNames": names}

            original_snapshot = worker.snapshot
            attempts = []

            def replace_after_snapshot(file, target, reference, limit, leases):
                if target.name == "decoder.npz":
                    consumed_path = target.parent / "model.tflite"
                    self.assertEqual(consumed_path.read_bytes(), original)
                    if os.name == "nt":
                        with self.assertRaises(PermissionError):
                            replacement.replace(consumed_path)
                        with self.assertRaises(PermissionError):
                            consumed_path.write_bytes(replacement.read_bytes())
                    else:
                        replacement.replace(consumed_path)
                        self.assertEqual(consumed_path.read_bytes(), original.upper())
                    attempts.append(consumed_path)
                return original_snapshot(file, target, reference, limit, leases)

            with (
                mock.patch.object(worker, "snapshot", side_effect=replace_after_snapshot),
                mock.patch.object(worker.native, "sample_pose", side_effect=consume),
            ):
                worker.run(packet, checkpoint_parent=folder)
            self.assertEqual(len(attempts), 1)
            from_bytes.assert_called_once_with(original, gnm_version=version.V4, metadata=metadata)
            self.assertFalse(attempts[0].exists())

    @unittest.skipUnless(os.name == "nt", "Windows junction and read-sharing fixture.")
    def test_path_loader_cannot_reopen_through_a_replaced_ancestor(self):
        with fixture_directory() as temporary:
            folder = Path(temporary).resolve()
            active, retired = folder / "active", folder / "retired"
            for name, value in (("approved", b"approved"), ("substitute", b"different")):
                directory = folder / name
                directory.mkdir()
                (directory / "head.npz").write_bytes(value)

            def junction(target):
                command = Path(os.environ["SystemRoot"]) / "System32" / "cmd.exe"
                result = subprocess.run([str(command), "/d", "/c", "mklink", "/J", "active", target],
                                        cwd=folder, capture_output=True, text=True, timeout=15)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertTrue(active.is_junction())

            # The original leaf-only read lease stays valid even after the real
            # junction is renamed and the same pathname points elsewhere.
            junction("approved")
            with worker.native.snapshot_reader(active / "head.npz") as leaf:
                self.assertEqual(active.resolve().parent, folder)
                self.assertEqual(retired.parent.resolve(), folder)
                active.rename(retired)
                junction("substitute")
                self.assertEqual(leaf.read(), b"approved")
                self.assertEqual((active / "head.npz").read_bytes(), b"different")
            with ExitStack() as leases:
                with self.assertRaisesRegex(ValueError, "reparse point"):
                    worker.native.pin_snapshot_ancestors(active, leases)
            active.rmdir()
            retired.rmdir()

            parent = folder / "outer"
            attempt = parent / "attempt"
            attempt.mkdir(parents=True)
            packet = self.pose_packet(folder)
            expected = Path(packet["models"]["headBasis"]).read_bytes()
            observed = []

            def reopen_head(head, _mapper, _metadata, _decoder, **selected):
                for directory in (parent, attempt, head.parent):
                    renamed = directory.with_name("redirect-intent")
                    self.assertTrue(directory.resolve().is_relative_to(folder))
                    self.assertTrue(renamed.parent.resolve().is_relative_to(folder))
                    with self.assertRaises(PermissionError):
                        directory.rename(renamed)
                observed.append(head.read_bytes())
                return {"kind": "authored"}, {"openxrNames": selected["openxr_names"]}

            with mock.patch.object(worker.native, "sample_pose", side_effect=reopen_head):
                worker.run(packet, checkpoint_parent=attempt)
            self.assertEqual(observed, [expected])
            self.assertEqual(list(attempt.iterdir()), [])

            checkpoint_source = folder / "approved"
            metadata, model = b"{}", b"synthetic checkpoint"
            (checkpoint_source / "metadata.json").write_bytes(metadata)
            (checkpoint_source / "model.tflite").write_bytes(model)
            with ExitStack() as leases:
                worker.native.pin_snapshot_ancestors(attempt, leases)
                checkpoint = Path(verified_checkpoint(
                    checkpoint_source, (len(metadata), sha256(metadata).hexdigest()),
                    (len(model), sha256(model).hexdigest()), attempt / "glr", leases))
                self.assertTrue(checkpoint.resolve().is_relative_to(folder))
                with self.assertRaises(PermissionError):
                    checkpoint.rename(attempt / "redirected-glr")
                self.assertEqual((checkpoint / "model.tflite").read_bytes(), model)
            parent.rename(folder / "retired-outer")

    def test_mapper_replaced_after_copy_before_lease_is_rejected_before_sdk(self):
        with fixture_directory() as temporary:
            folder = Path(temporary)
            packet = self.pose_packet(folder)
            copy = worker.native.verify_checkpoint_file

            def altered_copy(source, output, size, expected, label):
                copy(source, output, size, expected, label)
                if output.name == "model.tflite":
                    output.write_bytes(output.read_bytes().upper())

            with (
                mock.patch.object(worker.native, "verify_checkpoint_file", side_effect=altered_copy),
                mock.patch.object(worker.native, "sample_pose") as sample,
            ):
                with self.assertRaisesRegex(ValueError, "leased GNM snapshot"):
                    worker.run(packet, checkpoint_parent=folder)
                sample.assert_not_called()

    def test_capture_timeline_preserves_pts_and_explicit_missing_regions(self):
        with fixture_directory() as temporary:
            file = Path(temporary) / "timeline.json"
            value = {"schemaVersion": "bubo-gnm-prepared-timeline/v1", "timebase": {"numerator": 1, "denominator": 1000},
                     "origin": "1500", "offset": "-2", "mirrored": True, "frames": [
                         {"pts": "1537", "shot": "selected", "roi": [1, 2, 20, 30]},
                         {"pts": "1555", "shot": "selected", "roi": None}]}
            file.write_text(json.dumps(value), encoding="utf-8")
            frames, timebase, origin, offset, mirrored = worker.capture_timeline(file)
            self.assertEqual((timebase, origin, offset, mirrored), (Fraction(1, 1000), 1500, -2, True))
            self.assertEqual(frames[0], CaptureFrame(1537, "selected", (1, 2, 20, 30)))
            self.assertIsNone(frames[1].roi)
            file.write_text('{"frames":[],"frames":[]}', encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Duplicate"):
                worker.capture_timeline(file)


if __name__ == "__main__":
    unittest.main(verbosity=2)
