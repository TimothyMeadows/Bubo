import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import test from 'node:test';
import {bakePhaserPerformanceAtlas} from '../resources/model-to-performance/engines/phaserjs-atlas.mjs';
import {bindPhaserPerformance} from '../resources/model-to-performance/engines/phaserjs-performance.mjs';
import {fixtureGlb} from './performance-engine-fixture.mjs';

const encode = value => Buffer.from(JSON.stringify(value));
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const reference = (path, bytes) => ({path, sha256: digest(bytes), bytes: bytes.length});

function fixture({clock = {rate: 11, length: '11'}, voiced = true} = {}) {
  const shared = {clock, rigFingerprint: 'a'.repeat(64), clip: 'PerformanceFace',
    channels: [0, 1].map(primitive => ({id: 'blink.left', kind: 'shapeKeyWeight', node: 0, primitive,
      targetIndex: 0, name: 'wink.L', neutral: 0.1, min: 0, max: 1}))};
  const glb = Buffer.from(fixtureGlb());
  const bindings = encode({...shared, schemaVersion: 'bubo-performance-blender-bindings/v1',
    bodyClip: 'BodyIdle', frameRate: {numerator: 30, denominator: 1}});
  const audio = {assetId: 'fixture-dialogue', playableStart: '17', playableEnd: String(17 + Number(clock.length))};
  const sealed = {...shared, schemaVersion: 'hephaera-performance-package/v1', ...(voiced && {audio}),
    bindings: reference('bindings.json', bindings), glb: reference('performance.glb', glb)};
  const files = {'performance.glb': glb, 'bindings.json': bindings, 'package.json': encode(sealed)};
  const reads = [], allocations = [], renders = [], draws = [], clears = [];
  const width = 12, height = 8;
  const sharedFrame = {width, height};
  const options = {inventory: Object.keys(files), packageSha256: digest(files['package.json']),
    texture: 'fixture-face', width, height, frameRate: {numerator: 5, denominator: 2},
    read(name, {maxBytes, signal}) {
      const bytes = files[name];
      reads.push({name, maxBytes, signal});
      assert.ok(bytes.length <= maxBytes);
      return bytes;
    },
    createCanvas(width, height) {
      const canvas = {width, height, getContext(kind) {
        assert.equal(kind, '2d');
        return {clearRect(...rect) { clears.push(rect); },
          drawImage(source, x, y) { draws.push({sample: source.sample, x, y}); }};
      }};
      allocations.push(canvas);
      return canvas;
    },
    async renderFrame(source, frame) {
      assert.deepEqual(source.sealed, sealed);
      assert.deepEqual(source.bindings, JSON.parse(bindings));
      assert.equal(digest(Buffer.from(source.glb)), sealed.glb.sha256);
      renders.push({source, ...frame});
      sharedFrame.sample = frame.tick;
      return sharedFrame;
    }
  };
  return {options, sealed, reads, allocations, renders, draws, clears};
}

test('bakes exact absolute ticks and a separate neutral into a Phaser atlas with the original dialogue interval', async () => {
  const f = fixture();
  const {signal} = new AbortController();
  const {handoff, atlas, canvas} = await bakePhaserPerformanceAtlas({...f.options, signal});
  assert.deepEqual(f.reads.map(read => read.name), ['package.json', 'bindings.json', 'performance.glb']);
  assert.equal(f.reads[1].maxBytes, f.sealed.bindings.bytes);
  assert.equal(f.reads[2].maxBytes, f.sealed.glb.bytes);
  assert.ok(f.reads.every(read => read.signal === signal));
  assert.equal(handoff.schemaVersion, 'hephaera-performance-atlas/v1');
  assert.equal(handoff.engine, 'PHASERJS');
  assert.equal(handoff.sourcePackageSha256, f.options.packageSha256);
  assert.equal(handoff.texture, f.options.texture);
  assert.equal(handoff.neutral, 'rest');
  assert.deepEqual(handoff.clock, f.sealed.clock);
  assert.deepEqual(handoff.audio, f.sealed.audio);
  assert.deepEqual(handoff.frames, ['0', '4', '9', '11'].map((at, i) => ({at, frame: `frame-${i}`})));
  assert.deepEqual(f.renders.map(({tick, neutral, signal}) => [tick, neutral, signal]),
    [[null, true, signal], ...[0, 4, 9, 11].map(tick => [tick, false, signal])]);
  assert.deepEqual(f.allocations, [canvas]);
  assert.deepEqual(atlas.meta.size, {w: canvas.width, h: canvas.height});
  assert.deepEqual(f.clears, [[0, 0, canvas.width, canvas.height]]);
  const names = ['rest', ...handoff.frames.map(cue => cue.frame)];
  assert.deepEqual(Object.keys(atlas.frames).sort(), names.toSorted());
  assert.equal(f.draws.length, names.length);
  const occupied = new Set();
  for (const [i, name] of names.entries()) {
    const {x, y, w, h} = atlas.frames[name].frame;
    assert.equal(w, f.options.width);
    assert.equal(h, f.options.height);
    assert.ok(Number.isInteger(x) && x >= 0 && x + w <= canvas.width && x % w === 0);
    assert.ok(Number.isInteger(y) && y >= 0 && y + h <= canvas.height && y % h === 0);
    assert.ok(!occupied.has(`${x},${y}`));
    occupied.add(`${x},${y}`);
    assert.deepEqual(f.draws[i], {sample: f.renders[i].tick, x, y});
  }
});

test('rounds half-ties up without repeating an exact terminal tick and plays the emitted frames in the receiver', async () => {
  const f = fixture({clock: {rate: 10, length: '10'}, voiced: false});
  const {handoff, atlas} = await bakePhaserPerformanceAtlas({...f.options, frameRate: {numerator: 4, denominator: 1}});
  assert.equal(handoff.audio ?? null, null);
  assert.deepEqual(handoff.frames.map(cue => cue.at), ['0', '3', '5', '8', '10']);
  const sprite = {texture: {key: handoff.texture, has: name => Object.hasOwn(atlas.frames, name)},
    frame: {name: handoff.neutral}, setFrame(name) { this.frame = {name}; }};
  const receiver = bindPhaserPerformance({sprite, handoff, now: () => 0});
  try {
    await receiver.prepare();
    await receiver.play();
    await receiver.pause();
    for (const [at, expected] of [[0, 'frame-0'], [2, 'frame-0'], [3, 'frame-1'],
      [7, 'frame-2'], [8, 'frame-3'], [10, 'frame-4']]) {
      await receiver.seek(at);
      receiver.present();
      assert.equal(sprite.frame.name, expected);
    }
    await receiver.interrupt();
    assert.equal(sprite.frame.name, 'rest');
  } finally {
    await receiver.dispose();
  }
});

test('rejects unsealed input and a changed referenced file before allocating or rendering', async () => {
  const untrusted = fixture();
  await assert.rejects(bakePhaserPerformanceAtlas({...untrusted.options,
    inventory: [...untrusted.options.inventory, 'dialogue.wav']}), /inventory/);
  assert.equal(untrusted.reads.length, 0);
  await assert.rejects(bakePhaserPerformanceAtlas({...untrusted.options, packageSha256: '0'.repeat(64)}), /digest/);
  assert.deepEqual(untrusted.reads.map(read => read.name), ['package.json']);
  assert.equal(untrusted.allocations.length, 0);
  assert.equal(untrusted.renders.length, 0);

  const tampered = fixture();
  await assert.rejects(bakePhaserPerformanceAtlas({...tampered.options, read(name, options) {
    const bytes = tampered.options.read(name, options);
    if (name !== 'performance.glb') return bytes;
    const changed = Buffer.from(bytes);
    changed[0] ^= 1;
    return changed;
  }}), /digest/);
  assert.deepEqual(tampered.reads.map(read => read.name), ['package.json', 'bindings.json', 'performance.glb']);
  assert.equal(tampered.allocations.length, 0);
  assert.equal(tampered.renders.length, 0);
});

test('rejects invalid rates, duplicate-tick sampling, and oversized sheets before allocation', async () => {
  const f = fixture();
  for (const frameRate of [{numerator: 0, denominator: 1}, {numerator: 30, denominator: 0},
    {numerator: 2.5, denominator: 1}, {numerator: 1, denominator: 3601}, {numerator: 241, denominator: 1}]) {
    await assert.rejects(bakePhaserPerformanceAtlas({...f.options, frameRate}), /atlas frame rate/i);
  }
  assert.equal(f.reads.length, 0);
  await assert.rejects(bakePhaserPerformanceAtlas({...f.options, frameRate: {numerator: 12, denominator: 1}}),
    /master clock/);
  await assert.rejects(bakePhaserPerformanceAtlas({...f.options, width: 4096, height: 4096}), /pixel budget/);
  assert.equal(f.allocations.length, 0);
  assert.equal(f.renders.length, 0);

  const long = fixture({clock: {rate: 24000, length: '480000'}});
  await assert.rejects(bakePhaserPerformanceAtlas({...long.options, frameRate: {numerator: 240, denominator: 1}}),
    /frame count budget/);
  assert.equal(long.allocations.length, 0);
  assert.equal(long.renders.length, 0);
});

test('rejects unsafe game texture keys before source reads', async () => {
  const f = fixture();
  for (const texture of ['__DEFAULT', '__proto__', 'constructor', 'toString', 'hasOwnProperty', 'invalid key']) {
    await assert.rejects(bakePhaserPerformanceAtlas({...f.options, texture}), /texture key/i);
  }
  assert.equal(f.reads.length, 0);
  assert.equal(f.allocations.length, 0);
  assert.equal(f.renders.length, 0);
});

test('honors a pre-abort and rechecks cancellation after an awaited read or frame', async () => {
  const preaborted = fixture();
  const reason = new Error('bake canceled by owner');
  await assert.rejects(bakePhaserPerformanceAtlas({...preaborted.options, signal: AbortSignal.abort(reason)}), reason);
  assert.equal(preaborted.reads.length, 0);
  assert.equal(preaborted.allocations.length, 0);

  const reading = fixture();
  const readCancellation = new AbortController();
  await assert.rejects(bakePhaserPerformanceAtlas({...reading.options, signal: readCancellation.signal,
    async read(name, options) {
      const bytes = reading.options.read(name, options);
      if (name === 'bindings.json') readCancellation.abort(reason);
      return bytes;
    }}), reason);
  assert.deepEqual(reading.reads.map(read => read.name), ['package.json', 'bindings.json']);
  assert.equal(reading.allocations.length, 0);
  assert.equal(reading.renders.length, 0);

  const f = fixture();
  const cancellation = new AbortController();
  await assert.rejects(bakePhaserPerformanceAtlas({...f.options, signal: cancellation.signal,
    async renderFrame(source, request) {
      const frame = await f.options.renderFrame(source, request);
      if (request.tick === 0) cancellation.abort(reason);
      return frame;
    }}), reason);
  assert.deepEqual(f.renders.map(render => render.tick), [null, 0]);
  assert.deepEqual(f.draws.map(draw => draw.sample), [null]);
});

test('rejects a mismatched canvas or frame and propagates a rejected renderer without returning an atlas', async () => {
  const mismatched = fixture();
  await assert.rejects(bakePhaserPerformanceAtlas({...mismatched.options, createCanvas(width, height) {
    return mismatched.options.createCanvas(width + 1, height);
  }}), /matching canvas/);
  assert.equal(mismatched.renders.length, 0);

  const f = fixture();
  await assert.rejects(bakePhaserPerformanceAtlas({...f.options, renderFrame: () => ({
    naturalWidth: f.options.width + 1, naturalHeight: f.options.height,
    width: f.options.width, height: f.options.height
  })}), /frame dimensions/);
  assert.equal(f.draws.length, 0);

  const failed = fixture();
  const reason = new Error('renderer failed');
  await assert.rejects(bakePhaserPerformanceAtlas({...failed.options, async renderFrame(source, request) {
    if (request.tick === 4) throw reason;
    return failed.options.renderFrame(source, request);
  }}), reason);
  assert.deepEqual(failed.draws.map(draw => draw.sample), [null, 0]);
});
