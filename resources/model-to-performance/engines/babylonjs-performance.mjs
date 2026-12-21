import {bindClockedPerformance, playableAudio, playbackBounds, range} from './performance-clock.mjs';

function requireActorNode(actor, node) {
  if (!node || node === actor || !node.isDescendantOf?.(actor))
    throw new Error('The resolved facial node is outside the actor instance.');
  return node;
}

function checkFrames(animation, validate, duration, tolerance, copy, interpolate, budget) {
  const rate = range(animation.framePerSecond, 1, 10000, 'Animation frame rate');
  const keys = animation.getKeys();
  budget.remaining -= keys.length;
  if (!keys.length || keys.length > 216001 || budget.remaining < 0
      || animation.getEasingFunction?.() || animation.getEvents?.().length)
    throw new Error('The imported animation contains unsupported keys, easing or events.');
  let prior = -1;
  const samples = keys.map(({frame, value, inTangent, outTangent, interpolation}) => {
    const seconds = range(frame / rate, 0, duration + tolerance, 'Imported facial key time');
    if (seconds <= prior || inTangent != null || outTangent != null || ![undefined, 0, 1].includes(interpolation))
      throw new Error('Facial key times must increase and use step or linear interpolation.');
    validate(value);
    prior = seconds;
    return {seconds, value: copy(value), step: interpolation === 1};
  });
  return seconds => {
    let left = 0, right = samples.length - 1;
    while (left < right) {
      const middle = Math.ceil((left + right) / 2);
      if (samples[middle].seconds <= seconds) left = middle;
      else right = middle - 1;
    }
    const start = samples[left], end = samples[left + 1];
    if (start.step || !end || seconds <= start.seconds) return start.value;
    return interpolate(start.value, end.value, (seconds - start.seconds) / (end.seconds - start.seconds));
  };
}

/**
 * The host imports an isolated instance with animation auto-start disabled.
 * resolveNode maps sealed glTF node/primitive indices to that instance's nodes.
 * Use a right-handed scene so the verified local quaternion is preserved.
 */
export function bindBabylonPerformance({
  actor, sealed, bindings, rigFingerprint, faceGroup, resolveNode, audio, Quaternion, now, releaseMs
}) {
  if (sealed?.schemaVersion !== 'hephaera-performance-package/v1' || !/^[a-f0-9]{64}$/.test(rigFingerprint)
      || bindings?.schemaVersion !== 'bubo-performance-blender-bindings/v1'
      || sealed.rigFingerprint !== rigFingerprint || bindings.rigFingerprint !== rigFingerprint
      || sealed.clip !== bindings.clip || faceGroup?.name !== sealed.clip || faceGroup.isStarted
      || !faceGroup.getScene?.().useRightHandedSystem || actor?.getScene?.() !== faceGroup.getScene()
      || sealed.clock?.rate !== bindings.clock?.rate || sealed.clock?.length !== bindings.clock?.length)
    throw new Error('The Babylon scene, independent facial group or exact package identity is incompatible.');
  if (!Array.isArray(bindings.channels) || !bindings.channels.length || bindings.channels.length > 512)
    throw new Error('A bounded explicit facial mask is required.');
  const performance = {...sealed, frameRate: bindings.frameRate, audio: playableAudio(sealed)};
  const {duration, frameDuration} = playbackBounds(performance);
  const tracks = new Map();
  for (const {animation, target} of faceGroup.targetedAnimations) {
    const properties = tracks.get(target) || new Map();
    if (properties.has(animation.targetProperty)) throw new Error('Ambiguous imported facial tracks.');
    properties.set(animation.targetProperty, animation);
    tracks.set(target, properties);
  }
  const accepted = new Set(), owned = new Set(), inspectedManagers = new Set();
  const budget = {remaining: 600000};
  const curves = bindings.channels.map(channel => {
    if (!Number.isSafeInteger(channel.node) || channel.node < 0) throw new Error('Invalid glTF node index.');
    const node = requireActorNode(actor, resolveNode(channel.node, channel.primitive));
    const reduced = channel.reduced === true;
    let target = node, property = 'rotationQuaternion';
    if (channel.kind === 'shapeKeyWeight') {
      if (!Number.isSafeInteger(channel.primitive) || channel.primitive < 0
          || !Number.isSafeInteger(channel.targetIndex) || channel.targetIndex < 0)
        throw new Error('Invalid glTF primitive or morph target index.');
      const manager = node.morphTargetManager;
      target = channel.targetIndex < manager?.numTargets ? manager.getTarget(channel.targetIndex) : null;
      if (!target || target.name !== channel.name) throw new Error('The imported morph order or name changed.');
      property = 'influence';
      if (!inspectedManagers.has(manager)) {
        inspectedManagers.add(manager);
        if (manager.numTargets > 512) throw new Error('Imported morph target count exceeds its bound.');
        for (let index = 0; index < manager.numTargets; index++) {
          const neighbor = tracks.get(manager.getTarget(index))?.get('influence');
          if (neighbor) accepted.add(neighbor);
        }
      }
    } else if (channel.kind !== 'boneRotation' || !node.rotationQuaternion) {
      throw new Error('Only declared facial morphs or local quaternion tracks are supported.');
    }
    const animation = tracks.get(target)?.get(property);
    if (!animation || owned.has(animation)) throw new Error('An owned facial track is missing or duplicated.');
    owned.add(animation);
    accepted.add(animation);
    if (property === 'influence') {
      const min = range(channel.min, -10, 10, 'Morph minimum');
      const max = range(channel.max, min, 10, 'Morph maximum');
      const validate = value => range(value, min - 1e-6, max + 1e-6, 'Morph weight');
      const neutral = range(channel.neutral, min, max, 'Morph neutral');
      const evaluate = checkFrames(animation, validate, duration, frameDuration,
        value => value, (first, last, amount) => first + (last - first) * amount, budget);
      return {reduced, apply(seconds) { target.influence = Math.max(min, Math.min(max, evaluate(seconds))); },
        reset() { target.influence = neutral; },
        release() {
          const start = target.influence;
          return amount => { target.influence = start + (neutral - start) * amount; };
        }};
    }
    if (typeof Quaternion !== 'function' || !Array.isArray(channel.neutralQuaternion) || channel.neutralQuaternion.length !== 4)
      throw new Error('A declared local neutral quaternion is required.');
    const neutral = new Quaternion(...channel.neutralQuaternion);
    const validate = value => range(Math.hypot(value.x, value.y, value.z, value.w), 0.999, 1.001, 'Quaternion norm');
    validate(neutral);
    const scratch = neutral.clone();
    const evaluate = checkFrames(animation, validate, duration, frameDuration,
      value => value.clone(), (first, last, amount) => {
        Quaternion.SlerpToRef(first, last, amount, scratch);
        return scratch;
      }, budget);
    return {reduced, apply(seconds) { node.rotationQuaternion.copyFrom(evaluate(seconds)).normalize(); },
      reset() { node.rotationQuaternion.copyFrom(neutral); },
      release() {
        const start = node.rotationQuaternion.clone();
        return amount => Quaternion.SlerpToRef(start, neutral, amount, node.rotationQuaternion);
      }};
  });
  if (accepted.size !== faceGroup.targetedAnimations.length)
    throw new Error('The facial group also contains animation outside the verified mask.');
  return bindClockedPerformance({actor, performance, curves, audio, now, releaseMs});
}
