import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {fixtureGlb} from './performance-engine-fixture.mjs';
import {readFileSync} from 'node:fs';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {bindPerformance, makeThreePerformance, prepareSealedThreePerformance, threeGltfNodeResolver} from '../resources/model-to-performance/engines/threejs-performance.mjs';
import {createWebAudioPerformanceTransport} from '../resources/model-to-performance/engines/web-audio-performance.mjs';
import {readPerformancePackage} from '../resources/model-to-performance/engines/performance-package.mjs';
import {playbackBounds} from '../resources/model-to-performance/engines/performance-clock.mjs';

const dependencies = process.argv[2];
if (!dependencies) throw new Error('Pass a directory containing the host-locked three package.');
const threeFile = name => pathToFileURL(path.resolve(dependencies, 'three', name)).href;
const THREE = await import(threeFile('build/three.module.js'));
const {GLTFLoader} = await import(threeFile('examples/jsm/loaders/GLTFLoader.js'));
if (!globalThis.ProgressEvent) {
  globalThis.ProgressEvent = class extends Event {
    constructor(type, init) { super(type); Object.assign(this, init); }
  };
}

function port() {
  let playback = {state: 'paused', tick: 0};
  const input = {
    prepare(asset) {
      assert.deepEqual(asset, {assetId: 'local-line', start: 120, length: 24000, rate: 24000});
      playback = {state: 'scheduled', tick: 0};
    },
    play() { playback.state = 'scheduled'; },
    pause() { playback.state = 'paused'; },
    seek(value) { playback.tick = value; },
    setRate(value) { input.speed = value; },
    stop() { playback = {state: 'paused', tick: 0}; },
    read() { return playback; },
    advance(state, tick) { playback = {state, tick}; }
  };
  return input;
}

const sha = 'a'.repeat(64);
const manifest = {
  schemaVersion: 'bubo-performance-blender-bindings/v1',
  rigFingerprint: sha,
  clip: 'PerformanceFace',
  clock: {rate: 24000, length: '24000'},
  frameRate: {numerator: 60, denominator: 1},
  channels: [0, 1].map(primitive => ({
    id: 'left-wink', kind: 'shapeKeyWeight', node: 0, primitive,
    targetIndex: 0, name: 'wink.L', neutral: 0.1, min: 0, max: 1, reduced: true
  }))
};
const near = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-6, `${actual} differs from ${expected}`);
near(playbackBounds({...manifest, frameRate: 30000 / 1001}).frameDuration, 1001 / 30000);
assert.equal(playbackBounds({...manifest, frameRate: {numerator: 30000, denominator: 1001}}).frameDuration, 1001 / 30000);
assert.throws(() => playbackBounds({...manifest, frameRate: 240.5}), /frame duration/);
assert.throws(() => playbackBounds({...manifest, frameRate: {numerator: 30000, denominator: 0}}), /frame duration/);

async function actorFixture(audio, options = {}) {
  const imported = await new GLTFLoader().parseAsync(fixtureGlb(), '');
  const actor = imported.scene;
  const face = actor.getObjectByName('Face');
  const resolveNode = (node, primitive) => {
    assert.equal(node, 0);
    const object = face.children[primitive];
    assert.equal(imported.parser.associations.get(object).primitives, primitive);
    return object;
  };
  const performance = makeThreePerformance(manifest, audio ? {assetId: 'local-line', start: 120} : null, resolveNode);
  const clip = imported.animations.find(item => item.name === 'PerformanceFace');
  const bodyClip = imported.animations.find(item => item.name === 'BodyIdle');
  const body = new THREE.AnimationMixer(actor);
  body.clipAction(bodyClip).play();
  body.setTime(0.25);
  for (const node of face.children) node.morphTargetInfluences[1] = 0.45;
  const args = {THREE, actor, performance, clip, rigFingerprint: sha, resolveNode, audio, ...options};
  const controller = bindPerformance(args);
  return {controller, actor, face, args};
}

let time = 100;
const source = port();
const first = await actorFixture(source, {now: () => time});
const second = await actorFixture(null, {now: () => time});
const a = first.controller, b = second.controller;
const expectActor = (fixture, expected) => {
  for (const node of fixture.face.children) {
    near(node.morphTargetInfluences[0], expected);
    near(node.morphTargetInfluences[1], 0.45);
  }
  near(fixture.actor.getObjectByName('Body').position.x, 0.1);
};
await a.prepare();
await b.prepare();
await a.play();
a.present();
expectActor(first, 0.1);
source.advance('playing', 12000);
a.present();
expectActor(first, 0.9);
expectActor(second, 0.1);
await b.play();
time += 250;
b.present('reduced');
expectActor(second, 0.5);
await a.pause();
await a.seek(6000);
a.present();
expectActor(first, 0.5);
await a.setRate(1.5);
assert.equal(source.speed, 1.5);
await a.resume();
source.advance('playing', 12000);
a.present('culled');
expectActor(first, 0.1);
a.present();
expectActor(first, 0.9);
source.advance('ended', 24000);
a.present();
assert.equal(a.inspect().state, 'ended');
await a.seek(6000);
assert.deepEqual(source.read(), {state: 'paused', tick: 6000});
a.present();
assert.equal(a.inspect().state, 'paused');
expectActor(first, 0.5);
await a.resume();
source.advance('playing', 12000);
a.present();
expectActor(first, 0.9);
await a.interrupt();
time += 50;
a.present();
expectActor(first, 0.5);
time += 50;
a.present();
expectActor(first, 0.1);
time += 1000;
b.present();
assert.equal(b.inspect().state, 'ended');
await b.seek(6000);
time += 400;
b.present();
assert.equal(b.inspect().state, 'paused');
assert.equal(b.inspect().tick, 6000);
expectActor(second, 0.5);
await b.resume();
time += 250;
b.present();
assert.equal(b.inspect().tick, 12000);
expectActor(second, 0.9);
assert.throws(() => bindPerformance(first.args), /free actor/);
await a.dispose();
await a.dispose();
await b.reset();
assert.equal(b.inspect().state, 'bound');
await b.dispose();

{
  const imported = await new GLTFLoader().parseAsync(fixtureGlb({
    editDocument(data) { data.meshes[0].extras.targetNames[1] = 'JawShape'; }
  }), '');
  const actor = imported.scene, face = actor.getObjectByName('Face');
  const resolve = threeGltfNodeResolver(imported);
  const clip = imported.animations.find(item => item.name === manifest.clip);
  const channels = [0, 1].flatMap(primitive => {
    const row = {kind: 'shapeKeyWeight', node: 0, primitive, min: 0, max: 1};
    return [{...row, id: 'left-wink', name: 'wink.L', targetIndex: 0, neutral: 0.1},
      {...row, id: 'jaw-open', name: 'JawShape', targetIndex: 1, neutral: 0.3}];
  });
  const bindings = {...manifest, channels};
  const sealed = {...bindings, schemaVersion: 'hephaera-performance-package/v1', channels: structuredClone(channels)};
  const expect = (wink, jaw) => {
    assert.equal(face.children.length, 2);
    for (const mesh of face.children) {
      near(mesh.morphTargetInfluences[0], wink);
      near(mesh.morphTargetInfluences[1], jaw);
    }
  };
  const noResolve = () => assert.fail('Invalid profile reached the actor.');
  for (const reducedChannels of [null, [], {}, 'jaw-open', ['jaw-open', 'jaw-open'], ['jaw-open', 'unknown'],
    ['JawShape'], ['jaw-open '], ['jaw-open\n'], [42], new Array(1), Array(257).fill('jaw-open')]) {
    assert.throws(() => prepareSealedThreePerformance(sealed, bindings, noResolve, {reducedChannels}), /Reduced channels/);
  }
  assert.throws(() => prepareSealedThreePerformance({...sealed, channels: channels.slice().reverse()}, bindings,
    noResolve, {reducedChannels: ['jaw-open']}), /exact sealed/);
  expect(0.1, 0.3);
  const legacy = {...bindings, channels: channels.map(row => ({...row, reduced: row.id === 'left-wink'}))};
  for (const [source, reducedChannels, wink, jaw] of [
    [bindings, undefined, 0.9, 0.8], [bindings, ['jaw-open'], 0.1, 0.8],
    [legacy, undefined, 0.9, 0.3], [legacy, ['jaw-open'], 0.1, 0.8]
  ]) {
    let now = 0;
    const performance = prepareSealedThreePerformance({...sealed, channels: structuredClone(source.channels)},
      source, resolve, {reducedChannels});
    if (reducedChannels) reducedChannels.length = 0;
    const controller = bindPerformance({THREE, actor, clip, performance, rigFingerprint: sha, resolveNode: resolve, now: () => now});
    await controller.prepare();
    await controller.play();
    now = 500;
    controller.present();
    expect(0.9, 0.8);
    controller.present('reduced');
    expect(wink, jaw);
    now = 600;
    controller.present('culled');
    expect(0.1, 0.3);
    assert.equal(controller.inspect().tick, 14400);
    now = 750;
    controller.present();
    expect(0.5, 0.55);
    await controller.dispose();
    expect(0.1, 0.3);
  }
  assert.deepEqual(bindings.channels, sealed.channels);
  assert.ok(makeThreePerformance(bindings, null, resolve).bindings.every(binding => !binding.reduced));
  console.log('PASS: Three.js reduced detail selects both split jaw targets, retains default and legacy masks, and resumes at the absolute tick.');
}

for (const mutation of ['reparent', 'array', 'name', 'geometry']) {
  let now = 0;
  const {controller, face} = await actorFixture(null, {now: () => now});
  await controller.prepare();
  await controller.play();
  now = 250;
  controller.present();
  const [kept, moved] = face.children;
  const original = moved.morphTargetInfluences;
  original[0] = 0.37;
  if (mutation === 'reparent') new THREE.Group().add(moved);
  if (mutation === 'array') moved.morphTargetInfluences = [0.37, 0.45];
  if (mutation === 'name') moved.morphTargetDictionary['wink.L'] = 1;
  if (mutation === 'geometry') moved.geometry = new THREE.BufferGeometry();
  now = 500;
  assert.throws(() => controller.present(), /bound facial target changed/);
  assert.equal(controller.inspect().state, 'ended');
  near(kept.morphTargetInfluences[0], 0.5); // no partial write before the invalid second primitive
  await controller.dispose();
  near(kept.morphTargetInfluences[0], 0.1);
  near(original[0], 0.37);
  near(moved.morphTargetInfluences[0], 0.37);
}

{
  let now = 0;
  const actor = new THREE.Group(), head = new THREE.Group(), bone = new THREE.Bone();
  actor.add(head);
  head.add(bone);
  bone.name = 'Jaw';
  const neutral = [0, 0, 0, 1];
  const clip = new THREE.AnimationClip('PerformanceFace', 1, [
    new THREE.QuaternionKeyframeTrack('Jaw.quaternion', [0, 1], [...neutral, 0, 1, 0, 0])
  ]);
  const performance = makeThreePerformance({...manifest, channels: [
    {kind: 'boneRotation', node: 0, neutralQuaternion: neutral}
  ]}, null, () => bone);
  const controller = bindPerformance({THREE, actor, clip, performance, rigFingerprint: sha,
    resolveNode: () => bone, now: () => now});
  await controller.prepare();
  await controller.play();
  now = 500;
  controller.present();
  await controller.interrupt();
  new THREE.Group().add(head);
  bone.quaternion.setFromAxisAngle(new THREE.Vector3(1, 0, 0), 0.7);
  const replacement = bone.quaternion.clone();
  now += 50;
  controller.present();
  assert.ok(bone.quaternion.equals(replacement));
  await controller.dispose();
  assert.ok(bone.quaternion.equals(replacement));
}

const delayed = port();
let entered;
const starting = new Promise(resolve => { entered = resolve; });
let cancelled = false;
delayed.play = ({signal}) => new Promise((resolve, reject) => {
  entered();
  signal.addEventListener('abort', () => {
    cancelled = true;
    reject(signal.reason);
  }, {once: true});
});
const racing = await actorFixture(delayed);
await racing.controller.prepare();
const inFlight = assert.rejects(racing.controller.play(), /generation retired/);
await starting;
await racing.controller.dispose();
await inFlight;
assert.equal(cancelled, true);
assert.equal(racing.controller.inspect().state, 'disposed');
expectActor(racing, 0.1);
assert.throws(() => bindPerformance({...racing.args, rigFingerprint: 'b'.repeat(64)}), /actor rig or clip/);
const badMask = structuredClone(racing.args.performance);
badMask.bindings[0].targets[0].index = 1;
assert.throws(() => bindPerformance({...racing.args, performance: badMask}), /name or order/);

for (const transition of ['ended', 'lost']) {
  const transport = port();
  const seekImmediately = transport.seek;
  const stop = transport.stop;
  const events = [];
  let enteredSeek, releaseSeek;
  let signal;
  const seeking = new Promise(resolve => { enteredSeek = resolve; });
  const release = new Promise(resolve => { releaseSeek = resolve; });
  transport.seek = async (value, operation) => {
    transport.seek = seekImmediately;
    signal = operation.signal;
    enteredSeek();
    await release;
    // A stale asynchronous port attempts to start playback even after cancellation.
    transport.advance('playing', value);
    events.push('late-seek');
  };
  transport.stop = () => { events.push('stop'); stop(); };
  const fixture = await actorFixture(transport);
  await fixture.controller.prepare();
  await fixture.controller.play();
  const stale = assert.rejects(fixture.controller.seek(12000), /generation retired/);
  await seeking;
  transport.advance(transition, 24000);
  fixture.controller.present();
  assert.equal(fixture.controller.inspect().state, 'ended');
  assert.equal(signal.aborted, true);
  const after = fixture.controller.seek(6000);
  releaseSeek();
  await stale;
  await after;
  assert.deepEqual(events, ['late-seek', 'stop']);
  assert.deepEqual(transport.read(), {state: 'paused', tick: 6000});
  fixture.controller.present();
  expectActor(fixture, 0.5);
  await fixture.controller.dispose();
}

for (const method of ['interrupt', 'stop', 'reset', 'dispose']) {
  const transport = port();
  const stop = transport.stop;
  const events = [];
  let enterSeek, releaseSeek, firstStop;
  const seeking = new Promise(resolve => { enterSeek = resolve; });
  const release = new Promise(resolve => { releaseSeek = resolve; });
  const quiet = new Promise(resolve => { firstStop = resolve; });
  transport.seek = async value => {
    enterSeek();
    await release;
    transport.advance('playing', value);
    events.push('late-seek');
  };
  transport.stop = () => { events.push('stop'); stop(); firstStop(); };
  const {controller} = await actorFixture(transport);
  await controller.prepare();
  await controller.play();
  const stale = assert.rejects(controller.seek(12000), /generation retired/);
  await seeking;
  const halted = controller[method]();
  await quiet;
  assert.deepEqual(events, ['stop']);
  assert.deepEqual(transport.read(), {state: 'paused', tick: 0});
  releaseSeek();
  await stale;
  await halted;
  assert.deepEqual(events, ['stop', 'late-seek', 'stop']);
  assert.deepEqual(transport.read(), {state: 'paused', tick: 0});
  await controller.dispose();
}

{
  const transport = port();
  const stop = transport.stop;
  const events = [];
  let enterSeek, releaseSeek, firstStop;
  const seeking = new Promise(resolve => { enterSeek = resolve; });
  const release = new Promise(resolve => { releaseSeek = resolve; });
  const quiet = new Promise(resolve => { firstStop = resolve; });
  transport.seek = async value => {
    enterSeek();
    await release;
    transport.advance('playing', value);
    events.push('late-seek');
  };
  transport.stop = () => { events.push('stop'); stop(); firstStop(); };
  const {controller} = await actorFixture(transport);
  await controller.prepare();
  await controller.play();
  const stale = assert.rejects(controller.seek(12000), /generation retired/);
  await seeking;
  const superseded = assert.rejects(controller.stop(), /generation retired/);
  const disposed = controller.dispose();
  await quiet;
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(events, ['stop']);
  assert.deepEqual(transport.read(), {state: 'paused', tick: 0});
  releaseSeek();
  await Promise.all([stale, superseded, disposed]);
  assert.deepEqual(events, ['stop', 'late-seek', 'stop']);
  assert.deepEqual(transport.read(), {state: 'paused', tick: 0});
}

let heardAt = 0;
const audioCalls = [];
const context = {
  currentTime: 1,
  state: 'running',
  getOutputTimestamp() { return {contextTime: heardAt}; },
  createBufferSource() {
    return {playbackRate: {value: 1},
      connect() {},
      start(...args) { audioCalls.push(['start', this.playbackRate.value, ...args]); },
      stop() { audioCalls.push(['stop']); },
      disconnect() { audioCalls.push(['disconnect']); }
    };
  }
};
context.destination = {context};
const audioBridge = createWebAudioPerformanceTransport({context, leadSeconds: 0, resolveBuffer: async id => {
  assert.equal(id, 'verified');
  return {length: 36000, sampleRate: 24000};
}});
const operation = {signal: new AbortController().signal};
await audioBridge.prepare({assetId:'verified', rate:24000, start:6000, length:24000}, operation);
audioBridge.play(operation);
assert.deepEqual(audioCalls[0], ['start', 1, 1, 0.25, 1]);
assert.deepEqual(audioBridge.read(), {state:'scheduled', tick:0});
heardAt = 1.25;
assert.deepEqual(audioBridge.read(), {state:'playing', tick:6000});
context.currentTime = 1.5;
audioBridge.setRate(2, operation);
assert.deepEqual(audioCalls.at(-1), ['start', 2, 1.5, 0.5, 0.75]);
heardAt = 1.75;
assert.deepEqual(audioBridge.read(), {state:'playing', tick:18000});
audioBridge.pause(operation);
assert.deepEqual(audioBridge.read(), {state:'paused', tick:18000});
audioBridge.seek(12000, operation);
assert.deepEqual(audioBridge.read(), {state:'paused', tick:12000});
audioBridge.play(operation);
context.state = 'suspended';
assert.equal(audioBridge.read().state, 'lost');
audioBridge.dispose();
assert.deepEqual(audioCalls.at(-1), ['disconnect']);

const endedBridge = createWebAudioPerformanceTransport({context, leadSeconds: 0, resolveBuffer: async id => {
  assert.equal(id, 'local-line');
  return {length: 36000, sampleRate: 24000};
}});
const replay = await actorFixture(endedBridge);
context.state = 'running';
context.currentTime = heardAt = 10;
await replay.controller.prepare();
await replay.controller.play();
context.currentTime = heardAt = 11;
replay.controller.present();
assert.equal(replay.controller.inspect().state, 'ended');
const starts = () => audioCalls.filter(([event]) => event === 'start').length;
const startsBeforeSeek = starts();
await replay.controller.seek(6000);
context.currentTime = heardAt = 12;
replay.controller.present();
assert.equal(replay.controller.inspect().state, 'paused');
assert.equal(starts(), startsBeforeSeek);
expectActor(replay, 0.5);
await replay.controller.resume();
assert.equal(starts(), startsBeforeSeek + 1);
assert.deepEqual(audioCalls.at(-1), ['start', 1, 12, 0.255, 0.75]);
context.currentTime = heardAt = 12.25;
replay.controller.present();
expectActor(replay, 0.9);
await replay.controller.seek(24000);
assert.deepEqual(endedBridge.read(), {state: 'ended', tick: 24000});
replay.controller.present();
assert.equal(replay.controller.inspect().state, 'ended');
assert.equal(replay.controller.inspect().tick, 24000);
expectActor(replay, 0.1);
await replay.controller.seek(6000);
assert.equal(starts(), startsBeforeSeek + 1);
await replay.controller.resume();
context.state = 'suspended';
replay.controller.present();
assert.equal(replay.controller.inspect().state, 'ended');
expectActor(replay, 0.1);
await replay.controller.seek(6000);
context.state = 'running';
assert.equal(starts(), startsBeforeSeek + 2);
assert.deepEqual(endedBridge.read(), {state: 'paused', tick: 6000});
await replay.controller.dispose();
endedBridge.dispose();
for (const [method, args] of [['seek', [6000]], ['setRate', [2]]]) {
  for (const moveBeforeCall of [true, false]) {
    const transport = createWebAudioPerformanceTransport({context, leadSeconds: 0,
      resolveBuffer: async () => ({length: 36000, sampleRate: 24000})});
    const {controller, face} = await actorFixture(transport);
    context.currentTime = heardAt = 15;
    await controller.prepare();
    await controller.play();
    context.currentTime = heardAt = 15.5;
    controller.present();
    assert.equal(controller.inspect().tick, 12000);
    const count = starts();
    const other = new THREE.Group();
    if (moveBeforeCall) other.add(face);
    const pending = controller[method](...args);
    if (!moveBeforeCall) other.add(face);
    await assert.rejects(pending, /bound facial target changed/);
    assert.equal(controller.inspect().state, 'ended');
    assert.equal(starts(), count);
    await controller.dispose();
    assert.deepEqual(audioCalls.at(-1), ['disconnect']);
    for (const mesh of face.children) near(mesh.morphTargetInfluences[0], 0.9);
    transport.dispose();
  }
}

for (const [method, args] of [['pause', []], ['seek', [6000]], ['setRate', [2]]]) {
  let reads = 0;
  const changing = {...context, currentTime: 18, getOutputTimestamp() {
    return {contextTime: ++reads === 3 ? NaN : 18.5};
  }};
  changing.destination = {context: changing};
  const transport = createWebAudioPerformanceTransport({context: changing, leadSeconds: 0,
    resolveBuffer: async () => ({length: 36000, sampleRate: 24000})});
  const fixture = await actorFixture(transport);
  const {controller} = fixture;
  await controller.prepare();
  await controller.play();
  controller.present();
  expectActor(fixture, 0.9);
  const count = starts();
  await controller[method](...args);
  assert.equal(reads, 3); // presentation, successful clock preflight, failed transport sample
  assert.equal(controller.inspect().state, 'ended');
  assert.equal(controller.inspect().tick, 12000);
  assert.equal(starts(), count);
  assert.deepEqual(audioCalls.at(-1), ['disconnect']);
  expectActor(fixture, 0.1);
  await controller.dispose();
  transport.dispose();
}

for (const [method, args] of [['pause', []], ['seek', [6000]], ['setRate', [2]]]) {
  const transport = createWebAudioPerformanceTransport({context, leadSeconds: 0,
    resolveBuffer: async () => ({length: 36000, sampleRate: 24000})});
  const fixture = await actorFixture(transport);
  const {controller} = fixture;
  context.state = 'running';
  context.currentTime = heardAt = 20;
  await controller.prepare();
  await controller.play();
  context.currentTime = heardAt = 20.5;
  controller.present();
  expectActor(fixture, 0.9);
  const count = starts();
  if (method === 'setRate') heardAt = NaN;
  else context.state = 'suspended';
  assert.deepEqual(transport.read(), {state: 'lost', tick: 12000});
  await controller[method](...args);
  controller.present();
  assert.equal(controller.inspect().state, 'ended');
  assert.equal(controller.inspect().tick, 12000);
  expectActor(fixture, 0.1);
  context.state = 'running';
  context.currentTime = heardAt = 21;
  assert.throws(() => controller.resume(), /unavailable/);
  await controller.seek(12000);
  assert.equal(starts(), count);
  await controller.resume();
  assert.deepEqual(audioCalls.at(-1), ['start', 1, 21, 0.505, 0.5]);
  await controller.dispose();
  transport.dispose();
}
console.log('PASS: real GLTFLoader GLB, split primitive masks, two actors, playback and stale bindings. Web Audio output-timing port exercised with a deterministic context fixture.');

if (process.argv[3] || process.argv[4]) {
  if (!process.argv[3] || !process.argv[4]) throw new Error('Pass both diagnostic GLB and binding JSON.');
  const resources = {'bindings.json': readFileSync(process.argv[4]), 'performance.glb': readFileSync(process.argv[3])};
  const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
  const ref = name => ({path: name, sha256: sha256(resources[name]), bytes: resources[name].byteLength});
  const metadata = JSON.parse(resources['bindings.json']);
  resources['package.json'] = Buffer.from(JSON.stringify({
    schemaVersion:'hephaera-performance-package/v1', clip:metadata.clip, clock:metadata.clock,
    rigFingerprint:metadata.rigFingerprint, channels:metadata.channels,
    glb:ref('performance.glb'), bindings:ref('bindings.json')
  }));
  const request = {inventory:Object.keys(resources), read:name => resources[name], packageSha256:sha256(resources['package.json'])};
  const {sealed, bindings:binding, glb} = await readPerformancePackage(request);
  await assert.rejects(readPerformancePackage({...request, inventory:[...request.inventory, 'private.wav']}), /inventory/);
  await assert.rejects(readPerformancePackage({...request, packageSha256:'0'.repeat(64)}), /digest/);
  await assert.rejects(readPerformancePackage({
    ...request,
    read(name) {
      if (name !== 'performance.glb') return resources[name];
      const changed = Buffer.from(resources[name]);
      changed[0] = 0;
      return changed;
    }
  }), /digest/);
  const imported = await new GLTFLoader().parseAsync(glb, '');
  const resolve = threeGltfNodeResolver(imported);
  assert.throws(() => prepareSealedThreePerformance({...sealed, clip:'other'}, binding, resolve), /different performances/);
  assert.throws(() => prepareSealedThreePerformance({...sealed, audio:{assetId:'line', playableStart:1, playableEnd:2}}, binding, resolve),
    /interval/);
  const clip = imported.animations.find(item => item.name === binding.clip);
  const bodyClip = imported.animations.find(item => item.name === binding.bodyClip);
  const body = new THREE.AnimationMixer(imported.scene);
  body.clipAction(bodyClip).play();
  body.setTime(0.25);
  const bodyNode = imported.scene.getObjectByName('HandR');
  const bodyPosition = bodyNode.position.toArray();
  let elapsed = 0;
  const performance = prepareSealedThreePerformance(sealed, binding, resolve);
  const player = bindPerformance({
    THREE, actor:imported.scene, clip, performance, rigFingerprint:binding.rigFingerprint, resolveNode:resolve,
    now: () => elapsed
  });
  await player.prepare();
  await player.play();
  const wink = binding.channels.find(channel => channel.name === 'BlinkLeft');
  const opposite = binding.channels.find(channel => channel.name === 'BlinkRight');
  const jaw = binding.channels.find(channel => channel.kind === 'boneRotation');
  const winkMesh = resolve(wink.node, wink.primitive), oppositeMesh = resolve(opposite.node, opposite.primitive);
  const jawBone = resolve(jaw.node);
  const rest = new THREE.Quaternion().fromArray(jaw.neutralQuaternion).normalize();
  let largestWink = 0, asymmetry = 0, jawTravel = 0;
  for (elapsed = 0; elapsed <= clip.duration * 1000; elapsed += 1000 / 60) {
    player.present();
    largestWink = Math.max(largestWink, winkMesh.morphTargetInfluences[wink.targetIndex]);
    asymmetry = Math.max(asymmetry, winkMesh.morphTargetInfluences[wink.targetIndex] - oppositeMesh.morphTargetInfluences[opposite.targetIndex]);
    jawTravel = Math.max(jawTravel, rest.angleTo(jawBone.quaternion));
    assert.deepEqual(bodyNode.position.toArray(), bodyPosition);
  }
  assert.ok(asymmetry > 0.3 && largestWink > 0.4 && jawTravel > 0.15,
    'Imported authored tracks did not preserve the wink and jaw motion.');
  await player.dispose();
  near(jawBone.quaternion.angleTo(rest), 0);
  near(winkMesh.morphTargetInfluences[wink.targetIndex], wink.neutral);
  body.stopAllAction();
  body.uncacheRoot(imported.scene);
  console.log('PASS: Blender GLB retained asymmetric facial weights, local jaw motion, exact neutral and the separately sampled body clip.');
}
