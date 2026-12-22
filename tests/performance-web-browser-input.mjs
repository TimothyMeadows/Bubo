import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {open, readdir} from 'node:fs/promises';
import path from 'node:path';
import {readPerformancePackage} from '../resources/model-to-performance/engines/performance-package.mjs';

const expectedInventory = ['bindings.json', 'package.json', 'performance.glb'];

async function readBounded(file, maxBytes, openFile) {
  assert.ok(Number.isSafeInteger(maxBytes) && maxBytes > 0, 'The fixture read requires a byte limit.');
  const handle = await openFile(file, 'r');
  try {
    const initial = await handle.stat();
    assert.ok(initial.isFile() && initial.size > 0 && initial.size <= maxBytes,
      path.basename(file) + ' exceeds the approved read byte limit or is not a nonempty regular file.');
    const bytes = Buffer.alloc(initial.size);
    let offset = 0;
    while (offset < bytes.length) {
      const {bytesRead} = await handle.read(bytes, offset, bytes.length - offset, offset);
      assert.ok(bytesRead > 0, 'The recorded fixture size changed during its bounded read.');
      offset += bytesRead;
    }
    assert.equal((await handle.stat()).size, initial.size, 'The recorded fixture size changed during its bounded read.');
    return bytes;
  } finally {
    await handle.close();
  }
}

export async function loadUnvoicedFixture(directory, packageSha256, openFile = open) {
  const entries = await readdir(directory, {withFileTypes: true});
  assert.ok(entries.every(entry => entry.isFile()), 'The exact portable fixture must contain only regular files.');
  const inventory = entries.map(entry => entry.name).sort();
  assert.deepEqual(inventory, expectedInventory, 'The exact portable fixture inventory changed.');
  const artifacts = new Map();
  const {sealed, bindings} = await readPerformancePackage({
    inventory, packageSha256,
    async read(name, {maxBytes}) {
      const bytes = await readBounded(path.join(directory, name), maxBytes, openFile);
      if (name === 'package.json') {
        assert.equal(createHash('sha256').update(bytes).digest('hex'), packageSha256,
          'The fixture package must match its trusted digest.');
        const {clock, audio} = JSON.parse(new TextDecoder('utf-8', {fatal: true}).decode(bytes));
        assert.deepEqual(clock, {rate: 24000, length: '48000'}, 'Provide the standard two-second Blender rig fixture.');
        assert.equal(audio ?? null, null, 'Provide the unvoiced fixture as the source of the diagnostic package.');
      }
      artifacts.set(name, bytes);
      return bytes;
    }
  });
  assert.equal(bindings.bodyClip, 'ForgeIdle', 'The portable source must retain the independent ForgeIdle body clip.');
  return {sealed, bindings, artifacts};
}
