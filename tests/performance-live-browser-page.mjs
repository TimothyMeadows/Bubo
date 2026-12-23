import * as THREE from 'three';
import {GLTFLoader} from 'three/addons/loaders/GLTFLoader.js';
import {clone as cloneSkeleton} from 'three/addons/utils/SkeletonUtils.js';
import {readPerformancePackage} from '/engines/performance-package.mjs';
import {threeGltfNodeResolver} from '/engines/threejs-performance.mjs';

const rate = 24000;
const length = 28800;
const neutral = 0.1;
const high = 0.7;
const starvationTick = 6000;
const ringCapacity = 8192;
const run = document.querySelector('#run');
const status = document.querySelector('#status');

function requireThat(condition, error) {
  if (!condition) throw new Error(error);
}

const near = (actual, expected, error = 1e-5) => Math.abs(actual - expected) <= error;
const nextFrame = () => new Promise(resolve => requestAnimationFrame(resolve));
const ticketMatches = (actual, expected) => actual?.session === expected.session && actual.generation === expected.generation;
const hex = bytes => Array.from(new Uint8Array(bytes), value => value.toString(16).padStart(2, '0')).join('');

async function readAsset(name, {maxBytes}) {
  const response = await fetch('/asset/' + name, {cache: 'no-store'});
  const declared = Number(response.headers.get('Content-Length'));
  requireThat(response.ok && Number.isSafeInteger(declared) && declared > 0 && declared <= maxBytes,
    'Unexpected fixture package response length.');
  const bytes = new Uint8Array(await response.arrayBuffer());
  requireThat(bytes.length === declared, 'Fixture package response size changed.');
  return bytes;
}

function cloneActor(source) {
  const actor = cloneSkeleton(source.scene);
  const sources = [], copies = [];
  source.scene.traverse(node => sources.push(node));
  actor.traverse(node => copies.push(node));
  requireThat(sources.length === copies.length && sources.every((node, index) =>
    node !== copies[index] && node.name === copies[index].name && node.type === copies[index].type),
  'The skinned clone lost the verified glTF hierarchy.');
  for (let index = 0; index < sources.length; index++) {
    if (!sources[index].isSkinnedMesh) continue;
    const original = sources[index].skeleton, copied = copies[index].skeleton;
    requireThat(copied !== original && copied.bones.length === original.bones.length
      && copied.bones.every((bone, boneIndex) => bone !== original.bones[boneIndex] && copies.includes(bone)),
    'The imported actor clone shares animated skeleton state.');
  }
  const mapped = new Map(sources.map((node, i) => [node, copies[i]]));
  const resolveOriginal = threeGltfNodeResolver(source);
  return {actor, resolve: (node, primitive) => mapped.get(resolveOriginal(node, primitive))};
}

function calibratedJaw(source, bindings) {
  const jaw = bindings.channels.filter(channel => channel.kind === 'boneRotation');
  const [binding] = jaw;
  requireThat(jaw.length === 1 && binding.id === 'jaw.open' && binding.name === 'Jaw',
    'The exact Blender package lacks its one calibrated jaw bone.');
  const original = threeGltfNodeResolver(source)(binding.node);
  const rest = new THREE.Quaternion().fromArray(binding.neutralQuaternion).normalize();
  requireThat(original?.isBone && original.name === binding.name && original.quaternion.angleTo(rest) < 1e-4,
    'The imported jaw does not have its approved local rest orientation.');
  // Read the exact authored track to calibrate the range and sign. The baked face clip is never played.
  const face = source.animations.find(clip => clip.name === bindings.clip);
  const tracks = face?.tracks.filter(track => {
    const path = THREE.PropertyBinding.parseTrackName(track.name);
    return path.propertyName === 'quaternion' && (path.nodeName === original.name || path.nodeName === original.uuid);
  });
  requireThat(tracks?.length === 1 && tracks[0].getValueSize() === 4, 'Missing authored jaw rotation track.');
  const inversion = rest.clone().invert();
  const relative = orientation => {
    const result = inversion.clone().multiply(orientation).normalize();
    if (result.w < 0) result.set(-result.x, -result.y, -result.z, -result.w);
    return result;
  };
  const values = tracks[0].values;
  const deltas = [];
  for (let index = 0; index < values.length; index += 4)
    deltas.push(relative(new THREE.Quaternion().fromArray(values, index).normalize()));
  const vector = quaternion => new THREE.Vector3(quaternion.x, quaternion.y, quaternion.z);
  const extreme = deltas.reduce((peak, value) => value.w < peak.w ? value : peak);
  const axis = new THREE.Vector3(1, 0, 0);
  requireThat(vector(extreme).normalize().dot(axis) > 0.99999,
    'The exact synthetic jaw clip changed its authored positive local X rotation.');
  const measure = orientation => {
    const delta = relative(orientation), components = vector(delta);
    const projected = components.dot(axis);
    requireThat(components.addScaledVector(axis, -projected).length() < 2e-4,
      'The actual jaw orientation escaped its calibrated local axis.');
    return 2 * Math.atan2(projected, delta.w);
  };
  const travel = 2 * Math.atan2(vector(extreme).length(), extreme.w);
  requireThat(near(travel, 0.3, 0.001) && axis.lengthSq() > 0.999
    && deltas.every(delta => vector(delta).cross(axis).length() < 2e-4),
  'The authored jaw range or its signed local axis changed.');
  return {binding, rest, axis, measure, travel};
}

function buildScene(source, sealed, bindings) {
  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x202934);
  const body = source.animations.find(clip => clip.name === bindings.bodyClip);
  requireThat(body?.name === 'ForgeIdle', 'The sealed asset lost its separate body animation.');
  const calibration = calibratedJaw(source, bindings);
  const handIndex = source.parser.json.nodes.findIndex(node => node.name === 'HandR');
  const propIndex = source.parser.json.nodes.findIndex(node => node.name === 'Hammer');
  const actors = [-1.2, 1.2].map((x, i) => {
    const {actor, resolve} = cloneActor(source);
    const holder = new THREE.Group();
    holder.position.x = x;
    holder.add(actor);
    scene.add(holder);
    const hand = resolve(handIndex), prop = resolve(propIndex), jaw = resolve(calibration.binding.node);
    requireThat(hand && prop?.parent === hand && jaw?.isBone && hand !== jaw && prop !== jaw,
      'The independent actor lost its reviewed hand, attached prop, or jaw.');
    for (const track of body.tracks) {
      const path = THREE.PropertyBinding.parseTrackName(track.name);
      requireThat(path.nodeName === hand.name && path.propertyName === 'position',
        'The exact ForgeIdle clip writes outside its body-owned hand.');
    }
    const mixer = new THREE.AnimationMixer(actor);
    mixer.clipAction(body).play();
    const world = node => node.getWorldPosition(new THREE.Vector3());
    mixer.setTime(0);
    const initialHand = world(hand), initialProp = world(prop);
    mixer.setTime(i === 0 ? 1 : 0.5);
    const bodyHandDisplacement = world(hand).distanceTo(initialHand);
    const bodyPropDisplacement = world(prop).distanceTo(initialProp);
    requireThat(bodyHandDisplacement > 0.001 && bodyPropDisplacement > 0.001,
      'Actual ForgeIdle animation must move the hand and its attached hammer.');
    requireThat(near(calibration.measure(jaw.quaternion), 0, 1e-4), 'A clone started outside its calibrated jaw rest.');
    const hold = () => {
      scene.updateMatrixWorld(true);
      return [holder, actor, hand, prop].map(node => node.matrixWorld.toArray());
    };
    const held = hold();
    return {actor, hand, prop, jaw, mixer, bodyHandDisplacement, bodyPropDisplacement, verifyBody() {
      requireThat(hold().every((matrix, index) => matrix.every((value, offset) => near(value, held[index][offset], 1e-7))),
        'A live face update moved a protected world, body, hand, or prop transform.');
    }};
  });
  const [active, opposite] = actors;
  requireThat(active.jaw !== opposite.jaw && active.hand !== opposite.hand && active.prop !== opposite.prop,
    'The browser test needs independent jaw and equipment instances.');

  const canvas = document.querySelector('#scene');
  requireThat(canvas instanceof HTMLCanvasElement, 'A real browser canvas is required.');
  const renderer = new THREE.WebGLRenderer({canvas, antialias: true, preserveDrawingBuffer: true});
  renderer.setSize(canvas.width, canvas.height, false);
  const camera = new THREE.PerspectiveCamera(40, canvas.width / canvas.height, 0.01, 100);
  const bounds = new THREE.Box3().setFromObject(scene);
  const center = bounds.getCenter(new THREE.Vector3()), size = bounds.getSize(new THREE.Vector3());
  const distance = Math.max(size.x, size.y * camera.aspect) / (2 * camera.aspect * Math.tan(20 * Math.PI / 180));
  camera.position.copy(center).add(new THREE.Vector3(0, 0.14 * distance, 1.30 * distance));
  camera.lookAt(center);
  const light = new THREE.DirectionalLight(0xfff4e5, 2.2);
  light.position.set(2, 3, 4);
  scene.add(light, new THREE.HemisphereLight(0xffffff, 0x627084, 2));
  const verify = expected => {
    active.verifyBody();
    opposite.verifyBody();
    requireThat(near(calibration.measure(opposite.jaw.quaternion), 0, 1e-4),
      'The independent actor inherited the active live facial pose.');
    const actual = calibration.measure(active.jaw.quaternion);
    requireThat(near(actual, expected, 2e-5), 'The actual signed local jaw pose does not match its live sample.');
    return actual;
  };
  const render = () => {
    renderer.render(scene, camera);
    requireThat(!renderer.getContext().isContextLost() && renderer.info.render.calls >= 2,
      'The actual Three.js actors did not render.');
  };
  render();
  const baseline = {
    rigFingerprint: sealed.rigFingerprint, bodyClip: body.name, calibratedJawRadians: calibration.travel,
    bodyHandDisplacement: active.bodyHandDisplacement, bodyPropDisplacement: active.bodyPropDisplacement,
    oppositeJawRadians: calibration.measure(opposite.jaw.quaternion), drawCalls: renderer.info.render.calls
  };
  const gl = renderer.getContext();
  const debug = gl.getExtension('WEBGL_debug_renderer_info');
  const rendererName = debug ? gl.getParameter(debug.UNMASKED_RENDERER_WEBGL) : null;
  if (typeof rendererName === 'string' && rendererName.length > 0 && rendererName.length <= 200
    && !/[\x00-\x1f\x7f]/.test(rendererName)) baseline.webglRenderer = rendererName;
  return {
    baseline, verify,
    capture(expected) {
      verify(expected);
      render();
      const data = canvas.toDataURL('image/png');
      requireThat(data.length <= 1024 * 1024 && /^data:image\/png;base64,[A-Za-z0-9+/]+={0,2}$/.test(data),
        'The fixture canvas did not return a bounded PNG capture.');
      return data;
    },
    present(value) {
      const expected = calibration.travel * (value - neutral) / (high - neutral);
      active.jaw.quaternion.copy(calibration.rest)
        .multiply(new THREE.Quaternion().setFromAxisAngle(calibration.axis, expected));
      const angle = verify(expected);
      render();
      return angle;
    },
    dispose() {
      for (const {actor, mixer} of actors) {
        mixer.stopAllAction();
        mixer.uncacheRoot(actor);
      }
      renderer.dispose();
    }
  };
}

async function attachAudio(context) {
  requireThat(context.sampleRate === rate && context.state === 'running' && context.audioWorklet,
    'The browser must expose a running 24 kHz AudioWorklet context.');
  await context.audioWorklet.addModule(new URL('./performance-live-browser-worklet.mjs', import.meta.url));
  const node = new AudioWorkletNode(context, 'bubo-buffered-fixture-playback',
    {numberOfInputs: 0, numberOfOutputs: 1, outputChannelCount: [1]});
  const mute = context.createGain();
  mute.gain.value = 0;
  node.connect(mute).connect(context.destination);
  let id = 0, latest, failure;
  let pending;
  node.onprocessorerror = () => { failure = new Error('The native AudioWorklet processor failed.'); };
  node.port.onmessage = ({data}) => {
    if (data.type === 'observation' || data.type === 'ack') latest = data;
    if (data.type === 'ack' && pending?.id === data.id) {
      const {resolve, timer} = pending;
      clearTimeout(timer);
      pending = undefined;
      resolve(data);
    }
  };
  return {
    get latest() {
      if (failure) throw failure;
      return latest;
    },
    async command(type, generation, fields = {}, outcome = 'accepted') {
      if (failure) throw failure;
      requireThat(!pending, 'An AudioWorklet command was already awaiting acknowledgement.');
      const commandId = ++id;
      const reply = await new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          pending = undefined;
          reject(new Error('Timed out waiting for the AudioWorklet command: ' + type));
        }, 1500);
        pending = {id: commandId, resolve, timer};
        const transfer = fields.samples ? [fields.samples.buffer] : [];
        node.port.postMessage({id: commandId, type, generation, ...fields}, transfer);
      });
      requireThat(reply.outcome === outcome && (outcome === 'stale' || reply.generation === generation),
        'Invalid AudioWorklet command acknowledgement: ' + type);
      return reply;
    },
    dispose() {
      if (pending) clearTimeout(pending.timer);
      node.port.onmessage = null;
      node.port.close();
      node.disconnect();
      mute.disconnect();
    }
  };
}

function expectedPose(tick) {
  if (tick <= 1200 || tick >= 24000) return neutral;
  if (tick < 4800) return neutral + (high - neutral) * (tick - 1200) / 3600;
  if (tick <= 14400) return high;
  return high + (neutral - high) * (tick - 14400) / 9600;
}

async function exercise(control, sealed, scene, worklet) {
  const ticket = control.opened.ticket;
  requireThat(Number.isSafeInteger(ticket.generation) && ticket.generation > 0
    && (control.terminal === 'close' || control.terminal === 'cancel'),
  'The live fixture needs an admitted generation and terminal operation.');
  async function exchange(operation, fields, allowed = ['accepted']) {
    const reply = await window.buboExchange(operation, fields);
    requireThat(reply?.schemaVersion === 'bubo-buffered-live-response/v1' && reply.operation === operation
      && allowed.includes(reply.status), 'The protected live pipe rejected ' + operation + '.');
    return reply;
  }

  const selection = (await exchange('open', {request: control.open})).data;
  const {info, maximumWireFrames} = selection;
  requireThat(ticketMatches(info?.ticket, ticket) && info.rigFingerprint === sealed.rigFingerprint
    && control.rig?.rigFingerprint === sealed.rigFingerprint
    && info.audioChannels === 1 && info.clock?.rate === rate && info.clock.length === String(length)
    && Array.isArray(info.channels) && info.channels.length === 1 && info.channels[0] === 'jaw-open'
    && control.binding?.['jaw-open'] === neutral
    && Number.isSafeInteger(maximumWireFrames) && maximumWireFrames > 0 && maximumWireFrames <= 4096,
  'The negotiated live audio clock, rig, or jaw binding differs from the exact fixture.');
  const generation = ticket.generation;
  const progress = {queued: 0, handedToPlayback: 0, presented: 0};
  const events = {};
  const [eventStart, eventEnd] = control.events['jaw-sustain'].slice(0, 2).map(Number);
  requireThat(6000 <= eventStart && eventStart < eventEnd && eventEnd <= 14400,
    'The selected jaw event does not lie within the admitted live sustain.');
  let sequence = 0, flushed = false, lastPose = null;
  let lagCount = 0, lagMaximum = 0, lagSum = 0;
  const deadline = performance.now() + 12000;
  const checkDeadline = () => requireThat(performance.now() < deadline, 'Timed out exercising the native browser live session.');

  async function request(operation, fields = {}, allowed) {
    const reply = await exchange(operation, {ticket, ...fields}, allowed);
    requireThat(ticketMatches(reply.data?.ticket, ticket), 'The protected response belongs to another actor generation.');
    return reply;
  }

  async function feed(limit) {
    checkDeadline();
    const {consumed} = worklet.latest;
    const room = ringCapacity - (progress.handedToPlayback - consumed);
    if (!room || progress.handedToPlayback >= limit) return;
    requireThat(room > 0, 'The bounded browser ring exceeded its represented capacity.');
    if (progress.queued === progress.handedToPlayback) {
      const frames = Math.min(maximumWireFrames, room, limit - progress.queued);
      const reply = await request('push-audio', {sequence, position: String(progress.queued), frames}, ['accepted', 'backpressure']);
      const accepted = reply.status === 'accepted';
      const ack = reply.data;
      requireThat(ack.nextSequence === sequence + Number(accepted)
        && ack.nextStart === String(progress.queued + (accepted ? frames : 0))
        && ack.acceptedFrames === (accepted ? frames : 0),
      'The live pipe changed the ordered admission range or spent a backpressured sequence.');
      if (!accepted) return;
      progress.queued += frames;
      sequence++;
      if (progress.queued === length) {
        const ended = (await request('flush')).data.end;
        requireThat(ended === String(length), 'A flush did not confirm the complete admitted source.');
        flushed = true;
      }
    }
    const frames = Math.min(maximumWireFrames, room, progress.queued - progress.handedToPlayback);
    const reply = (await request('read-audio', {frames})).data;
    requireThat(Number.isSafeInteger(reply.frames) && reply.frames >= 0 && reply.frames <= frames
      && Array.isArray(reply.samples) && reply.samples.length === reply.frames
      && reply.samples.every(value => Number.isFinite(value) && Math.abs(value) <= 1),
    'The verified pipe returned an invalid PCM block.');
    if (reply.frames) {
      const appended = await worklet.command('append', generation,
        {samples: new Float32Array(reply.samples), start: progress.handedToPlayback});
      progress.handedToPlayback += reply.frames;
      requireThat(appended.handed === progress.handedToPlayback,
        'Worklet acknowledgement lost the exact contiguous engine PCM interval.');
    }
  }

  async function fillWhileHeld(limit) {
    while (progress.handedToPlayback < limit) {
      const before = progress.handedToPlayback;
      await feed(limit);
      if (before === progress.handedToPlayback) await nextFrame();
    }
  }

  async function present(tick, repeat = false) {
    requireThat(Number.isSafeInteger(tick) && tick >= progress.presented && tick <= progress.handedToPlayback,
      'Native audio presentation escaped the consumed PCM range.');
    if (!repeat && tick === progress.presented && lastPose) return lastPose;
    const reply = (await request('present', {position: String(tick)})).data;
    requireThat(reply.pose === (tick === length ? 'Ended' : 'Applied') &&
      Array.isArray(reply.values) && reply.values.length === 1 && near(reply.values[0], expectedPose(tick), 2e-5),
    'The protected live pose disagrees with its authored frame at the actual consumed sample.');
    progress.presented = tick;
    const observedLag = worklet.latest.consumed - tick;
    requireThat(observedLag >= 0, 'The rendered pose attempted to lead the last delivered worklet position.');
    lagCount++;
    lagMaximum = Math.max(lagMaximum, observedLag);
    lagSum += observedLag;
    const signedJawRadians = scene.present(reply.values[0]);
    lastPose = {tick: String(tick), value: reply.values[0], signedJawRadians};
    if (tick >= eventStart && tick <= eventEnd && !events['jaw-sustain']) events['jaw-sustain'] = lastPose;
    return lastPose;
  }

  await worklet.command('reset', generation);
  await fillWhileHeld(starvationTick);
  await worklet.command('start', generation);
  while (worklet.latest.consumed < starvationTick) {
    checkDeadline();
    await nextFrame();
    await present(worklet.latest.consumed);
  }
  const held = worklet.latest;
  const heldPose = await present(held.consumed, true);
  requireThat(held.consumed === starvationTick && held.queued === 0 && near(heldPose.value, high),
    'The intentionally starved worklet did not stop at the admitted jaw hold marker.');
  while (worklet.latest.underrunFrames - held.underrunFrames < rate / 20) {
    checkDeadline();
    await nextFrame();
    const sample = worklet.latest;
    requireThat(sample.consumed === starvationTick && sample.nonzeroSamples === held.nonzeroSamples,
      'The starved worklet advanced source audio or produced unsubmitted samples.');
    scene.verify(heldPose.signedJawRadians);
  }
  const starved = await worklet.command('hold', generation);
  const starvedPose = await present(starved.consumed, true);
  requireThat(starved.consumed === starvationTick && starved.lastQuantumPeak === 0
    && starved.contextEndFrame > held.contextEndFrame && near(starvedPose.signedJawRadians, heldPose.signedJawRadians),
  'The starving output did not render silent quanta while holding the same signed face pose.');
  const heldCapture = scene.capture(starvedPose.signedJawRadians);
  await fillWhileHeld(starvationTick + 4800);
  scene.verify(heldPose.signedJawRadians);
  await worklet.command('start', generation);
  while (worklet.latest.consumed <= starvationTick) {
    checkDeadline();
    await nextFrame();
  }
  const resumedAt = worklet.latest.consumed;
  const resumedPose = await present(resumedAt);
  requireThat(resumedAt <= starvationTick + 1200 && near(resumedPose.signedJawRadians, heldPose.signedJawRadians),
    'The worklet did not resume within the same contiguous calibrated pose.');
  const starvation = {tick: starvationTick, outputFrames: starved.underrunFrames - held.underrunFrames,
    heldJawRadians: heldPose.signedJawRadians, resumedAt};

  let cancellation = null;
  const limit = control.terminal === 'close' ? length : 18000;
  for (;;) {
    checkDeadline();
    await feed(limit);
    await nextFrame();
    const current = worklet.latest;
    await present(current.consumed);
    if (control.terminal === 'close' && current.consumed === length) break;
    if (control.terminal === 'cancel' && events['jaw-sustain'] &&
      current.consumed >= 9000 && current.queued >= 1200 && current.consumed < 14400) break;
  }

  const terminalAudio = await worklet.command('hold', generation);
  const finalPose = await present(terminalAudio.consumed, true);
  requireThat(terminalAudio.handed === progress.handedToPlayback &&
    terminalAudio.nonzeroSamples > terminalAudio.consumed * 0.80 && terminalAudio.sampleEnergy > 0 &&
    terminalAudio.renderQuanta > 0 && events['jaw-sustain'],
  'No actual sustained jaw event or source PCM reached the browser audio output graph.');
  const captured = await worklet.command('capture', generation);
  requireThat(captured.pcm instanceof Int16Array && captured.pcm.length === progress.presented,
    'The consumed PCM evidence length differs from the actual face clock.');
  const pcmBytes = new DataView(new ArrayBuffer(captured.pcm.length * 2));
  for (let index = 0; index < captured.pcm.length; index++) pcmBytes.setInt16(index * 2, captured.pcm[index], true);
  const pcmSha256 = hex(await crypto.subtle.digest('SHA-256', pcmBytes.buffer));
  const staleTicket = {...ticket, generation: generation > 1 ? generation - 1 : generation + 1};
  const rejected = await exchange('present', {ticket: staleTicket, position: '0'}, ['stale']);
  const stalePipeRejected = ticketMatches(rejected.data?.ticket, staleTicket);
  requireThat(stalePipeRejected, 'The protected pipe did not reject the retired actor generation.');
  scene.verify(finalPose.signedJawRadians);
  if (control.terminal === 'close') {
    requireThat(flushed && progress.queued === length && progress.handedToPlayback === length
      && progress.presented === length && terminalAudio.queued === 0 && near(finalPose.value, neutral),
    'The browser attempted to close before draining the exact admitted line to its neutral endpoint.');
    await request('close');
    scene.verify(0);
  } else {
    requireThat(!flushed && progress.queued < length && terminalAudio.queued > 0 &&
      terminalAudio.queued === progress.handedToPlayback - terminalAudio.consumed && terminalAudio.consumed >= 9000 &&
      terminalAudio.consumed < 14400 && near(finalPose.value, high),
    'The browser did not interrupt actual playback with admitted PCM still queued.');
    await request('cancel');
    const resetGeneration = generation + 1;
    const reset = await worklet.command('reset', resetGeneration);
    const stale = await worklet.command('append', generation,
      {samples: new Float32Array([0.015]), start: terminalAudio.handed}, 'stale');
    requireThat(reset.consumed === 0 && reset.queued === 0 && stale.generation === resetGeneration &&
      stale.consumed === 0 && stale.queued === 0, 'Cancelled PCM or a stale append survived the audio reset.');
    scene.present(neutral);
    const silentStart = await worklet.command('start', resetGeneration);
    while (worklet.latest.underrunFrames <= silentStart.underrunFrames) {
      checkDeadline();
      await nextFrame();
    }
    const silence = await worklet.command('hold', resetGeneration);
    requireThat(silence.outputFrames > silentStart.outputFrames && silence.lastQuantumPeak === 0 &&
      silence.consumed === 0 && silence.queued === 0 && silence.nonzeroSamples === 0,
    'The cancelled browser source leaked PCM into a later audio render quantum.');
    scene.verify(0);
    cancellation = {consumed: terminalAudio.consumed, queued: terminalAudio.queued, resetGeneration,
      resetConsumed: reset.consumed, silentFrames: silence.underrunFrames - silentStart.underrunFrames,
      stalePipeRejected, staleWorkletRejected: stale.outcome === 'stale'};
  }
  const neutralCapture = scene.capture(0);
  requireThat(heldCapture !== neutralCapture, 'The rendered held jaw and terminal neutral PNGs are identical.');
  return {
    captures: {held: heldCapture, neutral: neutralCapture},
    proof: {
      schemaVersion: 'bubo-live-browser-proof/v1', status: 'passed', profile: 'prepared-mono-pcm',
      terminal: control.terminal, ticket,
      progress: Object.fromEntries(Object.entries(progress).map(([name, position]) => [name, String(position)])),
      events,
      browser: {sampleRate: rate, renderQuanta: terminalAudio.renderQuanta, nonzeroSamples: terminalAudio.nonzeroSamples,
        pcmSha256, starvation, cancellation, baseline: scene.baseline, muted: true,
        poseSampleLag: {count: lagCount, maximum: lagMaximum, mean: lagSum / lagCount}}
    }
  };
}

run.addEventListener('click', async () => {
  let context, scene, worklet;
  run.disabled = true;
  try {
    if (status) status.textContent = 'Running live playback';
    const control = window.buboControl;
    requireThat(control && typeof window.buboExchange === 'function' && THREE.REVISION === '180',
      'The browser fixture needs the protected live bridge and exact Three.js r180.');
    context = new AudioContext({sampleRate: rate, latencyHint: 'interactive'});
    await context.resume();
    const fixture = await readPerformancePackage({
      inventory: ['package.json', 'bindings.json', 'performance.glb'],
      packageSha256: control.packageSha256 ?? document.querySelector('#package-digest')?.content,
      read: readAsset
    });
    requireThat(fixture.sealed.audio == null && fixture.sealed.clock?.rate === rate &&
      fixture.sealed.clock.length === '48000', 'Use the exact offline synthetic Blender actor source.');
    const source = await new GLTFLoader().parseAsync(fixture.glb, '');
    scene = buildScene(source, fixture.sealed, fixture.bindings);
    worklet = await attachAudio(context);
    const {proof, captures} = await exercise(control, fixture.sealed, scene, worklet);
    worklet.dispose();
    worklet = undefined;
    await context.close();
    window.performanceCaptures = captures;
    window.performanceProof = proof;
    if (status) status.textContent = 'Live playback passed';
  } catch (error) {
    scene?.dispose();
    worklet?.dispose();
    if (context && context.state !== 'closed') await context.close().catch(() => {});
    window.performanceProof = {status: 'failed', error: String(error?.stack ?? error)};
    if (status) status.textContent = 'Live playback failed';
  }
}, {once: true});

run.disabled = false;
