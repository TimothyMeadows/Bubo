"""Local-only GNM v4 adapters. The caller owns installation, rights and process limits."""

from dataclasses import dataclass
from hashlib import sha256
from itertools import groupby
import json
import os
from pathlib import Path
from shutil import disk_usage
import stat
from typing import BinaryIO

from track import (
    EXPRESSION_DIMENSION, EXPRESSION_LABELS, LANDMARK_COUNT, MAX_FRAMES, OPENXR_DIMENSION,
    SOURCE_REVISION, Observation, authored_pose_track, bind_names, capture_track, checked_number,
    checked_ticks, master_ticks, validate_clock,
)


MAX_WINDOW_FRAMES = 240
OVERLAP_FRAMES = 24
MAX_CAPTURE_BYTES = 512 * 1024 * 1024
GLR_REVISION = "e7139c988ea7c1c6f0fc481fc0a5d7198f0f217a"
GMR_REVISION = "d035e2875e132e7b82924862c5e05974b041364c"
GLR_METADATA = (74_506, "6e3426d4e9d84eeef0fc6fd29b00ed01ce7ea57d7da85e729a00c16bf41102b2")
GLR_PRESETS = {
    "edge_xxs": (33_359_088, "3bc19356b095dd4973e9781c771eb0838787f7dc5c3e1544b56c7670d01cb174"),
    "vit_large": (1_587_717_808, "78a9d416fa61f290d0c1a22be8a60626e0b6ce4befab048b8f8ba0e5039459cc"),
}
GMR_METADATA = (1_615, "2f5a27643cbf29a6d534668f2228aa8b86e2d701e61c9c78d19225025dad15e8")
GMR_CHECKPOINT = (1_872_660_656, "6ad55f8ce0404940b7ac1da758ec7a663f7b433de20f6d3146c41506ddf7e877")


@dataclass(frozen=True)
class CaptureFrame:
    pts: int
    shot: str
    roi: tuple[float, float, float, float] | None


@dataclass(frozen=True)
class WindowFit:
    observations: list[Observation]
    counts: list[int]
    calibration: object = None
    boundary: object = None
    seeded_frames: int = 0


@dataclass(frozen=True)
class FitBoundary:
    reliable: tuple[bool, ...]
    values: tuple


@dataclass(frozen=True)
class VerifiedSnapshot:
    path: Path
    stream: BinaryIO
    size: int
    digest: str

    def read_bytes(self):
        self.stream.seek(0)
        data = self.stream.read(self.size + 1)
        if len(data) != self.size or sha256(data).hexdigest() != self.digest:
            raise ValueError("The consumed GNM snapshot differs from the authorized OpenXR producer.")
        return data


def windows_snapshot_handle(path, *, directory):
    import ctypes
    from ctypes import wintypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    create = kernel.CreateFileW
    create.restype = wintypes.HANDLE
    create.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                       wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    generic_read, share_read, open_existing = 0x80000000, 1, 3
    open_reparse_point, backup_semantics = 0x00200000, 0x02000000
    flags = open_reparse_point | (backup_semantics if directory else 0)
    handle = create(str(path), generic_read, share_read, None, open_existing, flags, None)
    if handle is None or handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    close = kernel.CloseHandle
    close.argtypes = [wintypes.HANDLE]
    close.restype = wintypes.BOOL
    try:
        get_info = kernel.GetFileInformationByHandleEx
        get_info.argtypes = [wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID, wintypes.DWORD]
        get_info.restype = wintypes.BOOL
        # FileAttributeTagInfo contains two DWORDs, FileAttributes and ReparseTag.
        info = (wintypes.DWORD * 2)()
        if not get_info(handle, 9, ctypes.byref(info), ctypes.sizeof(info)):
            raise ctypes.WinError(ctypes.get_last_error())
        attributes = info[0]
        if attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or bool(attributes & stat.FILE_ATTRIBUTE_DIRECTORY) != directory:
            raise ValueError("A GNM snapshot lease cannot open a reparse point or a different file type.")
    except BaseException:
        close(handle)
        raise
    return kernel, handle


def pin_snapshot_directory(path, leases):
    if os.name == "nt":
        kernel, handle = windows_snapshot_handle(path, directory=True)
        leases.callback(kernel.CloseHandle, handle)


def pin_snapshot_ancestors(path, leases):
    path = Path(path)
    if not path.is_absolute() or ".." in path.parts:
        raise ValueError("GNM snapshots need an exact absolute ancestor chain.")
    # Each parent stays protected while its child is opened. OPEN_REPARSE_POINT
    # applies to the current leaf so its handle can expose a reparse tag.
    for directory in reversed((path, *path.parents)):
        pin_snapshot_directory(directory, leases)


def snapshot_reader(path):
    if os.name != "nt":
        return path.open("rb")
    import msvcrt

    kernel, handle = windows_snapshot_handle(path, directory=False)
    try:
        descriptor = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
    except OSError:
        kernel.CloseHandle(handle)
        raise
    try:
        return os.fdopen(descriptor, "rb")
    except OSError:
        os.close(descriptor)
        raise


def pin_snapshot(path, size, expected, leases):
    stream = leases.enter_context(snapshot_reader(path))
    digest = sha256()
    count = 0
    if os.fstat(stream.fileno()).st_size != size:
        raise ValueError("The leased GNM snapshot length differs from its verified input.")
    while chunk := stream.read(1024 * 1024):
        count += len(chunk)
        if count > size:
            raise ValueError("The leased GNM snapshot exceeded its verified input length.")
        digest.update(chunk)
    if count != size or digest.hexdigest() != expected:
        raise ValueError("The leased GNM snapshot differs from the authorized OpenXR producer.")
    stream.seek(0)
    return VerifiedSnapshot(path, stream, size, expected)


def local_file(path, suffix):
    path = Path(path)
    if not path.is_absolute() or path.suffix != suffix or path.is_symlink() or not path.is_file():
        raise ValueError("GNM requires an admitted local model file of the declared type.")
    return str(path)


def verified_checkpoint(path, metadata, checkpoint, snapshot, leases=None):
    path = Path(path)
    snapshot = Path(snapshot)
    if not path.is_absolute() or path.is_symlink() or not path.is_dir() or path.resolve(strict=True) != path:
        raise ValueError("GNM requires an admitted local checkpoint directory.")
    if (not snapshot.is_absolute() or snapshot.exists() or not snapshot.parent.is_dir()
            or snapshot.parent.resolve(strict=True) != snapshot.parent or snapshot.is_relative_to(path)):
        raise ValueError("GNM checkpoints require a fresh worker-private snapshot directory.")
    if disk_usage(snapshot.parent).free < metadata[0] + checkpoint[0]:
        raise ValueError("Insufficient local disk space to snapshot the verified checkpoint.")
    snapshot.mkdir(mode=0o700)
    if leases is not None:
        pin_snapshot_directory(snapshot, leases)
    for name, (size, expected) in (("metadata.json", metadata), ("model.tflite", checkpoint)):
        file = Path(local_file(path / name, Path(name).suffix))
        verify_checkpoint_file(file, snapshot / name, size, expected)
        if leases is not None:
            pin_snapshot(snapshot / name, size, expected, leases)
    return str(snapshot)


def verify_checkpoint_file(source, output, size, expected, label="its pinned official preset"):
    if source.stat().st_size != size:
        raise ValueError(f"The local GNM file differs from {label}.")
    count, digest = 0, sha256()
    with source.open("rb") as incoming, output.open("xb") as outgoing:
        while chunk := incoming.read(1024 * 1024):
            count += len(chunk)
            if count > size:
                raise ValueError("The local GNM file exceeded its pinned length.")
            digest.update(chunk)
            outgoing.write(chunk)
    if count != size or digest.hexdigest() != expected:
        raise ValueError(f"The local GNM file differs from {label}.")


def fitter_device(jax, accelerator):
    if accelerator not in {"cpu", "gpu"}:
        raise ValueError("The GNM fitter requires an explicit CPU or GPU device.")
    devices = jax.devices(accelerator)
    if not devices or devices[0].platform != accelerator:
        raise ValueError("The requested GNM fitting device is unavailable.")
    return devices[0]


def load_basis_and_mapper(head_basis, mapper_snapshot, mapper_metadata, expected_names):
    from gnm import gnm_specs
    from gnm.shape import gnm_numpy
    from gnm.shape.conversion.openxr.pca_to_openxr import expression_mapper, expression_mapper_metadata

    metadata = expression_mapper_metadata.ExpressionMapperMetadata.from_json_dict(
        json.loads(mapper_metadata.read_bytes().decode("utf-8")))
    mapper = expression_mapper.ExpressionMapper.from_tflite_bytes(
        mapper_snapshot.read_bytes(), gnm_version=gnm_specs.GNMMajorVersion.V4, metadata=metadata)
    gnm_head = gnm_numpy.GNM.from_custom_file(local_file(head_basis, ".npz"))
    metadata = mapper.metadata
    if (gnm_head.major_version != gnm_specs.GNMMajorVersion.V4 or gnm_head.variant.name != "HEAD"
            or mapper.input_dimension != EXPRESSION_DIMENSION or mapper.output_dimension != OPENXR_DIMENSION
            or metadata is None or metadata.gnm_shape_version.name != "V4_0"
            or tuple(gnm_head.expression_names) != tuple(metadata.input_expression_names)):
        raise ValueError("Installed GNM Head and OpenXR mapper must use the same full v4.0 expression basis.")
    names = tuple(metadata.output_expression_names)
    if len(names) != OPENXR_DIMENSION or len(set(names)) != OPENXR_DIMENSION or names != tuple(expected_names):
        raise ValueError("The loaded OpenXR mapper does not match the exact admitted output names and order.")
    return gnm_head, mapper, names


def sample_pose(head_basis, mapper_snapshot, mapper_metadata, decoder_file, *, openxr_names, label, seed, bindings, cue, rate, length):
    """Run the semantic decoder once with an explicit seed and build an authored source."""
    import numpy as np
    from gnm.shape import semantic_sampler

    validate_clock(rate, length)
    if label not in EXPRESSION_LABELS or type(seed) is not int or not 0 <= seed < 2**64:
        raise ValueError("Select a supported GNM semantic pose and an unsigned 64-bit seed.")
    _, mapper, names = load_basis_and_mapper(head_basis, mapper_snapshot, mapper_metadata, openxr_names)
    bind_names(names, bindings)
    sampler = semantic_sampler.ExpressionSampler.from_custom_file(local_file(decoder_file, ".npz"))
    labels = tuple(name.upper() for name in sampler.expression_names)
    if labels != EXPRESSION_LABELS:
        raise ValueError("The semantic decoder labels differ from the pinned GNM contract.")
    coefficients = sampler.sample_expression(semantic_sampler.Expression[label], num_samples=1,
                                             rng=np.random.default_rng(seed))
    if coefficients.shape != (1, EXPRESSION_DIMENSION) or not np.isfinite(coefficients).all():
        raise ValueError("GNM semantic output does not match the selected full Head basis.")
    weights = mapper(coefficients)
    if weights.shape != (1, OPENXR_DIMENSION):
        raise ValueError("GNM mapper returned an unexpected output layout.")
    track = authored_pose_track(names, bindings, tuple(float(weight) for weight in weights[0]), cue,
                                rate=rate, length=length)
    return track, {"sourceRevision": SOURCE_REVISION, "label": label, "seed": str(seed), "openxrNames": names,
                   "basis": "full-head-v4.0", "dimensions": EXPRESSION_DIMENSION,
                   "coefficients": coefficients[0].tolist(), "eyesObserved": False}


def source_rois(frames, width, height, mirrored):
    """Resolve explicitly selected boxes into the oriented, anatomically unmirrored frame."""
    if type(mirrored) is not bool:
        raise ValueError("The capture orientation must explicitly declare mirroring.")
    boxes, selected = [], []
    for frame in frames:
        if frame.roi is None:
            boxes.append((0.0, 0.0, float(width), float(height)))
            selected.append(False)
            continue
        if len(frame.roi) != 4:
            raise ValueError("Each frame permits one prepared performer ROI or an explicit loss.")
        x1, y1, x2, y2 = frame.roi
        x1, x2 = (checked_number(value, 0, width) for value in (x1, x2))
        y1, y2 = (checked_number(value, 0, height) for value in (y1, y2))
        if x2 - x1 < 2 or y2 - y1 < 2:
            raise ValueError("A selected performer ROI has no usable area.")
        boxes.append((width - x2, y1, width - x1, y2) if mirrored else (x1, y1, x2, y2))
        selected.append(True)
    return boxes, selected


def stitch_overlap(previous, incoming, names):
    """Blend only duplicate observations, using their original presentation time."""
    first, last = incoming[0].pts, incoming[-1].pts
    gaze = tuple(name.startswith("eyes_look_") for name in names)
    rows = []
    both, one, neither, compared, difference, maximum = 0, 0, 0, 0, 0.0, 0.0
    for left, right in zip(previous, incoming, strict=True):
        if (left.pts, left.shot) != (right.pts, right.shot):
            raise ValueError("GNM overlap must refer to the same prepared frames within a shot.")
        if left.weights is None or right.weights is None:
            if left.weights is not None or right.weights is not None:
                one += 1
            else:
                neither += 1
            rows.append(right if left.weights is None else left)
            continue
        both += 1
        blend = (right.pts - first) / (last - first)
        weights = []
        for a, b, is_gaze in zip(left.weights, right.weights, gaze, strict=True):
            if is_gaze and not (left.observed_eyes and right.observed_eyes):
                weights.append(b if right.observed_eyes else a)
                continue
            delta = abs(b - a)
            difference += delta
            maximum = max(maximum, delta)
            compared += 1
            weights.append((1 - blend) * a + blend * b)
        rows.append(Observation(right.pts, right.shot, tuple(weights), left.observed_eyes or right.observed_eyes))
    return rows, {"firstPts": str(first), "lastPts": str(last), "bothFitted": both, "singleFitted": one,
                  "neitherFitted": neither, "comparedWeights": compared, "maxWeightDelta": maximum if compared else None,
                  "meanAbsoluteWeightDelta": difference / compared if compared else None}


def fit_overlapping_windows(frames, names, fit, *, window_frames=MAX_WINDOW_FRAMES, overlap=OVERLAP_FRAMES):
    """Carry a shot's calibration and one bounded boundary between calls to a fitted provider."""
    if (not 4 <= window_frames <= MAX_WINDOW_FRAMES or not 2 <= overlap <= window_frames // 2
            or not 1 <= len(frames) <= MAX_FRAMES):
        raise ValueError("Invalid GNM capture window and overlap bounds.")
    shot = frames[0].shot
    if (any(frame.shot != shot for frame in frames)
            or any(right.pts <= left.pts for left, right in zip(frames, frames[1:]))):
        raise ValueError("GNM capture windows require one shot with ordered presentation positions.")
    observations, counts, windows, seams = [], [], [], []
    calibration, boundary = None, None
    for start in range(0, len(frames), window_frames - overlap):
        stop = min(start + window_frames, len(frames))
        result = fit(start, stop, calibration, boundary)
        if (len(result.observations) != stop - start or len(result.counts) != stop - start
                or any((row.pts, row.shot) != (frame.pts, frame.shot)
                       for row, frame in zip(result.observations, frames[start:stop], strict=True))):
            raise ValueError("GNM window observations do not match the admitted frame sequence.")
        windows.append({"firstPts": str(frames[start].pts), "lastPts": str(frames[stop - 1].pts),
                        "frames": stop - start, "fitted": sum(row.weights is not None for row in result.observations),
                        "retainedCalibration": calibration is not None and result.calibration is not None,
                        "seededFrames": result.seeded_frames})
        if calibration is None:
            calibration = result.calibration
        boundary = result.boundary
        duplicate = len(observations) - start
        if duplicate:
            rows, seam = stitch_overlap(observations[start:], result.observations[:duplicate], names)
            observations[start:] = rows
            counts[start:] = map(max, zip(counts[start:], result.counts[:duplicate], strict=True))
            seams.append(seam)
        observations.extend(result.observations[duplicate:])
        counts.extend(result.counts[duplicate:])
        if stop == len(frames):
            break
    return observations, counts, {"shot": shot, "windows": windows, "seams": seams}


def overlap_seed_indices(boundary, reliable):
    if boundary is None:
        return []
    return [index for index, valid in enumerate(boundary.reliable) if valid and reliable[index]]


CAMERA_PARAMETERS = ("focal_length", "principal_point", "image_size", "position", "rotation")


def create_window_fitter(head, landmark_model, gmr_model):
    import jax.numpy as jnp
    import numpy as np
    from gnm.prediction.fitter import bounding_box, collection, first_order_fitter, forward, parameters
    from gnm.prediction.fitter.losses import face_losses
    from gnm.prediction.fitter.processors import box, gmr, image_io, intrinsics, landmark_weights
    from gnm.prediction.fitter.processors import landmarks, pipeline, pnp_initializer
    from gnm.prediction.fitter.scenarios import collection_builder, presets, scenario
    from gnm.shape import gnm_jax

    model = gnm_jax.GNM.from_gnm(head)
    stages = presets.video_preset()
    full = first_order_fitter.FirstOrderFitter(
        stages=stages, forward_fn=lambda parameters, collection: forward.landmark_fitting_forward(
            gnm_jnp=model, parameters=parameters, collection=collection),
        losses=face_losses.build_face_loss(gnm_np=head), verbose=False)
    continuation = full.replace(stages=stages[1:])
    regress = gmr.GMRProcessor(model=gmr_model, gnm_np=head)
    initialize_pose = pnp_initializer.GNMPnPInitializer(gnm_np=head)

    def fit(images, boxes, selected, calibration, boundary, minimum_landmarks):
        size = len(images)
        prepared_boxes = bounding_box.BoundingBox.create(
            xyxy=np.asarray(boxes, dtype=np.float32), mask=np.asarray(selected, dtype=bool).reshape(1, -1, 1))
        builder = collection_builder.CollectionBuilder.from_scenario(
            scenario.Scenario.SINGLE_PERSON_VIDEO, gnm_np=head,
            image_processor=image_io.ImageProcessor.from_images(list(images)))
        steps = pipeline.ProcessorPipeline(processors=(
            builder.processors[0], box.ConstantBoxProcessor.create(prepared_boxes),
            landmarks.DenseLandmarksProcessor(model=landmark_model, refinement_steps=1),
            *builder.processors[1:], landmark_weights.OutOfFrameWeightsProcessor(),
            intrinsics.IntrinsicsFromImageSizeProcessor(),
        ))
        observed, initial = steps.process(collection.Collection(), parameters.FittingParameters())
        valid = np.asarray(observed.landmark_mask)
        precision = np.asarray(observed.weights)
        if (valid.shape != (1, size, 1, LANDMARK_COUNT) or precision.shape != valid.shape
                or not np.isfinite(precision).all()):
            raise ValueError("GNM did not return finite 729-landmark observation weights for this take.")
        counts = (valid & (precision > 0))[0, :, 0].sum(axis=-1)
        reliable = np.asarray(selected, dtype=bool) & (counts >= minimum_landmarks)
        if not reliable.any():
            return None, None, counts, None, None, 0
        if calibration is not None:
            identity, camera = calibration
            initial = initial.replace(camera=camera)
        observed, initial = regress.process(observed, initial)
        if calibration is not None:
            initial = initial.replace(gnm=initial.gnm.replace(identity=identity))
        observed, initial = initialize_pose.process(observed, initial)
        seeded = overlap_seed_indices(boundary, reliable)
        pose_fields = ("expression", "rotations", "translation")
        if seeded:
            updates = {}
            seed_indices = jnp.asarray(seeded)
            for name, previous in zip(pose_fields, boundary.values, strict=True):
                parameter = getattr(initial.gnm, name)
                value = jnp.asarray(parameter.value).at[:, seed_indices].set(previous[:, seeded])
                updates[name] = parameter.replace(value=value)
            initial = initial.replace(gnm=initial.gnm.replace(**updates))
        solved = (continuation if calibration is not None else full).fit(observed, initial).parameters
        previous_values = tuple(np.asarray(getattr(solved.gnm, name).value) for name in pose_fields)
        expression, rotations, translation = previous_values
        if (expression.shape != (1, size, 1, EXPRESSION_DIMENSION)
                or rotations.shape != (1, size, 1, head.num_joints, 3) or translation.shape != (1, size, 1, 3)):
            raise ValueError("GNM did not return the expected single-performer Head sample layout.")
        fitted_identity = np.asarray(solved.gnm.identity.value)
        camera_values = [np.asarray(getattr(solved.camera, name).value) for name in CAMERA_PARAMETERS]
        if fitted_identity.shape != (1, 1, 1, head.identity_dim) or not np.isfinite(fitted_identity).all() or any(
                not np.isfinite(value).all() for value in camera_values):
            raise ValueError("GNM did not return a finite shared identity and camera.")
        if calibration is not None and (not np.array_equal(fitted_identity, np.asarray(identity.value))
                or any(not np.array_equal(value, np.asarray(getattr(camera, name).value))
                       for name, value in zip(CAMERA_PARAMETERS, camera_values, strict=True))):
            raise ValueError("GNM changed the frozen shot identity or camera during continuation.")
        if calibration is None:
            camera = solved.camera.replace(**{
                name: getattr(solved.camera, name).replace(optimize=False) for name in CAMERA_PARAMETERS})
            calibration = solved.gnm.identity.replace(optimize=False), camera
        finite_pose = tuple(all(np.isfinite(value[:, index]).all() for value in previous_values)
                            for index in range(size))
        boundary = FitBoundary(tuple(bool(valid and finite) for valid, finite in
                                     zip(reliable[-OVERLAP_FRAMES:], finite_pose[-OVERLAP_FRAMES:], strict=True)),
                               tuple(value[:, -OVERLAP_FRAMES:].copy() for value in previous_values))
        if not (reliable & np.isfinite(expression[0, :, 0]).all(axis=-1)).any():
            calibration, boundary = None, None
        return expression[0, :, 0], rotations[0, :, 0], counts, calibration, boundary, len(seeded)

    return fit


def fit_capture(images, frames, head_basis, mapper_snapshot, mapper_metadata, glr_checkpoint, gmr_checkpoint, *, openxr_names,
                bindings, rate, length, timebase, origin, offset, mirrored, accelerator,
                glr_preset, minimum_landmarks, capture_eyes, checkpoint_workspace, leases, maximum_gap_ms=80):
    """Fit staged RGB frames and selected ROIs. Decoder, scope and model digests are host inputs."""
    import jax
    import numpy as np
    from gnm.prediction import gnm_loader
    from gnm.prediction.predictors import gmr, landmarks
    from gnm.shape.conversion.openxr.pca_to_openxr import eye_look_converter

    validate_clock(rate, length)
    if (not isinstance(images, np.ndarray) or images.dtype != np.uint8 or images.ndim != 4
            or images.shape[-1] != 3 or images.nbytes > MAX_CAPTURE_BYTES
            or not 1 <= len(images) == len(frames) <= MAX_FRAMES or min(images.shape[1:3]) < 2):
        raise ValueError("Expected bounded, prepared source RGB frames without embedded audio.")
    if (accelerator not in {"cpu", "gpu"} or glr_preset not in {"edge_xxs", "vit_large"}
            or type(minimum_landmarks) is not int or not LANDMARK_COUNT // 2 <= minimum_landmarks <= LANDMARK_COUNT
            or type(capture_eyes) is not bool or type(maximum_gap_ms) is not int or not 0 <= maximum_gap_ms <= 80):
        raise ValueError("Select a valid capture profile with explicit acceleration and visibility limits.")
    if any(not isinstance(frame, CaptureFrame) for frame in frames):
        raise ValueError("Capture fitting needs exactly one authorized prepared ROI per frame.")
    order = sorted(range(len(frames)), key=lambda index: checked_ticks(frames[index].pts))
    ordered = [frames[index] for index in order]
    ticks = [master_ticks(frame.pts, origin, timebase, rate, offset) for frame in ordered]
    if ticks[0] < 0 or ticks[-1] >= length or any(right <= left for left, right in zip(ticks, ticks[1:])):
        raise ValueError("Capture positions collapse, repeat or fall outside the playable interval.")
    height, width = images.shape[1:3]
    boxes, selected = source_rois(ordered, width, height, mirrored)
    if not any(selected):
        raise ValueError("No selected performer is visible in the prepared capture.")
    shots = [(shot, list(indices)) for shot, indices in groupby(range(len(ordered)), lambda index: ordered[index].shot)]
    if len({shot for shot, _ in shots}) != len(shots):
        raise ValueError("A closed shot cannot resume later in the same capture.")

    workspace = Path(checkpoint_workspace)
    glr = verified_checkpoint(glr_checkpoint, GLR_METADATA, GLR_PRESETS[glr_preset], workspace / "glr", leases)
    gmr_path = verified_checkpoint(gmr_checkpoint, GMR_METADATA, GMR_CHECKPOINT, workspace / "gmr", leases)
    device = fitter_device(jax, accelerator)
    head, mapper, names = load_basis_and_mapper(head_basis, mapper_snapshot, mapper_metadata, openxr_names)
    bind_names(names, bindings)
    gnm_loader.register_fitter_vertex_groups(head)
    landmark_model = landmarks.LandmarkModel.from_custom_dir(glr, accelerator=accelerator)
    gmr_model = gmr.GMRModel.from_custom_dir(gmr_path, accelerator=accelerator,
                                            signature="inference_with_camera_to_image")
    if landmark_model.num_landmarks != LANDMARK_COUNT:
        raise ValueError("The selected GLR checkpoint must supply the full 729-landmark layout.")
    joint_names = tuple(head.joint_names)
    eyes = (joint_names.index("left_eye"), joint_names.index("right_eye")) if (
        capture_eyes and joint_names.count("left_eye") == joint_names.count("right_eye") == 1) else None
    eye_mapper = eye_look_converter.EyeLookConverter(names) if eyes is not None else None

    with jax.default_device(device):
        fit_window = create_window_fitter(head, landmark_model, gmr_model)
    columns = slice(None, None, -1 if mirrored else 1)
    observations, counts, window_evidence = [], [], []
    single_window_shots = 0
    for shot, indices in shots:
        sample_frames = [ordered[index] for index in indices]

        def fit(start, stop, calibration, boundary):
            window = sample_frames[start:stop]
            window_indices = indices[start:stop]
            selection = [selected[index] for index in window_indices]
            missing = [Observation(frame.pts, shot, None) for frame in window]
            if not any(selection):
                return WindowFit(missing, [0] * len(window))
            inputs = np.ascontiguousarray(images[[order[index] for index in window_indices], :, columns])
            with jax.default_device(device):
                expression, rotations, landmark_counts, calibration, boundary, seeded = fit_window(
                    inputs, [boxes[index] for index in window_indices], selection, calibration, boundary,
                    minimum_landmarks)
            landmark_counts = [int(count) for count in landmark_counts]
            if expression is None:
                return WindowFit(missing, landmark_counts)
            for index, frame in enumerate(window):
                if (not selection[index] or landmark_counts[index] < minimum_landmarks
                        or not np.isfinite(expression[index]).all()):
                    continue
                weights = mapper(expression[index])
                eye_valid = eyes is not None and np.isfinite(rotations[index, list(eyes)]).all()
                if eye_valid:
                    left, right = eyes
                    weights = eye_mapper(weights, rotations[index, left], rotations[index, right])
                if weights.shape != (OPENXR_DIMENSION,):
                    raise ValueError("The capture mapper returned an unexpected output layout.")
                named_weights = tuple(checked_number(float(weight), 0, 1) for weight in weights)
                missing[index] = Observation(frame.pts, shot, named_weights, bool(eye_valid))
            return WindowFit(missing, landmark_counts, calibration, boundary, seeded)

        rows, shot_counts, evidence = fit_overlapping_windows(sample_frames, names, fit)
        observations.extend(rows)
        counts.extend(shot_counts)
        if evidence["seams"]:
            window_evidence.append(evidence)
        else:
            single_window_shots += 1

    track, masks = capture_track(observations, names, bindings, rate=rate, length=length, timebase=timebase,
                                 origin=origin, offset=offset, gap_ms=maximum_gap_ms)
    return track, {"sourceRevision": SOURCE_REVISION, "preset": glr_preset, "accelerator": accelerator, "openxrNames": names,
                   "fitterPlatform": device.platform, "glrModelRevision": GLR_REVISION,
                   "glrCheckpointSha256": GLR_PRESETS[glr_preset][1], "gmrModelRevision": GMR_REVISION,
                   "gmrCheckpointSha256": GMR_CHECKPOINT[1],
                   "basis": "full-head-v4.0", "camera": "estimated-from-source-frame-size",
                   "headMotion": "unavailable", "capturesAudio": False, "eyesObserved": any(
                       frame.observed_eyes for frame in observations), "visibility": masks,
                   "validLandmarkCounts": [[str(frame.pts), count] for frame, count in zip(ordered, counts, strict=True)],
                   "windowFitting": {"profile": "overlapping-shot-fit/v1", "maxFrames": MAX_WINDOW_FRAMES,
                                     "overlapFrames": OVERLAP_FRAMES, "singleWindowShots": single_window_shots,
                                     "shots": window_evidence}}
