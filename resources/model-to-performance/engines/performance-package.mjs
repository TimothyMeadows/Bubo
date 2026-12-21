import {playableAudio, playbackBounds} from './performance-clock.mjs';

const hash = /^[a-f0-9]{64}$/;
const files = ['bindings.json', 'package.json', 'performance.glb'];
const packageLimit = 1048576;
const modelLimit = 128 * 1048576;
const utf8 = new TextDecoder('utf-8', {fatal: true});

function ensure(condition, message) {
  if (!condition) throw new Error(message);
}

function same(left, right) {
  if (left === right) return true;
  if (!left || !right || typeof left !== 'object' || typeof right !== 'object'
      || Array.isArray(left) !== Array.isArray(right)) return false;
  const leftKeys = Object.keys(left), rightKeys = Object.keys(right);
  return leftKeys.length === rightKeys.length
    && leftKeys.every(key => Object.hasOwn(right, key) && same(left[key], right[key]));
}

function glbIsSelfContained(bytes) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  ensure(bytes.length >= 28 && view.getUint32(0, true) === 0x46546c67 && view.getUint32(4, true) === 2
    && view.getUint32(8, true) === bytes.length, 'The sealed model must be a glTF 2.0 binary.');
  const length = view.getUint32(12, true);
  ensure(length <= 16 * packageLimit && length % 4 === 0 && 28 + length <= bytes.length
    && view.getUint32(16, true) === 0x4e4f534a && view.getUint32(24 + length, true) === 0x004e4942
    && view.getUint32(20 + length, true) === bytes.length - 28 - length,
    'The sealed GLB has an invalid JSON or binary allocation.');
  const gltf = JSON.parse(utf8.decode(bytes.subarray(20, 20 + length)));
  for (const entry of [...(gltf.buffers ?? []), ...(gltf.images ?? [])]) {
    ensure(entry.uri === undefined || (typeof entry.uri === 'string' && entry.uri.startsWith('data:')),
      'The sealed GLB refers to external resources.');
  }
}

/**
 * Read the exact bytes approved for the selected performance. The project owns
 * the bounded asset read and inventory ports, and the trusted package digest
 * comes from its admission/build receipt.
 */
export async function readPerformancePackage({inventory, read, packageSha256, signal}) {
  ensure(Array.isArray(inventory) && inventory.length === files.length
    && [...inventory].sort().every((file, index) => file === files[index])
    && typeof read === 'function' && hash.test(packageSha256 ?? ''), 'An exact verified runtime inventory is required.');
  async function load(name, digest, maximum, size) {
    signal?.throwIfAborted();
    const raw = await read(name, {maxBytes: size ?? maximum, signal});
    signal?.throwIfAborted();
    ensure(raw instanceof Uint8Array && raw.byteLength > 0 && raw.byteLength <= maximum
      && (size === undefined || raw.byteLength === size), 'The sealed performance artifact length changed.');
    const bytes = new Uint8Array(raw);
    const actual = new Uint8Array(await globalThis.crypto.subtle.digest('SHA-256', bytes));
    signal?.throwIfAborted();
    ensure(Array.from(actual, value => value.toString(16).padStart(2, '0')).join('') === digest,
      'The sealed performance artifact digest changed.');
    return bytes;
  }
  async function loadFile(reference, name, limit) {
    ensure(reference?.path === name && hash.test(reference.sha256 ?? '')
      && Number.isSafeInteger(reference.bytes) && reference.bytes > 0 && reference.bytes <= limit,
      'The sealed performance artifact reference is invalid.');
    return load(name, reference.sha256, limit, reference.bytes);
  }
  const sealed = JSON.parse(utf8.decode(await load('package.json', packageSha256, packageLimit)));
  ensure(sealed?.schemaVersion === 'hephaera-performance-package/v1' && hash.test(sealed.rigFingerprint ?? '')
    && sealed.clip === 'PerformanceFace', 'Unexpected performance package schema, rig or clip.');
  const bindings = JSON.parse(utf8.decode(await loadFile(sealed.bindings, 'bindings.json', packageLimit)));
  ensure(bindings?.schemaVersion === 'bubo-performance-blender-bindings/v1'
    && bindings.rigFingerprint === sealed.rigFingerprint && bindings.clip === sealed.clip
    && same(bindings.clock, sealed.clock) && Array.isArray(bindings.channels) && bindings.channels.length <= 512
    && bindings.channels.length > 0 && same(bindings.channels, sealed.channels),
    'The sealed facial bindings disagree with the exact package.');
  playbackBounds({...sealed, frameRate: bindings.frameRate});
  playableAudio(sealed);
  const glb = await loadFile(sealed.glb, 'performance.glb', modelLimit);
  glbIsSelfContained(glb);
  return {sealed, bindings, glb: glb.buffer};
}
