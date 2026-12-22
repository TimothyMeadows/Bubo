import {fixtureGlb} from './performance-engine-fixture.mjs';

export const rate = 24000;
export const length = 24000;
export const decodedFrames = 24360;
export const initialWink = 0.65;
export const initialBodyX = 0.35;
export const finalWink = 0.43;
export const finalBodyX = 0.12;
export const approvedAudio = {assetId: 'local-review-line', playableStart: '120', playableEnd: '24120'};
const clock = {rate, length: String(length)};
const fingerprint = 'a'.repeat(64);
const channels = [0, 1].map(primitive => ({
  id: 'left-wink', kind: 'shapeKeyWeight', node: 0, primitive, targetIndex: 0, name: 'wink.L',
  neutral: 0.1, min: 0, max: 1
}));
const bindings = {schemaVersion: 'bubo-performance-blender-bindings/v1', clip: 'PerformanceFace', bodyClip: 'BodyIdle',
  clock, rigFingerprint: fingerprint, channels, frameRate: {numerator: 30000, denominator: 1001}};
const encoded = value => new TextEncoder().encode(JSON.stringify(value));

async function digest(bytes) {
  const hash = new Uint8Array(await globalThis.crypto.subtle.digest('SHA-256', bytes));
  return Array.from(hash, value => value.toString(16).padStart(2, '0')).join('');
}

export function fixtureWave(frames, {silent = false, sampleRate = rate, float = false, extendedFloat = true} = {}) {
  const alignment = float ? 4 : 2;
  const formatLength = float && extendedFloat ? 18 : 16;
  const factOffset = 20 + formatLength;
  const header = factOffset + (float ? 12 : 0) + 8;
  const bytes = new Uint8Array(header + frames * alignment);
  const data = new DataView(bytes.buffer);
  const string = (text, offset) => bytes.set(new TextEncoder().encode(text), offset);
  string('RIFF', 0);
  data.setUint32(4, bytes.length - 8, true);
  string('WAVEfmt ', 8);
  data.setUint32(16, formatLength, true);
  data.setUint16(20, float ? 3 : 1, true);
  data.setUint16(22, 1, true);
  data.setUint32(24, sampleRate, true);
  data.setUint32(28, sampleRate * alignment, true);
  data.setUint16(32, alignment, true);
  data.setUint16(34, alignment * 8, true);
  if (float) {
    string('fact', factOffset);
    data.setUint32(factOffset + 4, 4, true);
    data.setUint32(factOffset + 8, frames, true);
  }
  string('data', header - 8);
  data.setUint32(header - 4, frames * alignment, true);
  if (!silent) for (let index = 0; index < frames; index++) {
    const value = index % 24 < 12 ? 200 : -200;
    if (float) data.setFloat32(header + index * alignment, value / 32768, true);
    else data.setInt16(header + index * alignment, value, true);
  }
  return bytes;
}

export async function makeReviewFixture({voiced = true, silent = false, float = false, extendedFloat = true, editDocument,
  reviewRate = rate, reviewFrameRate = bindings.frameRate} = {}) {
  const glb = fixtureGlb({unlit: true, initialWink, initialBodyX, finalWink, finalBodyX, editDocument});
  const reviewClock = {rate: reviewRate, length: String(reviewRate)};
  const reviewBindings = {...bindings, clock: reviewClock, frameRate: reviewFrameRate ?? undefined};
  const files = {'performance.glb': new Uint8Array(glb), 'bindings.json': encoded(reviewBindings)};
  const identity = async name => ({path: name, bytes: files[name].length, sha256: await digest(files[name])});
  files['package.json'] = encoded({schemaVersion: 'hephaera-performance-package/v1', clip: bindings.clip, clock: reviewClock,
    rigFingerprint: fingerprint, channels, glb: await identity('performance.glb'), bindings: await identity('bindings.json'),
    ...(voiced ? {audio: approvedAudio} : {})});
  const runtime = {engine: 'THREEJS', buildSha256: 'b'.repeat(64), inventory: Object.keys(files),
    packageSha256: await digest(files['package.json']), read(name, {maxBytes, signal}) {
      signal?.throwIfAborted();
      if (!Object.hasOwn(files, name) || files[name].length > maxBytes) throw new Error('Unknown or oversized fixture artifact.');
      return files[name];
    }};
  const bytes = voiced ? fixtureWave(decodedFrames, {silent, float, extendedFloat}) : null;
  const localAudio = voiced ? {approval: {...approvedAudio, sha256: await digest(bytes), sampleRate: rate, decodedFrames}, bytes} : null;
  return {runtime, localAudio};
}
