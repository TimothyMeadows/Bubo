import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {existsSync} from 'node:fs';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {approvedAudio, decodedFrames, finalBodyX, finalWink, fixtureWave, initialBodyX, initialWink, makeReviewFixture, rate} from './performance-review-preview-fixture.mjs';
import {bindClockedPerformance, bindClockedPerformanceReview} from '../resources/model-to-performance/engines/performance-clock.mjs';
import {openThreePerformanceReview} from '../resources/model-to-performance/engines/threejs-performance-review.mjs';
import {prepareLocalReviewSource} from '../resources/model-to-performance/engines/performance-review-source.mjs';

let time = 0, sampled = 0;
const silentOptions = {performance: {clock: {rate: 24000, length: '24000'}, audio: null},
  curves: [{apply(seconds) { sampled = seconds; }, reset() { sampled = 0; }}], now: () => time};
const game = bindClockedPerformance({...silentOptions, actor: {}});
assert.deepEqual(Object.keys(game), [
  'prepare', 'play', 'pause', 'resume', 'seek', 'setRate', 'interrupt', 'stop', 'reset', 'present', 'inspect', 'dispose'
]);
assert.ok(Object.isFrozen(game));
await game.prepare();
await game.seek(6000);
game.present();
assert.equal(game.inspect().state, 'ready');
assert.equal(sampled, 0);
await game.dispose();

const silent = bindClockedPerformanceReview({...silentOptions, actor: {}});
await silent.prepare();
await silent.scrub(12000);
assert.equal(silent.inspect().tick, 12000);
silent.present();
assert.equal(silent.inspect().state, 'paused');
assert.equal(sampled, 0.5);
time = 8000;
silent.present();
assert.equal(sampled, 0.5);
await silent.play();
await assert.rejects(silent.scrub(0), /unavailable during playing/);
await silent.dispose();
console.log('PASS: reviewer scrubbing presents a paused pose without starting a clock and preserves existing ready seeks.');

const dependencies = process.argv[2] ?? path.resolve(import.meta.dirname, '../node_modules');
if (!existsSync(path.resolve(dependencies, 'three/build/three.module.js'))) {
  if (process.argv[2] || process.env.BUBO_REQUIRE_PERFORMANCE_REVIEW === '1') {
    throw new Error('The required review fixture needs the selected locked Three.js modules.');
  }
  console.log('NOT RUN: exact Three.js review actor fixture requires the host-locked node_modules directory.');
  process.exit(0);
}
const threeFile = name => pathToFileURL(path.resolve(dependencies, 'three', name)).href;
const THREE = await import(threeFile('build/three.module.js'));
const {GLTFLoader} = await import(threeFile('examples/jsm/loaders/GLTFLoader.js'));
if (!globalThis.ProgressEvent) {
  globalThis.ProgressEvent = class extends Event {
    constructor(type, init) { super(type); Object.assign(this, init); }
  };
}

const {runtime, localAudio} = await makeReviewFixture();
function controlledAudioContext(expectedBytes = localAudio.bytes) {
  const calls = {starts: [], decodes: 0, stopped: 0, disconnected: 0, sourceDisconnected: 0};
  const audioContext = {
    sampleRate: rate, currentTime: 0, state: 'running',
    getOutputTimestamp() { return {contextTime: this.currentTime}; },
    decodeAudioData(raw) {
      calls.decodes++;
      assert.deepEqual(new Uint8Array(raw), expectedBytes);
      return {sampleRate: rate, length: decodedFrames, numberOfChannels: 1};
    },
    createGain() {
      const gain = {...this.destination, gain: {value: 1}, connect(target) { assert.equal(target, this.context.destination); },
        disconnect() { calls.disconnected++; }};
      calls.gain = gain;
      return gain;
    },
    createBufferSource() {
      return {playbackRate: {value: 1}, connect(target) { assert.equal(target, calls.gain); },
        start(when, offset, duration) { calls.starts.push({when, offset, duration, speed: this.playbackRate.value}); },
        stop() { calls.stopped++; }, disconnect() { calls.sourceDisconnected++; }};
    }
  };
  audioContext.destination = {context: audioContext};
  return {audioContext, calls};
}

const cameras = {'close-up': new THREE.PerspectiveCamera(), 'three-quarter': new THREE.PerspectiveCamera(),
  gameplay: new THREE.PerspectiveCamera()};
const {audioContext, calls} = controlledAudioContext();
let rendered, released = 0;
const options = {THREE, GLTFLoader, runtime, cameras, localAudio, audioContext, render(current) { rendered = current; },
  releaseActor(imported) { assert.equal(imported.scene.parent, null); released++; }};

{
  const context = controlledAudioContext();
  const sourceBytes = Uint8Array.from([1, 2, 3]);
  const sourceImage = {};
  let permitted = true, reads = 0, opens = 0, closed = 0, shown;
  const seekOffsets = [];
  const sourcePort = {approval: {schemaVersion: 'bubo-performance-source-preview/v1', purpose: 'local-performance-review',
    packageSha256: runtime.packageSha256, sha256: createHash('sha256').update(sourceBytes).digest('hex'),
    grantSha256: 'e'.repeat(64), mimeType: 'video/webm', bytes: 3, clock: {rate: 1000, length: '3000'},
    anchors: [['0', '100'], ['12000', '1100'], ['24000', '1600']], expiresAt: '2099-01-01T00:00:00Z'},
  assertCurrent(approval) { assert.equal(approval.grantSha256, 'e'.repeat(64)); return permitted; },
  read() { reads++; return sourceBytes; },
  open(contents) {
    opens++;
    assert.deepEqual(contents, sourceBytes);
    return {image: sourceImage, seek(seconds) { seekOffsets.push(seconds); }, publish() {}, dispose() { closed++; }};
  }};
  const sourceOptions = {...options, audioContext: context.audioContext, releaseActor: undefined,
    render(current) { shown = current.sourceView; }};
  const scoped = await openThreePerformanceReview({...sourceOptions, localSource: sourcePort});
  scoped.present();
  await new Promise(setImmediate);
  scoped.present();
  assert.deepEqual(shown, {image: sourceImage, sourceTick: 100, presentedTick: 100, sourceRate: 1000, pending: false});
  await scoped.seek(18000);
  await new Promise(setImmediate);
  scoped.present();
  assert.equal(shown.sourceTick, 1350);
  assert.equal(shown.presentedTick, 1350);
  await scoped.step(-1);
  await new Promise(setImmediate);
  scoped.present();
  assert.ok(shown.sourceTick < 1350);
  const visited = seekOffsets.length;
  scoped.selectPass('audio-only');
  await scoped.seek(12000);
  assert.equal(shown, undefined);
  assert.equal(seekOffsets.length, visited);
  scoped.selectPass('muted-motion');
  await new Promise(setImmediate);
  scoped.present();
  assert.equal(shown.sourceTick, 1100);
  assert.equal(seekOffsets.at(-1), 1.1);
  permitted = false;
  scoped.present();
  assert.equal(shown, undefined);
  assert.equal(closed, 1);
  await scoped.dispose();
  assert.equal(closed, 1);
  await assert.rejects(openThreePerformanceReview({...sourceOptions, localSource: sourcePort}), /no longer authorized/);
  assert.equal(reads, 1);
  permitted = true;
  const unopened = prepareLocalReviewSource(sourcePort, runtime.packageSha256, 24000);
  permitted = false;
  await assert.rejects(unopened, /no longer authorized/);
  assert.equal(reads, 1);
  permitted = true;
  const corrupted = {...sourcePort, read() { return Uint8Array.from([0, 2, 3]); }};
  await assert.rejects(openThreePerformanceReview({...sourceOptions, localSource: corrupted}), /approved bytes/);
  assert.equal(opens, 1);
  const unrelated = {...sourcePort, approval: {...sourcePort.approval, packageSha256: 'a'.repeat(64)}};
  await assert.rejects(openThreePerformanceReview({...sourceOptions, localSource: unrelated}), /identify this candidate/);
  const reversed = {...sourcePort, approval: {...sourcePort.approval, anchors: [['0', '200'], ['24000', '100']]}};
  await assert.rejects(openThreePerformanceReview({...sourceOptions, localSource: reversed}), /monotonically/);
  console.log('PASS: private source read, retimed seeking, frame stepping, muted-source isolation and rights revocation.');

  let completeSeek, decoded, expiryClosed = 0;
  const image = {sample: null};
  const control = {...sourcePort, open() {
    return {image, seek(seconds) {
      decoded = seconds;
      if (seconds === 1.1) return new Promise(resolve => { completeSeek = resolve; });
    }, publish() { image.sample = decoded; }, dispose() { image.sample = null; expiryClosed++; }};
  }};
  const racing = await prepareLocalReviewSource(control, runtime.packageSha256, 24000);
  racing.present(0, true, false);
  await new Promise(setImmediate);
  assert.equal(racing.present(0, true, false).image.sample, 0.1);
  assert.equal(racing.present(12000, true, false).image, null);
  await new Promise(setImmediate);
  assert.equal(decoded, 1.1);
  assert.equal(racing.present(0, true, false).image.sample, 0.1);
  completeSeek();
  await new Promise(setImmediate);
  assert.equal(racing.present(0, true, false).image.sample, 0.1);
  racing.dispose();
  assert.equal(image.sample, null);

  const lowRate = await prepareLocalReviewSource({...sourcePort, approval: {...sourcePort.approval,
    clock: {rate: 1, length: '2'}, anchors: [['0', '0'], ['2', '2']]}}, runtime.packageSha256, 2);
  lowRate.present(0, true, true);
  await new Promise(setImmediate);
  assert.notEqual(lowRate.present(0, true, true).image, null);
  assert.equal(lowRate.present(1, true, true).image, null);
  lowRate.dispose();

  const expiry = {...control, approval: {...control.approval, expiresAt: new Date(Date.now() + 800).toISOString()}};
  const expiring = await prepareLocalReviewSource(expiry, runtime.packageSha256, 24000);
  const expired = expiryClosed + 1;
  await new Promise(resolve => setTimeout(resolve, 900));
  assert.equal(expiryClosed, expired);
  assert.equal(expiring.present(0, true, false), null);

  let lateOpen, retiredLate = 0;
  const sourceLifetime = new AbortController();
  const late = prepareLocalReviewSource({...sourcePort, open() {
    return new Promise(resolve => { lateOpen = resolve; });
  }}, runtime.packageSha256, 24000, sourceLifetime.signal);
  while (!lateOpen) await new Promise(setImmediate);
  sourceLifetime.abort(new Error('Review closed'));
  await assert.rejects(late, /Review closed/);
  lateOpen({dispose() { retiredLate++; }});
  await new Promise(setImmediate);
  assert.equal(retiredLate, 1);
  console.log('PASS: pending decoded source frames never replace a paused prior image, and expiry and abort retire sources.');
}
const preview = await openThreePerformanceReview({...options, diagnostics: {packageSha256: runtime.packageSha256,
  notes: [{kind: 'lip-closure', tick: '12000', endTick: '12300', label: 'Synthetic closure window'}]}});
const scene = new THREE.Scene();
scene.add(preview.actor);
assert.equal(calls.decodes, 1);
assert.equal(calls.starts.length, 0);
assert.equal(preview.inspect().state, 'paused');
assert.equal(preview.inspect().tick, 0);
const face = preview.actor.getObjectByName('Face').children;
const near = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-6, `${actual} differs from ${expected}`);
near(face[0].morphTargetInfluences[0], initialWink);
near(face[1].morphTargetInfluences[0], initialWink);
near(preview.actor.getObjectByName('Body').position.x, initialBodyX);
assert.deepEqual(preview.inspect().audio, {assetId: approvedAudio.assetId, sha256: localAudio.approval.sha256, start: 120, end: 24120});
assert.equal(preview.inspect().engineBuildSha256, runtime.buildSha256);
assert.equal(preview.inspect().packageSha256, runtime.packageSha256);
assert.deepEqual(preview.diagnostics(), [{kind: 'lip-closure', tick: 12000, endTick: 12300, label: 'Synthetic closure window'}]);
assert.equal(preview.present().view, 'gameplay');
assert.equal(rendered.camera, cameras.gameplay);
preview.selectView('close-up');
assert.equal(rendered.camera, cameras['close-up']);
preview.selectView('three-quarter');
assert.equal(rendered.camera, cameras['three-quarter']);
assert.equal((await preview.step(1)).tick, 801);
assert.equal((await preview.step(1)).tick, 1602);
assert.equal((await preview.step(-1)).tick, 801);
assert.equal((await preview.seek('12000')).tick, 12000);
near(face[0].morphTargetInfluences[0], 0.9);
near(face[1].morphTargetInfluences[0], 0.9);
face.forEach(mesh => near(mesh.morphTargetInfluences[1], 0.3));
near(preview.actor.getObjectByName('Body').position.x, 0.2);
assert.equal(calls.starts.length, 0);
await preview.setSpeed(0.5);
preview.selectPass('muted-motion');
await preview.play();
face.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.9));
near(preview.actor.getObjectByName('Body').position.x, 0.2);
assert.equal(calls.gain.gain.value, 0);
assert.equal(calls.starts[0].speed, 0.5);
near(calls.starts[0].offset, (120 + 12000) / rate);
audioContext.currentTime = calls.starts[0].when + .25 + 1e-8;
assert.equal(preview.present().tick, 15000);
preview.selectPass('audio-only');
assert.equal(rendered.actor.visible, false);
assert.equal(calls.gain.gain.value, 1);
preview.selectPass('picture-and-audio');
assert.equal(rendered.actor.visible, true);
await preview.pause();
assert.equal(preview.inspect().state, 'paused');
assert.equal(preview.inspect().tick, 15000);
const pose = () => [...face.map(mesh => mesh.morphTargetInfluences[0]), preview.actor.getObjectByName('Body').position.x];
const frozenPose = pose();
audioContext.currentTime += 5;
assert.equal(preview.present().tick, 15000);
assert.deepEqual(pose(), frozenPose);
assert.equal(calls.starts.length, 1);

await preview.setSpeed(1);
assert.equal((await preview.play()).tick, 15000);
pose().forEach((value, index) => near(value, [0.7825, 0.7825, 0.18][index]));
assert.equal(calls.starts.length, 2);
const resumed = calls.starts[1];
assert.equal(resumed.speed, 1);
assert.equal(resumed.offset, 0.630);
assert.equal(resumed.duration, 0.375);
assert.equal(Math.round((resumed.offset + resumed.duration) * rate), 24120);
audioContext.currentTime = resumed.when + resumed.duration + 1e-8;
const finished = preview.present();
assert.equal(finished.state, 'ended');
assert.equal(finished.audio.start + finished.tick, 24120);
const expectedFinal = [finalWink, finalWink, finalBodyX];
pose().forEach((value, index) => near(value, expectedFinal[index]));
await new Promise(setImmediate);
assert.equal(preview.present().state, 'ended');
pose().forEach((value, index) => near(value, expectedFinal[index]));
const slower = await preview.setSpeed(0.5);
assert.equal(slower.state, 'ended');
assert.equal(slower.tick, finished.tick);
assert.equal(slower.speed, 0.5);
pose().forEach((value, index) => near(value, expectedFinal[index]));
assert.equal(calls.starts.length, 2);
const pendingReplay = await preview.play();
assert.equal(pendingReplay.state, 'playing');
assert.equal(pendingReplay.tick, 0);
pose().forEach((value, index) => near(value, [initialWink, initialWink, initialBodyX][index]));
preview.selectPass('audio-only');
const audioOnly = calls.starts.at(-1);
assert.equal(audioOnly.speed, 0.5);
audioContext.currentTime = audioOnly.when + audioOnly.duration / audioOnly.speed + 1e-8;
assert.equal(preview.present().state, 'ended');
assert.equal(rendered.actor.visible, false);
await new Promise(setImmediate);
assert.equal(preview.selectPass('picture-and-audio').state, 'ended');
assert.equal(rendered.actor.visible, true);
pose().forEach((value, index) => near(value, expectedFinal[index]));
console.log('PASS: facial and body pose freeze during pause. Normal playback resumes at 0.630 s for 0.375 s and ends at source sample 24120.');
const disposed = preview.dispose();
assert.strictEqual(preview.dispose(), disposed);
await disposed;
assert.equal(released, 1);
assert.equal(scene.children.length, 0);
assert.equal(calls.disconnected, 1);
assert.deepEqual(preview.diagnostics(), []);
assert.throws(() => preview.present(), /closed/);

const badAudio = {...localAudio, bytes: new Uint8Array(localAudio.bytes)};
badAudio.bytes[44] ^= 1;
class UnopenedLoader {
  constructor() { assert.fail('An inadmissible preview reached the loader.'); }
}
const unreadRuntime = {...runtime, read() { assert.fail('An invalid approved WAV reached package I/O.'); }};
const rejectedAudio = controlledAudioContext();
await assert.rejects(openThreePerformanceReview({...options, ...rejectedAudio, localAudio: badAudio,
  runtime: unreadRuntime, GLTFLoader: UnopenedLoader}), /differ from the approved take/);
assert.equal(rejectedAudio.calls.decodes, 0);
const exactLocalBytes = bytes => ({approval: {...localAudio.approval,
  sha256: createHash('sha256').update(bytes).digest('hex')}, bytes});
function revisedWave(bytes, edit) {
  const changed = new Uint8Array(bytes);
  edit(new DataView(changed.buffer));
  return changed;
}
function waveChunk(tag, payload) {
  const bytes = new Uint8Array(8 + payload.length + (payload.length & 1));
  bytes.set(new TextEncoder().encode(tag));
  new DataView(bytes.buffer).setUint32(4, payload.length, true);
  bytes.set(payload, 8);
  return bytes;
}
function appendWaveChunk(bytes, tag, payload) {
  const chunk = waveChunk(tag, payload);
  const changed = new Uint8Array(bytes.length + chunk.length);
  changed.set(bytes);
  changed.set(chunk, bytes.length);
  new DataView(changed.buffer).setUint32(4, changed.length - 8, true);
  return changed;
}
function waveInfo(...children) {
  const bytes = new Uint8Array(4 + children.reduce((size, child) => size + child.length, 0));
  bytes.set(new TextEncoder().encode('INFO'));
  let offset = 4;
  for (const child of children) {
    bytes.set(child, offset);
    offset += child.length;
  }
  return bytes;
}
function withoutWaveFact(bytes, factOffset) {
  const changed = new Uint8Array(bytes.length - 12);
  changed.set(bytes.subarray(0, factOffset));
  changed.set(bytes.subarray(factOffset + 12), factOffset);
  new DataView(changed.buffer).setUint32(4, changed.length - 8, true);
  return changed;
}
const au = new Uint8Array(24 + decodedFrames * 2);
const auHeader = new DataView(au.buffer);
[0x2e736e64, 24, decodedFrames * 2, 3, rate, 1].forEach((value, index) => auHeader.setUint32(index * 4, value));
const pcmWave = localAudio.bytes;
const voicedFloat = fixtureWave(decodedFrames, {float: true});
const compactFloat = fixtureWave(decodedFrames, {float: true, extendedFloat: false});
const infoName = waveChunk('INAM', new Uint8Array([65, 66, 0]));
const shortInfo = waveChunk('INAM', new Uint8Array(4)).subarray(0, 8);
const nestedAudio = waveChunk('LIST', new TextEncoder().encode('wavl'));
const incorrectListPadding = revisedWave(infoName, view => view.setUint8(view.byteLength - 1, 0x7f));
const incorrectRootPadding = revisedWave(appendWaveChunk(pcmWave, 'JUNK', new Uint8Array(3)),
  view => view.setUint8(view.byteLength - 1, 0x7f));
for (const [bytes, error] of [
  [fixtureWave(decodedFrames * 2, {sampleRate: rate * 2}), /native sample rate/],
  [fixtureWave(decodedFrames + 1), /native frame count/],
  [au, /RIFF\/WAVE/],
  [new Uint8Array([1]), /RIFF\/WAVE/],
  [withoutWaveFact(voicedFloat, 38), /float WAV needs a fact/],
  [withoutWaveFact(compactFloat, 36), /float WAV needs a fact/],
  [revisedWave(voicedFloat, view => view.setUint16(36, 1, true)), /RIFF\/WAVE/],
  [revisedWave(voicedFloat, view => view.setUint32(46, decodedFrames - 1, true)), /fact frame count/],
  [appendWaveChunk(voicedFloat, 'fact', voicedFloat.subarray(46, 50)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'fact', new Uint8Array(2)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', new Uint8Array(0)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', new Uint8Array(2)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', new TextEncoder().encode('wavl')), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(shortInfo)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(infoName.subarray(0, 7))), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(infoName.subarray(0, -1))), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(incorrectListPadding)), /RIFF\/WAVE/],
  [incorrectRootPadding, /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(nestedAudio)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'LIST', waveInfo(...Array(64).fill(infoName))), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'fmt ', pcmWave.subarray(20, 36)), /RIFF\/WAVE/],
  [appendWaveChunk(pcmWave, 'data', pcmWave.subarray(44)), /RIFF\/WAVE/],
  [revisedWave(pcmWave, view => view.setUint16(32, 1, true)), /RIFF\/WAVE/],
  [revisedWave(pcmWave, view => view.setUint32(40, decodedFrames * 2 - 1, true)), /RIFF\/WAVE/]
]) {
  const invalidWave = controlledAudioContext(bytes);
  await assert.rejects(openThreePerformanceReview({...options, audioContext: invalidWave.audioContext,
    localAudio: exactLocalBytes(bytes), runtime: unreadRuntime, GLTFLoader: UnopenedLoader}), error);
  assert.equal(invalidWave.calls.decodes, 0, 'An invalid approved source cannot reach the browser decoder.');
}
const floatWithInfo = appendWaveChunk(voicedFloat, 'LIST', waveInfo(infoName));
for (const bytes of [compactFloat, floatWithInfo]) {
  const floatDecode = controlledAudioContext(bytes);
  const floatPreview = await openThreePerformanceReview({...options, audioContext: floatDecode.audioContext,
    localAudio: exactLocalBytes(bytes)});
  assert.equal(floatDecode.calls.decodes, 1);
  await floatPreview.dispose();
}
const wrongChannels = controlledAudioContext();
const decodeMono = wrongChannels.audioContext.decodeAudioData;
wrongChannels.audioContext.decodeAudioData = raw => ({...decodeMono(raw), numberOfChannels: 2});
await assert.rejects(openThreePerformanceReview({...options, audioContext: wrongChannels.audioContext}), /WAV channels/);
assert.equal(wrongChannels.calls.decodes, 1);
assert.equal(wrongChannels.calls.gain, undefined);
console.log('PASS: PCM and IEEE float WAV clock and chunk inventory are verified before decoding; a decoded-channel mismatch never allocates gain.');
await assert.rejects(openThreePerformanceReview({...options, localAudio: undefined}), /approved local audio bytes/);
await assert.rejects(openThreePerformanceReview({...options, runtime: {...runtime, packageSha256: 'c'.repeat(64)}}), /artifact digest/);
await assert.rejects(openThreePerformanceReview({...options, diagnostics: {packageSha256: 'c'.repeat(64), notes: []}}), /exact package/);
await assert.rejects(openThreePerformanceReview({...options, cameras: {...cameras, gameplay: cameras['close-up']}}), /distinct/);
const outsidePicture = 'blob:https://review.example/98ec9bbf-818d-49bb-9417-84b1cee60d0b';
for (const [field, value] of [
  ['sha256', [localAudio.approval.sha256]], ['sha256', localAudio.approval.sha256 + '\n'],
  ['assetId', [approvedAudio.assetId]], ['assetId', approvedAudio.assetId + '\n'],
  ['playableStart', [approvedAudio.playableStart]], ['playableStart', '0120'],
  ['playableEnd', approvedAudio.playableStart], ['sampleRate', String(rate)],
  ['decodedFrames', String(decodedFrames)], ['decodedFrames', Number(approvedAudio.playableEnd) - 1]
]) {
  const candidate = {...localAudio, approval: {...localAudio.approval, [field]: value}};
  await assert.rejects(openThreePerformanceReview({...options, GLTFLoader: UnopenedLoader, localAudio: candidate,
    runtime: {...runtime, read() { assert.fail('Malformed audio approval reached package I/O.'); }}}), /approved local audio bytes/);
}
console.log('PASS: malformed local audio approval fields are rejected before package reads or loader construction.');
for (const editDocument of [
  gltf => { gltf.buffers[0].uri = outsidePicture; },
  gltf => { gltf.images = [{uri: outsidePicture}]; }
]) {
  const external = await makeReviewFixture({editDocument});
  await assert.rejects(openThreePerformanceReview({...options, ...external, GLTFLoader: UnopenedLoader}), /GLB refers to external/);
}
console.log('PASS: exact sealed packages with authored blob references in buffers or images are rejected without constructing GLTFLoader.');
const conflict = await makeReviewFixture({editDocument(gltf) {
  const [faceClip, bodyClip] = gltf.animations;
  bodyClip.channels = faceClip.channels;
  bodyClip.samplers = faceClip.samplers;
}});
const conflictAudio = controlledAudioContext();
const conflictScene = new THREE.Scene();
class ConflictLoader extends GLTFLoader {
  async parseAsync(...args) {
    const imported = await super.parseAsync(...args);
    conflictScene.add(imported.scene);
    return imported;
  }
}
let conflictReleases = 0;
await assert.rejects(openThreePerformanceReview({...options, ...conflict, GLTFLoader: ConflictLoader,
  audioContext: conflictAudio.audioContext, render() { assert.fail('The conflicting candidate rendered.'); },
  releaseActor({scene: actor}) { assert.equal(actor.parent, null); conflictReleases++; }}), /body clip conflicts/);
assert.equal(conflictScene.children.length, 0);
assert.equal(conflictReleases, 1);
assert.equal(conflictAudio.calls.disconnected, 1);
assert.equal(conflictAudio.calls.starts.length, 0);
console.log('PASS: the unowned morph is preserved and a conflicting body clip is retired before rendering or starting audio.');
for (const [field, value] of [
  ['buildSha256', [runtime.buildSha256]], ['buildSha256', runtime.buildSha256 + '\n'],
  ['packageSha256', [runtime.packageSha256]]
]) {
  await assert.rejects(openThreePerformanceReview({...options, runtime: {...runtime, [field]: value, read() {
    assert.fail('Invalid preview identity started reading the package.');
  }}}), /selected Three\.js build/);
}
const silentRuntime = await makeReviewFixture({voiced: false});
const silentPreview = await openThreePerformanceReview({...options, runtime: silentRuntime.runtime, localAudio: undefined,
  audioContext: undefined, releaseActor: undefined});
assert.throws(() => silentPreview.selectPass('audio-only'), /unavailable/);
await silentPreview.dispose();
for (const reviewFrameRate of [null, 60, {numerator: 60, denominator: 1}]) {
  const gridFixture = await makeReviewFixture({voiced: false, reviewRate: 22050, reviewFrameRate});
  const grid = await openThreePerformanceReview({...options, runtime: gridFixture.runtime, localAudio: undefined,
    audioContext: undefined, releaseActor: undefined});
  await grid.seek(4042);
  assert.equal((await grid.step(1)).tick, 4043);
  assert.equal((await grid.step(1)).tick, 4410);
  await grid.seek(4044);
  assert.equal((await grid.step(-1)).tick, 4043);
  assert.equal((await grid.step(-1)).tick, 3675);
  await grid.dispose();
}
console.log('PASS: default, integral and rational 60 Hz grids round half samples identically in both directions.');
console.log('PASS: actual Three.js review GLB, selected camera identity, fractional scrubbing, preserved body track, exact local-audio digest and review passes (controlled audio clock).');


function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return {promise, resolve};
}

const nextTurn = () => new Promise(setImmediate);

const seekingAudio = controlledAudioContext();
const seeking = await openThreePerformanceReview({...options, audioContext: seekingAudio.audioContext, releaseActor: undefined});
const seekingFace = seeking.actor.getObjectByName('Face').children;
const seekingBody = seeking.actor.getObjectByName('Body');
function verifyReplacement(index, position, speed) {
  const call = seekingAudio.calls.starts[index];
  assert.equal(seekingAudio.calls.starts.length, index + 1);
  assert.equal(seekingAudio.calls.stopped, index);
  assert.equal(seekingAudio.calls.sourceDisconnected, index);
  assert.equal(call.speed, speed);
  near(call.offset, (120 + position) / rate);
  near(call.duration, (24000 - position) / rate);
  return call;
}

await seeking.play();
const initialSource = verifyReplacement(0, 0, 1);
seekingAudio.audioContext.currentTime = initialSource.when + 6000 / rate + 1e-8;
assert.equal(seeking.present().tick, 6000);
const playingSeek = await seeking.seek(12000);
assert.equal(playingSeek.state, 'playing');
assert.equal(playingSeek.tick, 12000);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.9));
near(seekingBody.position.x, 0.2);
const afterSeek = verifyReplacement(1, 12000, 1);
seekingAudio.audioContext.currentTime = afterSeek.when + 1e-8;
assert.equal(seeking.present().tick, 12000);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.9));

seekingAudio.audioContext.currentTime = afterSeek.when + 3000 / rate + 1e-8;
const slowed = await seeking.setSpeed(0.5);
assert.equal(slowed.state, 'playing');
assert.equal(slowed.tick, 15000);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.7825));
near(seekingBody.position.x, 0.18);
const afterSlowing = verifyReplacement(2, 15000, 0.5);
seekingAudio.audioContext.currentTime = afterSlowing.when + 6000 / rate + 1e-8;
assert.equal(seeking.present().tick, 18000);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.665));
near(seekingBody.position.x, 0.16);

const spedUp = await seeking.setSpeed(1);
assert.equal(spedUp.state, 'playing');
assert.equal(spedUp.tick, 18000);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.665));
near(seekingBody.position.x, 0.16);
const afterSpeeding = verifyReplacement(3, 18000, 1);
seekingAudio.audioContext.currentTime = afterSpeeding.when + afterSpeeding.duration + 1e-8;
const seekingEnd = seeking.present();
assert.equal(seekingEnd.state, 'ended');
assert.equal(seekingEnd.audio.start + seekingEnd.tick, 24120);
seekingFace.forEach(mesh => near(mesh.morphTargetInfluences[0], finalWink));
near(seekingBody.position.x, finalBodyX);
await nextTurn();
assert.equal(seekingAudio.calls.stopped, 4);
assert.equal(seekingAudio.calls.sourceDisconnected, 4);
await seeking.dispose();
assert.equal(seekingAudio.calls.disconnected, 1);
console.log('PASS: active seek and both speed transitions replace the exact audio interval, preserve the cursor and synchronize both poses through the endpoint.');

for (const firstCommand of ['setSpeed', 'pause', 'step', 'seek', 'midDispatchSpeed', 'dispose']) {
  const active = controlledAudioContext();
  const activeScene = new THREE.Scene();
  let activeRenders = 0, activeReleases = 0;
  const playing = await openThreePerformanceReview({...options, audioContext: active.audioContext,
    render() { activeRenders++; }, releaseActor({scene: actor}) {
      assert.equal(actor.parent, null);
      activeReleases++;
    }});
  activeScene.add(playing.actor);
  await playing.play();
  const start = active.calls.starts[0].when;
  active.audioContext.currentTime = start + 6000 / rate + 1e-8;
  const before = playing.present();
  assert.equal(before.state, 'playing');
  assert.equal(before.tick, 6000);
  const activeFace = playing.actor.getObjectByName('Face').children;
  activeFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.775));
  let expectedStarts = 1;
  if (firstCommand !== 'dispose') {
    if (firstCommand === 'midDispatchSpeed') {
      const readTime = active.audioContext.getOutputTimestamp;
      active.audioContext.getOutputTimestamp = function () {
        this.getOutputTimestamp = readTime;
        queueMicrotask(() => { this.state = 'suspended'; });
        return readTime.call(this);
      };
    } else active.audioContext.state = 'suspended';
    const command = {setSpeed: () => playing.setSpeed(0.5), pause: () => playing.pause(),
      step: () => playing.step(1), seek: () => playing.seek(9000), midDispatchSpeed: () => playing.setSpeed(0.5)}[firstCommand];
    const lost = await command();
    assert.equal(lost.state, 'ended');
    assert.equal(lost.tick, before.tick);
    activeFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.1));
    near(playing.actor.getObjectByName('Body').position.x, 0.275);
    const slowerAfterLoss = await playing.setSpeed(0.5);
    assert.equal(slowerAfterLoss.state, 'ended');
    assert.equal(slowerAfterLoss.tick, lost.tick);
    assert.equal(slowerAfterLoss.speed, 0.5);
    activeFace.forEach(mesh => near(mesh.morphTargetInfluences[0], 0.1));
    near(playing.actor.getObjectByName('Body').position.x, 0.275);
    await nextTurn();
    assert.equal(active.calls.stopped, 1);
    assert.equal(active.calls.sourceDisconnected, 1);
    assert.equal(active.calls.starts.length, 1);
    const sought = await playing.seek(9000);
    assert.equal(sought.state, 'paused');
    assert.equal(sought.tick, 9000);
    active.audioContext.state = 'running';
    await playing.play();
    assert.equal(active.calls.starts.at(-1).speed, 0.5);
    near(active.calls.starts.at(-1).offset, (120 + 9000) / rate);
    expectedStarts++;
  }
  const lastRender = activeRenders;
  await playing.dispose();
  active.audioContext.currentTime++;
  await nextTurn();
  assert.equal(active.calls.starts.length, expectedStarts);
  assert.equal(active.calls.stopped, expectedStarts);
  assert.equal(active.calls.sourceDisconnected, expectedStarts);
  assert.equal(active.calls.disconnected, 1);
  assert.equal(activeReleases, 1);
  assert.equal(activeScene.children.length, 0);
  assert.throws(() => playing.present(), /closed/);
  assert.equal(activeRenders, lastRender);
}
console.log('PASS: speed, pause, step and seek each detect audio loss before dispatch and preserve the cursor and released face. Active disposal retires the source and actor without rendering.');

let cancelledRenders = 0;
const discardRender = () => { cancelledRenders++; };
const differentTake = await makeReviewFixture({silent: true});
assert.equal(differentTake.runtime.packageSha256, runtime.packageSha256);
assert.notEqual(differentTake.localAudio.approval.sha256, localAudio.approval.sha256);

const readGate = deferred();
const mutableAudio = {approval: {...localAudio.approval}, bytes: new Uint8Array(localAudio.bytes)};
const originalNote = {kind: 'lip-closure', tick: '12000', endTick: '12300', label: 'Closure for the original preview'};
const mutableDiagnostics = {packageSha256: runtime.packageSha256, notes: [originalNote]};
const audioSnapshot = controlledAudioContext();
const pinning = openThreePerformanceReview({...options, localAudio: mutableAudio, audioContext: audioSnapshot.audioContext,
  diagnostics: mutableDiagnostics,
  runtime: {...runtime, async read(name, limits) {
    await readGate.promise;
    return runtime.read(name, limits);
  }}});
Object.assign(mutableAudio.approval, differentTake.localAudio.approval);
mutableAudio.bytes.set(differentTake.localAudio.bytes);
originalNote.label = 'Changed label for a later preview';
mutableDiagnostics.notes.splice(0, 1, {kind: 'cue', tick: '2400', label: 'Cue for a later preview'});
readGate.resolve();
const pinnedPreview = await pinning;
assert.equal(pinnedPreview.inspect().audio.sha256, localAudio.approval.sha256);
assert.deepEqual(pinnedPreview.diagnostics(), [
  {kind: 'lip-closure', tick: 12000, endTick: 12300, label: 'Closure for the original preview'}
]);
assert.equal(audioSnapshot.calls.decodes, 1);
await pinnedPreview.dispose();
await assert.rejects(openThreePerformanceReview({...options, diagnostics: {packageSha256: runtime.packageSha256,
  notes: [{kind: 'cue', tick: '24001', label: 'Beyond the loaded playback interval'}]}}), /Diagnostic tick/);

const importStarted = deferred(), importGate = deferred(), lateRelease = deferred();
const importScene = new THREE.Scene();
class DelayedLoader extends GLTFLoader {
  async parseAsync(...args) {
    const result = await super.parseAsync(...args);
    importScene.add(result.scene);
    importStarted.resolve(result);
    await importGate.promise;
    return result;
  }
}
const loaderAbort = new AbortController();
let loaderReleases = 0;
const loaderAudio = controlledAudioContext();
const loading = openThreePerformanceReview({...options, GLTFLoader: DelayedLoader, signal: loaderAbort.signal,
  audioContext: loaderAudio.audioContext, render: discardRender, releaseActor(acquired) {
    assert.equal(acquired.scene.parent, null);
    loaderReleases++;
    lateRelease.resolve(acquired);
  }}).catch(error => error);
const pendingActor = await importStarted.promise;
const loaderReason = new Error('Cancelled while the actor loader was pending.');
loaderAbort.abort(loaderReason);
assert.strictEqual(await Promise.race([loading, nextTurn()]), loaderReason);
assert.equal(loaderReleases, 0);
assert.strictEqual(pendingActor.scene.parent, importScene);
importGate.resolve();
assert.strictEqual(await Promise.race([lateRelease.promise, nextTurn()]), pendingActor);
assert.equal(importScene.children.length, 0);
assert.equal(loaderReleases, 1);
assert.equal(loaderAudio.calls.decodes, 0);

const decodeStarted = deferred(), decodeGate = deferred();
const decodeContext = controlledAudioContext();
const originalDecode = decodeContext.audioContext.decodeAudioData;
decodeContext.audioContext.decodeAudioData = raw => {
  decodeStarted.resolve(originalDecode(raw));
  return decodeGate.promise;
};
const decodeScene = new THREE.Scene();
class AttachedLoader extends GLTFLoader {
  async parseAsync(...args) {
    const result = await super.parseAsync(...args);
    decodeScene.add(result.scene);
    return result;
  }
}
const decodeAbort = new AbortController();
let decodeReleases = 0;
const decoding = openThreePerformanceReview({...options, GLTFLoader: AttachedLoader, signal: decodeAbort.signal,
  audioContext: decodeContext.audioContext, render: discardRender, releaseActor(acquired) {
    assert.equal(acquired.scene.parent, null);
    decodeReleases++;
  }}).catch(error => error);
const decoded = await decodeStarted.promise;
assert.equal(decodeScene.children.length, 1);
const decodeReason = new Error('Cancelled while audio decoding was pending.');
decodeAbort.abort(decodeReason);
assert.strictEqual(await Promise.race([decoding, nextTurn()]), decodeReason);
assert.equal(decodeScene.children.length, 0);
assert.equal(decodeReleases, 1);
decodeGate.resolve(decoded);
await nextTurn();
assert.equal(decodeReleases, 1);
assert.equal(decodeContext.calls.gain, undefined);
assert.equal(decodeContext.calls.starts.length, 0);
assert.equal(cancelledRenders, 0);
const cleanupStarted = deferred(), cleanupGate = deferred(), cleanupFinished = deferred();
const cleanupAbort = new AbortController();
const invalidDialogue = controlledAudioContext();
const cleanupDecode = invalidDialogue.audioContext.decodeAudioData;
invalidDialogue.audioContext.decodeAudioData = raw => ({...cleanupDecode(raw), numberOfChannels: 2});
let failedReleases = 0;
const failedOpening = openThreePerformanceReview({...options, audioContext: invalidDialogue.audioContext,
  signal: cleanupAbort.signal, render: discardRender, async releaseActor(acquired) {
    assert.equal(acquired.scene.parent, null);
    failedReleases++;
    cleanupStarted.resolve();
    await cleanupGate.promise;
    cleanupFinished.resolve(true);
  }}).catch(error => error);
await cleanupStarted.promise;
const cleanupReason = new Error('Cancelled after invalid dialogue while actor cleanup was pending.');
cleanupAbort.abort(cleanupReason);
assert.strictEqual(await Promise.race([failedOpening, nextTurn()]), cleanupReason);
assert.equal(failedReleases, 1);
assert.equal(invalidDialogue.calls.decodes, 1);
cleanupGate.resolve();
assert.equal(await Promise.race([cleanupFinished.promise, nextTurn()]), true);
assert.equal(failedReleases, 1);
assert.equal(cancelledRenders, 0);
console.log('PASS: review pins exact audio and annotations, samples face and body at tick zero, and cancels deferred loading, decoding and failed-open cleanup.');
