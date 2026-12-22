import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {appendFile, mkdtemp, open, rm, truncate, writeFile} from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {loadUnvoicedFixture} from './performance-web-browser-input.mjs';

const encode = value => Buffer.from(JSON.stringify(value));
const digest = data => createHash('sha256').update(data).digest('hex');

async function fixture(t) {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'bubo-web-input-'));
  t.after(() => rm(directory, {recursive: true, force: true}));
  const filename = name => path.join(directory, name);
  const save = (name, data) => writeFile(filename(name), data);
  const jsonChunk = Buffer.from('{"asset":{"version":"2.0"}} ');
  assert.equal(jsonChunk.length % 4, 0);
  const glb = Buffer.alloc(28 + jsonChunk.length);
  glb.write('glTF', 0);
  glb.writeUInt32LE(2, 4);
  glb.writeUInt32LE(glb.length, 8);
  glb.writeUInt32LE(jsonChunk.length, 12);
  glb.write('JSON', 16);
  jsonChunk.copy(glb, 20);
  glb.write('BIN\0', 24 + jsonChunk.length);
  const shared = {rigFingerprint: 'a'.repeat(64), clip: 'PerformanceFace', clock: {rate: 24000, length: '48000'},
    channels: [{id: 'blink.left'}]};
  const bindings = encode({schemaVersion: 'bubo-performance-blender-bindings/v1', ...shared,
    bodyClip: 'ForgeIdle', frameRate: {numerator: 30, denominator: 1}});
  const ref = (name, data) => ({path: name, sha256: digest(data), bytes: data.length});
  const sealed = {schemaVersion: 'hephaera-performance-package/v1', ...shared,
    bindings: ref('bindings.json', bindings), glb: ref('performance.glb', glb)};
  await Promise.all([save('package.json', encode(sealed)), save('bindings.json', bindings), save('performance.glb', glb)]);
  const opens = [], reads = [];
  async function opener(file, flags, afterRead) {
    const name = path.basename(file), handle = await open(file, flags);
    opens.push(name);
    return {
      stat: () => handle.stat(),
      close: () => handle.close(),
      async read(bytes, offset, length, position) {
        const result = await handle.read(bytes, offset, length, position);
        reads.push({name, bytes: result.bytesRead, requested: length});
        await afterRead?.(name, result);
        return result;
      }
    };
  }
  return {directory, filename, save, sealed, opens, reads, opener, digest: digest(encode(sealed))};
}

test('loads exact verified inputs from real descriptors in manifest-to-dependency order', async t => {
  const f = await fixture(t);
  const loaded = await loadUnvoicedFixture(f.directory, f.digest, f.opener);
  assert.deepEqual(f.opens, ['package.json', 'bindings.json', 'performance.glb']);
  for (const [name, bytes] of loaded.artifacts) {
    assert.equal(f.reads.filter(read => read.name === name).reduce((count, read) => count + read.bytes, 0), bytes.length);
    assert.equal(digest(bytes), name === 'package.json' ? f.digest : f.sealed[name === 'bindings.json' ? 'bindings' : 'glb'].sha256);
  }
});

test('untrusted and voiced manifests reject before opening either dependency', async t => {
  const f = await fixture(t);
  await assert.rejects(loadUnvoicedFixture(f.directory, '0'.repeat(64), f.opener), /trusted digest/);
  assert.deepEqual(f.opens, ['package.json']);
  assert.ok(f.reads.some(read => read.name === 'package.json' && read.bytes > 0));
  const voiced = encode({...f.sealed, audio: {assetId: 'voiced', playableStart: '0', playableEnd: '48000'}});
  await f.save('package.json', voiced);
  await assert.rejects(loadUnvoicedFixture(f.directory, digest(voiced), f.opener), /unvoiced fixture/);
  assert.deepEqual(f.opens, ['package.json', 'package.json']);
});

for (const [name, byteLimit] of [['package.json', 1024 * 1024], ['performance.glb', f => f.sealed.glb.bytes]]) {
  test(name + ' exceeds its specific byte limit before any body read', async t => {
    const f = await fixture(t);
    const limit = typeof byteLimit === 'number' ? byteLimit : byteLimit(f);
    await truncate(f.filename(name), limit + 1);
    await assert.rejects(loadUnvoicedFixture(f.directory, f.digest, f.opener), /exceeds the approved read byte limit/);
    assert.equal(f.opens.at(-1), name);
    assert.ok(f.reads.every(read => read.name !== name));
    if (name === 'performance.glb') assert.ok(f.reads.some(read => read.name === 'bindings.json' && read.bytes > 0));
  });
}

test('file growth during an authorized body read never expands the read or enters the cache', async t => {
  const f = await fixture(t);
  let grew = false;
  const opener = (file, flags) => f.opener(file, flags, async (name, result) => {
    if (name === 'performance.glb' && result.bytesRead > 0 && !grew) {
      await appendFile(f.filename(name), 'a');
      grew = true;
    }
  });
  await assert.rejects(loadUnvoicedFixture(f.directory, f.digest, opener), /fixture size changed during its bounded read/);
  assert.equal(grew, true);
  const modelReads = f.reads.filter(read => read.name === 'performance.glb');
  assert.equal(modelReads.reduce((count, read) => count + read.bytes, 0), f.sealed.glb.bytes);
  assert.ok(modelReads.every(read => read.requested <= f.sealed.glb.bytes));
});
