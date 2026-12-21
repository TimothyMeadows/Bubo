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
    const loadActor = () => ImportMeshAsync(new Uint8Array(fixtureGlb()), scene, {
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
  } finally {
    scene.dispose();
    engine.dispose();
  }
} else {
  console.log('NOT RUN: Babylon glTF import requires explicit @babylonjs/core and @babylonjs/loaders test dependencies.');
}
