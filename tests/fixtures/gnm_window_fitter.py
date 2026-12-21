"""Recording doubles for the pinned GNM fitting API and its array calls."""

from dataclasses import dataclass, replace
from itertools import product
from math import isfinite, prod
from types import SimpleNamespace as Record


@dataclass(frozen=True)
class Array:
    shape: tuple[int, ...]
    values: tuple

    def _selection(self, keys):
        if not isinstance(keys, tuple):
            keys = (keys,)
        keys += (slice(None),) * (len(self.shape) - len(keys))
        ranges, shape = [], []
        for size, key in zip(self.shape, keys, strict=True):
            if isinstance(key, int):
                ranges.append((key,))
                continue
            values = range(size)[key] if isinstance(key, slice) else key.values if isinstance(key, Array) else key
            ranges.append(values)
            shape.append(len(values))
        strides = [prod(self.shape[index + 1:]) for index in range(len(self.shape))]
        positions = [sum(value * stride for value, stride in zip(indices, strides, strict=True))
                     for indices in product(*ranges)]
        return tuple(shape), positions

    def __getitem__(self, keys):
        shape, positions = self._selection(keys)
        values = tuple(self.values[index] for index in positions)
        return Array(shape, values) if shape else values[0]

    @property
    def at(self):
        class Selection:
            def __getitem__(_, keys):
                def update(replacement):
                    shape, positions = self._selection(keys)
                    assert shape == replacement.shape
                    values = list(self.values)
                    for index, value in zip(positions, replacement.values, strict=True):
                        values[index] = value
                    return Array(self.shape, tuple(values))
                return Record(set=update)
        return Selection()

    def reshape(self, first, frames, last):
        assert (first, frames, last) == (1, -1, 1)
        return Array((1, len(self.values), 1), self.values)

    def copy(self):
        return Array(self.shape, self.values)

    def _reduce(self, operation, axis):
        if axis is None:
            return operation(self.values)
        assert axis == -1
        width = self.shape[-1]
        return Array(self.shape[:-1], tuple(operation(self.values[index:index + width])
                                            for index in range(0, len(self.values), width)))

    def all(self, axis=None):
        return self._reduce(all, axis)

    def any(self):
        return any(self.values)

    def sum(self, axis):
        return self._reduce(sum, axis)

    def __and__(self, other):
        assert self.shape == other.shape
        return Array(self.shape, tuple(a and b for a, b in zip(self.values, other.values, strict=True)))

    def __gt__(self, other):
        return Array(self.shape, tuple(value > other for value in self.values))

    def __ge__(self, other):
        return Array(self.shape, tuple(value >= other for value in self.values))


def asarray(values, dtype=None):
    if isinstance(values, Array):
        return values
    if isinstance(values[0], (tuple, list)):
        return Array((len(values), len(values[0])), tuple(component for row in values for component in row))
    return Array((len(values),), tuple(values))


class ParameterRecord(Record):
    def replace(self, **changes):
        return type(self)(**(vars(self) | changes))


POSE_SHAPES = {"expression": (383,), "rotations": (3, 3), "translation": (3,)}


def parameter(value, optimize=True):
    return ParameterRecord(value=value, optimize=optimize)


def shared(values):
    return parameter(Array((1, 1, 1, len(values)), values))


def pose_values(frames, bases):
    parameters = {}
    for (name, shape), base in zip(POSE_SHAPES.items(), bases, strict=True):
        values = tuple(base + frame + component / 10 for frame in frames for component in range(prod(shape)))
        parameters[name] = parameter(Array((1, len(frames), 1, *shape), values))
    return parameters


def frame_pose(parameters, name, frame):
    return getattr(parameters.gnm, name).value[0, frame, 0].values


class Processor:
    def __init__(self, process):
        self.process = process


class RecordingGnm:
    """Return frame-addressed poses and record each parameter set before fitting."""

    def __init__(self):
        self.calls = []
        self.gmr_cameras = []
        self.pnp_identities = []
        self.drift = None
        self.head = Record(identity_dim=2, num_joints=3)

    def seed(self, observed, initial):
        camera = ParameterRecord(focal_length=shared((256.0, 256.0)), principal_point=shared((128.0, 128.0)),
                                 image_size=shared((256.0, 256.0)), position=shared((0.0, 0.0, 0.0)),
                                 rotation=shared((0.0, 0.0, 0.0)))
        return observed, ParameterRecord(camera=camera)

    def regress(self, observed, initial):
        self.gmr_cameras.append(initial.camera)
        gnm = ParameterRecord(identity=shared((0.0, 0.0)), **pose_values(observed.frames, (-500, -600, -700)))
        return observed, initial.replace(gnm=gnm)

    def initialize_pose(self, observed, initial):
        self.pnp_identities.append(initial.gnm.identity)
        translation = pose_values(observed.frames, (-500, -600, -900))["translation"]
        return observed, initial.replace(gnm=initial.gnm.replace(translation=translation))

    def fit(self, stages, observed, initial):
        self.calls.append((stages, tuple(observed.frames), initial))
        if stages == ("calibration", "temporal_fitting"):
            result = initial.replace(camera=initial.camera.replace(focal_length=shared((216.0, 217.0))),
                                     gnm=initial.gnm.replace(identity=shared((0.25, 0.75)),
                                                             **pose_values(observed.frames, (10, 30, 50))))
        elif self.drift == "identity":
            identity = initial.gnm.identity
            drifted = identity.replace(value=replace(identity.value, values=(0.25, 0.76)))
            result = initial.replace(gnm=initial.gnm.replace(identity=drifted))
        elif self.drift == "focal":
            focal_length = initial.camera.focal_length
            drifted = focal_length.replace(value=replace(focal_length.value, values=(216.0, 217.01)))
            result = initial.replace(camera=initial.camera.replace(focal_length=drifted))
        else:
            result = initial
        return Record(parameters=result)

    def modules(self):
        simulator = self

        class FirstOrderFitter(ParameterRecord):
            def __init__(self, *, stages, forward_fn, losses, verbose):
                super().__init__(stages=stages, forward_fn=forward_fn, losses=losses, verbose=verbose)

            def fit(self, collection, parameters):
                return simulator.fit(self.stages, collection, parameters)

        class Builder:
            @staticmethod
            def from_scenario(scenario, *, gnm_np, image_processor):
                assert scenario == "video" and gnm_np is simulator.head
                return Record(processors=(image_processor, Processor(simulator.seed)))

        class Pipeline:
            def __init__(self, *, processors):
                self.processors = processors

            def process(self, observed, parameters):
                for processor in self.processors:
                    observed, parameters = processor.process(observed, parameters)
                return observed, parameters

        def images(frames):
            def process(_, initial):
                shape = (1, len(frames), 1, 729)
                return Record(frames=frames, landmark_mask=Array(shape, (True,) * prod(shape)),
                              weights=Array(shape, (1.0,) * prod(shape))), initial
            return Processor(process)

        def noop(**_):
            return Processor(lambda observed, initial: (observed, initial))

        def constant_box(boxes):
            assert boxes.xyxy.shape == (boxes.mask.shape[1], 4)
            return noop()

        return {
            "jax.numpy": Record(asarray=asarray),
            "jax": Record(numpy=Record(asarray=asarray)),
            "numpy": Record(asarray=asarray, float32=float,
                            isfinite=lambda array: Array(array.shape, tuple(map(isfinite, array.values))),
                            array_equal=lambda a, b: a == b),
            "gnm.prediction.fitter": Record(
                bounding_box=Record(BoundingBox=Record(create=Record)), collection=Record(Collection=Record),
                first_order_fitter=Record(FirstOrderFitter=FirstOrderFitter), forward=Record(),
                parameters=Record(FittingParameters=Record)),
            "gnm.prediction.fitter.losses": Record(face_losses=Record(build_face_loss=lambda **_: ())),
            "gnm.prediction.fitter.processors": Record(
                box=Record(ConstantBoxProcessor=Record(create=constant_box)),
                gmr=Record(GMRProcessor=lambda **_: Processor(simulator.regress)),
                image_io=Record(ImageProcessor=Record(from_images=images)),
                intrinsics=Record(IntrinsicsFromImageSizeProcessor=noop),
                landmark_weights=Record(OutOfFrameWeightsProcessor=noop),
                landmarks=Record(DenseLandmarksProcessor=noop), pipeline=Record(ProcessorPipeline=Pipeline),
                pnp_initializer=Record(GNMPnPInitializer=lambda **_: Processor(simulator.initialize_pose))),
            "gnm.prediction.fitter.scenarios": Record(
                collection_builder=Record(CollectionBuilder=Builder), scenario=Record(Scenario=Record(SINGLE_PERSON_VIDEO="video")),
                presets=Record(video_preset=lambda: ("calibration", "temporal_fitting"))),
            "gnm.shape": Record(gnm_jax=Record(GNM=Record(from_gnm=lambda head: head))),
        }
