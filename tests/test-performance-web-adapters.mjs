import assert from 'node:assert/strict';
import {pathToFileURL} from 'node:url';
import path from 'node:path';
import {bindPhaserPerformance} from '../resources/model-to-performance/engines/phaserjs-performance.mjs';
import {bindBabylonPerformance} from '../resources/model-to-performance/engines/babylonjs-performance.mjs';
import {fixtureGlb} from './performance-engine-fixture.mjs';

const clock = {rate: 24000, length: '24000'};
const hash = 'f'.repeat(64);
let now = 0;
const time = () => now;
const atlas = {
  schemaVersion: 'hephaera-performance-atlas/v1', engine: 'PHASERJS', sourcePackageSha256: hash,
  clock, texture: 'expression', neutral: 'rest',
  frames: [{at: '0', frame: 'rest'}, {at: '3600', frame: 'wink'}, {at: '12000', frame: 'rest'}]
};
const sprite = {
  texture: {key: 'expression', has: name => ['rest', 'wink'].includes(name)},
  frame: {name: 'rest'}, setFrame(name) { this.frame = {name}; }
};
const phaser = bindPhaserPerformance({sprite, handoff: atlas, now: time});
await phaser.prepare();
await phaser.play();
now = 180;
phaser.present();
assert.equal(sprite.frame.name, 'wink');
await phaser.pause();
await phaser.seek('14000');
phaser.present();
assert.equal(sprite.frame.name, 'rest');
await phaser.seek('5000');
phaser.present();
await phaser.interrupt();
assert.equal(sprite.frame.name, 'rest');
await phaser.dispose();
assert.throws(() => bindPhaserPerformance({sprite, handoff: {...atlas, neutral: 'unknown'}}), /neutral/);
console.log('PASS: explicit Phaser 2D atlas routing, sample-clock pause/seek, interruption and invalid frame rejection (fixture sprite port).');

const modules = process.argv[2];
if (modules) {
  const load = name => import(pathToFileURL(path.resolve(modules, '@babylonjs', name)).href);
  const {NullEngine, Scene, Quaternion, ImportMeshAsync} = await load('core/index.js');
  const {GLTFLoaderAnimationStartMode} = await load('loaders/glTF/index.js');
  const engine = new NullEngine();
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true;
  try {
    const loadActor = () => ImportMeshAsync(new Uint8Array(fixtureGlb({
      editDocument(data) { data.meshes[0].extras.targetNames[1] = 'JawShape'; }
    })), scene, {
      pluginExtension: '.glb', pluginOptions: {gltf: {animationStartMode: GLTFLoaderAnimationStartMode.NONE}}
    });
    const sealed = {schemaVersion: 'hephaera-performance-package/v1', rigFingerprint: hash, clip: 'PerformanceFace', clock};
    const bindings = {
      ...sealed, schemaVersion: 'bubo-performance-blender-bindings/v1', frameRate: {numerator: 60, denominator: 1},
      channels: [0, 1].map(primitive => ({
        kind: 'shapeKeyWeight', node: 0, primitive, targetIndex: 0, name: 'wink.L', neutral: 0.1, min: 0, max: 1
      }))
    };
    const first = await loadActor(), second = await loadActor();
    const meshes = result => result.meshes.filter(mesh => mesh.morphTargetManager);
    assert.equal(meshes(first).length, 2);
    assert.equal(meshes(second).length, 2);
    const getTarget = (mesh, index) => mesh.morphTargetManager.getTarget(index);
    const faceGroup = first.animationGroups.find(group => group.name === sealed.clip);
    const actor = first.meshes[0];
    const resolveNode = (node, primitive) => node === 0 ? meshes(first)[primitive] : undefined;
    const facial = bindBabylonPerformance({actor, sealed, bindings, rigFingerprint: hash,
      faceGroup, resolveNode, Quaternion, now: time, releaseMs: 0});
    const close = (value, expected) => assert.ok(Math.abs(value - expected) < 1e-6, value);
    for (const mesh of meshes(first)) getTarget(mesh, 1).influence = 0.44;
    await facial.prepare();
    await facial.play();
    await facial.seek('12000');
    facial.present();
    for (const mesh of meshes(first)) {
      close(getTarget(mesh, 0).influence, 0.9);
      close(getTarget(mesh, 1).influence, 0.44);
    }
    for (const mesh of meshes(second)) close(getTarget(mesh, 0).influence, 0.1);
    await facial.pause();
    await facial.seek('24000');
    facial.present();
    for (const mesh of meshes(first)) close(getTarget(mesh, 0).influence, 0.1);
    await facial.dispose();
    console.log('PASS: Babylon glTF importer, split morph targets and distinct actors in NullEngine (no renderer or device).');

    const channels = bindings.channels.flatMap(row => [
      {...row, id: 'left-wink'}, {...row, id: 'jaw-open', name: 'JawShape', targetIndex: 1, neutral: 0.3}
    ]);
    const options = {actor, sealed: {...sealed, channels: structuredClone(channels)}, bindings: {...bindings, channels},
      rigFingerprint: hash, faceGroup, resolveNode, Quaternion, now: time};
    const noResolve = () => assert.fail('Invalid profile reached the actor.');
    for (const reducedChannels of [[], ['jaw-open', 'jaw-open'], ['unknown'], ['JawShape'], [null]]) {
      assert.throws(() => bindBabylonPerformance({...options, reducedChannels, resolveNode: noResolve}), /Reduced channels/);
    }
    assert.throws(() => bindBabylonPerformance({...options, sealed, reducedChannels: ['jaw-open'],
      resolveNode: noResolve}), /exact sealed/);
    const expect = (wink, jaw) => {
      for (const mesh of meshes(first)) {
        close(getTarget(mesh, 0).influence, wink);
        close(getTarget(mesh, 1).influence, jaw);
      }
    };
    expect(0.1, 0.44);
    for (const [reducedChannels, wink] of [[undefined, 0.9], [['jaw-open'], 0.1]]) {
      now = 0;
      const controller = bindBabylonPerformance({...options, reducedChannels});
      if (reducedChannels) reducedChannels.length = 0;
      await controller.prepare();
      await controller.play();
      now = 500;
      controller.present();
      expect(0.9, 0.8);
      controller.present('reduced');
      expect(wink, 0.8);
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
    assert.deepEqual(options.bindings.channels, options.sealed.channels);
    console.log('PASS: Babylon reduced detail selects both split jaw targets and preserves the absolute clock through culling.');
  } finally {
    scene.dispose();
    engine.dispose();
  }
} else {
  console.log('NOT RUN: Babylon glTF import requires explicit @babylonjs/core and @babylonjs/loaders test dependencies.');
}
