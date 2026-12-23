import {bindClockedPerformance, bindClockedPerformanceReview, playableAudio, playbackBounds, range} from './performance-clock.mjs';
import {playbackChannels} from './performance-package.mjs';

const hash = /^[a-f0-9]{64}$/;

function fail(message) {
  throw new Error(message);
}

function claim(targets, object, key) {
  let keys = targets.get(object);
  if (!keys) targets.set(object, keys = new Set());
  if (keys.has(key)) fail('Two facial bindings own the same target.');
  keys.add(key);
}

/** Use associations from the GLTFLoader instance that returned this scene. */
export function threeGltfNodeResolver({scene, parser}) {
  if (!scene?.isObject3D || typeof parser?.associations?.get !== 'function')
    fail('An exact GLTFLoader scene and association map are required.');
  const nodes = new Map();
  scene.traverse(object => {
    const index = parser.associations.get(object)?.nodes;
    if (index === undefined) return;
    if (!Number.isSafeInteger(index) || index < 0 || nodes.has(index))
      fail('The imported actor has an ambiguous glTF node association.');
    nodes.set(index, object);
  });
  return (node, primitive) => {
    const parent = nodes.get(node);
    if (primitive === undefined || !parent) return parent;
    const meshes = [parent, ...parent.children.filter(child => !nodes.has(parser.associations.get(child)?.nodes))];
    const matches = meshes.filter(object => parser.associations.get(object)?.primitives === primitive);
    if (matches.length > 1) fail('The imported glTF primitive association is ambiguous.');
    return matches[0];
  };
}

function bindCurves(THREE, actor, clip, bindings, resolve, duration, tolerance) {
  if (!Array.isArray(bindings) || !bindings.length || bindings.length > 512) fail('An explicit bounded face mask is required.');
  const nodes = new Set();
  actor.traverse(node => nodes.add(node));
  const owned = new Map();
  const matchingTracks = new Map();
  for (const track of clip.tracks) {
    if (matchingTracks.has(track.name)) fail('Imported clip contains ambiguous tracks.');
    matchingTracks.set(track.name, track);
  }
  return bindings.map(binding => {
    const {node, primitive, trackName, property, reduced = false} = binding;
    if (!Number.isSafeInteger(node) || node < 0 || (primitive !== undefined && (!Number.isSafeInteger(primitive) || primitive < 0)))
      fail('Invalid glTF node or primitive binding.');
    const object = resolve(node, primitive);
    if (!nodes.has(object) || object === actor) fail('Facial binding escaped the actor or targeted the actor root.');
    // Retain the imported path, not just membership at bind time. A pooled
    // subtree may move wholesale to a different actor between presentations.
    const ancestry = [];
    for (let current = object; current !== actor; current = current.parent) {
      if (!nodes.has(current) || ancestry.length >= nodes.size) fail('Invalid facial target ancestry.');
      ancestry.push(current);
    }
    function attached() {
      for (let i = 0; i < ancestry.length; i++)
        if (ancestry[i].parent !== (ancestry[i + 1] ?? actor)) return false;
      return true;
    }
    const track = matchingTracks.get(trackName);
    if (!track || track.createInterpolant.isInterpolantFactoryMethodGLTFCubicSpline
        || ![THREE.InterpolateLinear, THREE.InterpolateDiscrete].includes(track.getInterpolation()))
      fail('The declared facial track is missing or uses unsupported interpolation.');
    const trackPath = THREE.PropertyBinding.parseTrackName(track.name);
    if (trackPath.nodeName !== object.name && trackPath.nodeName !== object.uuid)
      fail('Imported track is bound to a different instance node.');
    if (trackPath.objectName || trackPath.propertyIndex || trackPath.propertyName !== property)
      fail('Imported track property conflicts with the face mask.');
    const {times, values} = track;
    const width = track.getValueSize();
    if (!times.length || times.length > 216001 || width < 1 || width > 512 || values.length !== times.length * width)
      fail('Facial output accessor exceeds its bound or has an invalid width.');
    for (let index = 0; index < times.length; index++) {
      range(times[index], 0, duration + tolerance, 'Facial key time');
      if (index && times[index] <= times[index - 1]) fail('Facial key times must increase strictly.');
    }
    if (values.some(value => !Number.isFinite(value))) fail('Nonfinite facial sample.');
    const curve = track.clone().createInterpolant();
    if (property === 'morphTargetInfluences') {
      const current = object.morphTargetInfluences;
      const dictionary = object.morphTargetDictionary, geometry = object.geometry;
      if (!(track instanceof THREE.NumberKeyframeTrack) || !object.isMesh || !Array.isArray(current) || current.length !== width
          || !Array.isArray(binding.targets) || !binding.targets.length)
        fail('Imported primitive morph-target width differs from its binding.');
      const targets = binding.targets.map(({name, index, neutral, min, max, reduced: retained = reduced}) => {
        if (!Number.isInteger(index) || index < 0 || index >= width || typeof name !== 'string'
            || !Object.hasOwn(object.morphTargetDictionary ?? {}, name) || object.morphTargetDictionary[name] !== index)
          fail('Imported morph target name or order differs from its binding.');
        range(min, -10, 10, 'Weight minimum');
        range(max, min, 10, 'Weight maximum');
        range(neutral, min, max, 'Morph neutral');
        for (let key = 0; key < times.length; key++)
          range(values[key * width + index], min - 1e-6, max + 1e-6, 'Morph weight');
        claim(owned, object, index);
        return {name, index, neutral, min, max, reduced: retained};
      });
      function ownsTarget() {
        if (!attached() || !object.isMesh || object.geometry !== geometry || object.morphTargetInfluences !== current
            || current.length !== width || object.morphTargetDictionary !== dictionary) return false;
        for (const {name, index} of targets)
          if (!Object.hasOwn(dictionary, name) || dictionary[name] !== index) return false;
        return true;
      }
      return {reduced, ownsTarget, apply(time, detail) {
        const sample = curve.evaluate(time);
        for (const {index, neutral, min, max, reduced: retained} of targets)
          current[index] = detail === 'reduced' && !retained ? neutral : Math.max(min, Math.min(max, sample[index]));
      }, reset() {
        for (const {index, neutral} of targets) current[index] = neutral;
      }, release() {
        const values = targets.map(({index}) => current[index]);
        return amount => targets.forEach(({index, neutral}, i) => {
          current[index] = values[i] + (neutral - values[i]) * amount;
        });
      }};
    }
    if (property !== 'quaternion' || !(track instanceof THREE.QuaternionKeyframeTrack) || !object.isBone || width !== 4
        || !Array.isArray(binding.neutral) || binding.neutral.length !== 4)
      fail('Only declared local facial bone rotations and morph weights can be written.');
    claim(owned, object, property);
    const neutral = new THREE.Quaternion().fromArray(binding.neutral);
    function checkRotation(x, y, z, w) {
      range(Math.hypot(x, y, z, w), 0.999, 1.001, 'Quaternion norm');
    }
    checkRotation(...binding.neutral);
    for (let i = 0; i < values.length; i += 4) checkRotation(values[i], values[i + 1], values[i + 2], values[i + 3]);
    const rotation = object.quaternion;
    return {reduced, ownsTarget: () => attached() && object.isBone && object.quaternion === rotation, apply(time) {
      object.quaternion.fromArray(curve.evaluate(time)).normalize();
    }, reset() {
      object.quaternion.copy(neutral);
    }, release() {
      const start = object.quaternion.clone();
      return amount => object.quaternion.copy(start).slerp(neutral, amount);
    }};
  });
}

/**
 * Translate exact glTF node/primitive bindings into tracks for a specific loaded
 * actor. resolveNode comes from the host's validated loader associations.
 */
export function makeThreePerformance(bindingManifest, audio, resolveNode) {
  if (bindingManifest?.schemaVersion !== 'bubo-performance-blender-bindings/v1' || !Array.isArray(bindingManifest.channels))
    fail('A verified Blender binding manifest is required.');
  const groups = new Map();
  for (const channel of bindingManifest.channels) {
    const morph = channel.kind === 'shapeKeyWeight';
    if (!morph && channel.kind !== 'boneRotation') fail('Unsupported facial channel kind.');
    const object = resolveNode(channel.node, channel.primitive);
    if (!object?.isObject3D) fail('The verified glTF target is missing on the actor.');
    const property = morph ? 'morphTargetInfluences' : 'quaternion';
    const key = [channel.node, channel.primitive ?? -1, property].join('/');
    if (!groups.has(key)) groups.set(key, {
      node: channel.node, primitive: channel.primitive, property, reduced: false,
      trackName: (object.name || object.uuid) + '.' + property,
      ...(morph ? {targets: []} : {neutral: channel.neutralQuaternion})
    });
    const binding = groups.get(key);
    // A reduced presentation keeps only controls explicitly retained in the review.
    binding.reduced ||= channel.reduced === true;
    if (morph) binding.targets.push({
      name: channel.name, index: channel.targetIndex, neutral: channel.neutral, min: channel.min, max: channel.max,
      reduced: channel.reduced === true
    });
  }
  return {
    schemaVersion: 'hephaera-performance-package/v1', rigFingerprint: bindingManifest.rigFingerprint,
    clock: bindingManifest.clock, frameRate: bindingManifest.frameRate, clipName: bindingManifest.clip,
    audio, bindings: [...groups.values()]
  };
}

/**
 * Compare metadata after the host has verified the sealed file inventory and
 * exact binding bytes. Resolve only the verified instance's glTF associations.
 */
export function prepareSealedThreePerformance(sealed, bindingManifest, resolveNode, {reducedChannels} = {}) {
  if (sealed?.schemaVersion !== 'hephaera-performance-package/v1' || !bindingManifest
      || sealed.clip !== bindingManifest.clip || sealed.rigFingerprint !== bindingManifest.rigFingerprint
      || sealed.clock?.rate !== bindingManifest.clock?.rate || sealed.clock?.length !== bindingManifest.clock?.length)
    fail('The sealed package and facial bindings describe different performances.');
  const channels = playbackChannels(sealed, bindingManifest, reducedChannels);
  return makeThreePerformance({...bindingManifest, channels}, playableAudio(sealed), resolveNode);
}

/**
 * Bind one verified performance to an actor. The host owns admission, the GLTFLoader
 * association map, the body animation and the audio transport. All ticks are relative
 * to the admitted playable interval. The transport must honor abort signals.
 */
export function bindPerformance(options) {
  return bindThreePerformance(options, bindClockedPerformance);
}

/** Bind one verified Three.js actor to the local review clock. */
export function bindPerformanceReview(options) {
  return bindThreePerformance(options, bindClockedPerformanceReview);
}

function bindThreePerformance({
  THREE, actor, performance, clip, rigFingerprint, resolveNode, audio,
  now = () => globalThis.performance.now(), releaseMs = 100
}, bindClock) {
  if (!actor?.isObject3D || typeof resolveNode !== 'function') fail('A free actor instance and verified node resolver are required.');
  if (performance?.schemaVersion !== 'hephaera-performance-package/v1' || typeof rigFingerprint !== 'string'
      || !hash.test(rigFingerprint) || performance.rigFingerprint !== rigFingerprint || clip?.name !== performance.clipName)
    fail('The loaded actor rig or clip differs from the performance package.');
  const {duration, frameDuration} = playbackBounds(performance);
  range(clip.duration, Math.max(0, duration - frameDuration), duration + frameDuration, 'Clip duration');
  const curves = bindCurves(THREE, actor, clip, performance.bindings, resolveNode, duration, frameDuration);
  return bindClock({actor, performance, curves, audio, now, releaseMs});
}
