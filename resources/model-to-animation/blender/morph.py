"""Typed Blender targets shared by downstream motion workflows."""

import math


def shape_target(obj, name):
    if obj.type != "MESH" or not obj.data.shape_keys:
        raise ValueError("Shape channel has no mesh Key data owner")
    owner = obj.data.shape_keys
    key = owner.key_blocks.get(name)
    if key is None or key == owner.reference_key or not owner.use_relative:
        raise ValueError("Shape channel needs a non-basis relative target")
    if obj.data.users != 1 or owner.users != 1 or owner.library:
        raise ValueError("Shape target has shared or external Key data")
    return owner, key, key.path_from_id("value")


def assign_typed_slot(owner, action, id_type):
    slot = action.slots.new(id_type=id_type, name=owner.name)
    animation = owner.animation_data_create()
    animation.action = action
    animation.action_slot = slot
    return slot


def key_scalar(owner, key, frame, weight):
    if not math.isfinite(weight) or not key.slider_min <= weight <= key.slider_max:
        raise ValueError("Animated shape weight exceeds the rig limits")
    if not owner.keyframe_insert(data_path=key.path_from_id("value"), frame=frame):
        raise ValueError("Blender failed to key the declared shape binding")


def linearize(action):
    if not action.layers:
        raise ValueError("Action has no keyed layers")
    for layer in action.layers:
        for strip in layer.strips:
            if strip.type != "KEYFRAME":
                raise ValueError("Action contains an unsupported strip")
            for bag in strip.channelbags:
                for curve in bag.fcurves:
                    for key in curve.keyframe_points:
                        key.interpolation = "LINEAR"
