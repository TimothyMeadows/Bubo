// Optional rendered review of the synthetic Blender contact-handoff project.
// node tests/test-performance-review-contact.mjs --summary FILE --summary-sha256 SHA256 --protected-wav-bytes BYTES
//   --build-receipt BUILD_INFO_JSON --build-receipt-sha256 SHA256
//   --three THREE_PACKAGE --three-archive TGZ --playwright PLAYWRIGHT_CORE_ENTRY --playwright-archive TGZ
//   --browser EDGE_EXE --browser-sha256 SHA256 --evidence NEW_DIRECTORY
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {closeSync, copyFileSync, fstatSync, linkSync, lstatSync, mkdirSync, mkdtempSync, openSync, readSync, readdirSync,
  realpathSync, renameSync, rmdirSync, unlinkSync, writeFileSync} from 'node:fs';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {parseArgs} from 'node:util';
import {gunzipSync} from 'node:zlib';
import {ownedArguments, ownedContactReview} from './performance-contact-job.mjs';
import {browserDeadline, qualificationSource} from './performance-web-browser-lifecycle.mjs';
import {readPerformancePackage} from '../resources/model-to-performance/engines/performance-package.mjs';

const root = path.resolve(import.meta.dirname, '..');
const take = '.hephaera/.cache/tasks/fixture/model-to-performance/actor/take-contact/';
const clock = {rate: 24000, length: '103200'};
const inventory = ['bindings.json', 'package.json', 'performance.glb'];
const engineFiles = ['threejs-performance-review.mjs', 'performance-review-source.mjs', 'performance-package.mjs', 'performance-clock.mjs',
  'threejs-performance.mjs', 'web-audio-performance.mjs'];
const threeFiles = ['build/three.module.js', 'build/three.core.js', 'examples/jsm/loaders/GLTFLoader.js',
  'examples/jsm/utils/BufferGeometryUtils.js'];
const protectedWav = 'contact-inputs/synthetic-provider.wav';
const views = ['close-up', 'three-quarter', 'gameplay'];
const captureTargets = [['gap', 52600], ['contact', 52800], ['release', 53400], ['seal', 2400], ['penetration', 100800]];
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const isDigest = value => typeof value === 'string' && value.length === 64 && /^[a-f0-9]+$/.test(value);
const json = bytes => JSON.parse(new TextDecoder('utf-8', {fatal: true}).decode(bytes));
const toleranceMeters = 0.000005;
const mib = 1024 * 1024;

function bounded(file, limit, singleLink = false, {protect, open = openSync} = {}) {
  assert.equal(realpathSync(file), file, 'Expected a physical fixture input.');
  const snapshot = lstatSync(file, {bigint: true});
  protect?.(file, snapshot);
  assert.ok(snapshot.isFile() && snapshot.size > 0 && snapshot.size <= BigInt(limit)
    && (!singleLink || snapshot.nlink === 1n), 'Invalid, linked or oversized fixture input.');
  const handle = open(file, 'r');
  try {
    const check = stat => {
      protect?.(file, stat);
      for (const key of ['dev', 'ino', 'birthtimeNs', 'size', 'mtimeNs', 'ctimeNs', 'nlink'])
        assert.equal(stat[key], snapshot[key], 'A fixture dependency changed during its bounded read.');
    };
    check(fstatSync(handle, {bigint: true}));
    const bytes = Buffer.alloc(Number(snapshot.size));
    for (let offset = 0; offset < bytes.length;) {
      check(fstatSync(handle, {bigint: true}));
      check(lstatSync(file, {bigint: true}));
      const read = readSync(handle, bytes, offset, Math.min(65536, bytes.length - offset), offset);
      assert.ok(read > 0, 'Truncated fixture dependency.');
      offset += read;
    }
    check(fstatSync(handle, {bigint: true}));
    check(lstatSync(file, {bigint: true}));
    return bytes;
  } finally {
    closeSync(handle);
  }
}

function protectedMedia(directory, protectedBytes) {
  const privatePath = path.join(directory, protectedWav);
  const original = lstatSync(privatePath, {bigint: true, throwIfNoEntry: false});
  assert.ok(original?.isFile() && !original.isSymbolicLink() && original.ino !== 0n && original.nlink === 1n
    && original.size === protectedBytes && realpathSync(privatePath) === privatePath, 'Protected fixture WAV identity changed before review.');
  const protect = (file, stat) => {
    assert.ok(file !== privatePath && (stat.dev !== original.dev || stat.ino !== original.ino) && stat.size !== protectedBytes,
      'Protected fixture WAV cannot supply review metadata.');
  };
  return {protect, check() {
    const current = lstatSync(privatePath, {bigint: true, throwIfNoEntry: false});
    assert.ok(current?.isFile() && current.dev === original.dev && current.ino === original.ino && current.nlink === 1n
      && current.size === protectedBytes, 'Protected fixture WAV identity changed before the final review check.');
  }};
}

function fixtureReader(directory, media, open) {
  const used = new Map();
  function get(ref, expected, limit = mib) {
    assert.deepEqual(Object.keys(ref).sort(), ['path', 'sha256']);
    assert.ok(isDigest(ref.sha256) && typeof ref.path === 'string');
    if (typeof expected === 'string') assert.equal(ref.path, expected);
    else assert.match(ref.path, expected);
    const file = path.resolve(directory, ref.path);
    assert.equal(path.relative(directory, file).split(path.sep).join('/'), ref.path);
    const bytes = bounded(file, limit, true, {protect: media.protect, open});
    assert.equal(digest(bytes), ref.sha256, 'The exact retained evidence changed.');
    used.set(ref.path, ref.sha256);
    return bytes;
  }
  function report(ref, pattern) {
    assert.equal(ref.path.slice(0, take.length), take);
    const tail = ref.path.slice(take.length);
    assert.match(tail, pattern);
    return json(get(ref, take + tail, 2 * mib));
  }
  function recheck() {
    media.check();
    for (const [name, sha256] of used) get({path: name, sha256}, name, 2 * mib);
  }
  return {
    used, get, recheck, document: (ref, expected) => json(get(ref, expected)),
    timing: ref => report(ref, /^contact-timing\/[a-f0-9]{32}\/completed\.json$/),
    qa: ref => report(ref, /^contact-qa\/[a-f0-9]{32}\/contact-qa\/contact-qa\.json$/)
  };
}

function checkProtectedReader(evidenceDirectory, protectedBytes) {
  const directory = mkdtempSync(path.join(evidenceDirectory, '.reader-'));
  const inputs = path.dirname(path.join(directory, protectedWav));
  const source = path.join(directory, protectedWav), target = path.join(inputs, 'probes.json'), saved = target + '.original';
  const reference = {path: 'contact-inputs/probes.json', sha256: digest(Buffer.from('{}'))};
  const opens = [];
  mkdirSync(inputs);
  try {
    writeFileSync(source, Buffer.alloc(Number(protectedBytes)), {flag: 'wx'});
    writeFileSync(target, '{}', {flag: 'wx'});
    const media = protectedMedia(directory, protectedBytes);
    const open = (file, mode) => { opens.push(file); return openSync(file, mode); };
    const reader = fixtureReader(directory, media, open);
    assert.deepEqual(reader.document(reference, reference.path), {});
    assert.deepEqual(opens.splice(0), [target]);
    renameSync(target, saved);
    for (const operation of [linkSync, copyFileSync, renameSync]) {
      operation(source, target);
      assert.throws(() => reader.document(reference, reference.path), /Protected fixture WAV cannot supply review metadata/);
      assert.throws(() => bounded(target, mib, true, {protect: media.protect, open}), /Protected fixture WAV cannot supply review metadata/);
      assert.deepEqual(opens, []);
      if (operation === renameSync) renameSync(target, source);
      else unlinkSync(target);
    }
    copyFileSync(source, target);
    assert.throws(reader.recheck, /Protected fixture WAV cannot supply review metadata/);
    assert.deepEqual(opens, []);
    return {moved: true, hardlinked: true, copied: true, toolRead: true, finalRecheck: true, openedRejectedInputs: 0};
  } finally {
    for (const file of [source, target, saved]) {
      if (lstatSync(file, {throwIfNoEntry: false})) unlinkSync(file);
    }
    rmdirSync(inputs);
    rmdirSync(directory);
  }
}

function markers(name, protect) {
  const file = name === 'bilabial' ? 'performance-contact-timing-markers.json' : 'performance-lip-tooth-timing-markers.json';
  const rows = json(bounded(path.join(import.meta.dirname, 'fixtures', file), 65536, true, {protect}));
  assert.equal(rows.length, name === 'bilabial' ? 20 : 40);
  return rows.map(row => ({...row, transition: row.transition ?? 'close', window: row.id,
    probe: name === 'bilabial' ? 'seal' : 'lip-tooth'}));
}

function verifyCase(reader, name, qa, timing, subject, bindings, curves, protect) {
  const prefix = name === 'bilabial' ? '' : name === 'labiodental' ? 'labiodental-' : 'penetration-';
  const spec = reader.document(qa.probes, 'contact-inputs/' + prefix + 'probes.json');
  assert.equal(spec.schemaVersion, 'bubo-performance-contact-probes/v1');
  assert.equal(qa.schemaVersion, 'bubo-performance-contact-qa/v1');
  assert.equal(qa.freshImport, true);
  assert.equal(qa.bodyLayer, 'independent-face');
  assert.match(qa.blenderVersion, /^4\.5\./);
  assert.deepEqual(qa.bindings, bindings);
  assert.deepEqual(qa.curves, curves);
  for (const evidence of [spec, qa]) {
    assert.deepEqual(evidence.clock, clock);
    assert.deepEqual(evidence.glb, subject.glb);
    assert.equal(evidence.clip, 'PerformanceFace');
    assert.equal(evidence.units, 'meters');
  }
  const point = (node, name) => ({mesh: {node, name}, triangle: 0, vertices: [0, 1, 2], weights: Array(3).fill(1 / 3)});
  const lower = point(1, 'LowerLip');
  const probe = name === 'bilabial'
    ? {id: 'seal', kind: 'lip-contact', first: point(0, 'UpperLip'), second: lower, maximumGap: .001}
    : {id: 'lip-tooth', kind: 'lip-tooth-contact', first: lower, teeth: {node: 2, name: 'UpperTooth'},
      minimumClearance: -.0001, maximumGap: .001};
  assert.deepEqual(spec.probes, [probe]);
  const events = timing ? markers(name, protect) : [];
  const windows = timing ? events.map(event => ({id: event.id, probes: [probe.id],
    startTick: String(Number(event.earliestTick) - 200), endTick: String(Number(event.latestTick) + 200), stepTicks: '200'}))
    : [{id: 'intrusion', probes: [probe.id], startTick: '100400', endTick: '101000', stepTicks: '200'}];
  assert.deepEqual(spec.windows, windows);
  if (timing) {
    assert.equal(timing.schemaVersion, 'bubo-performance-contact-timing/v1');
    for (const key of ['package', 'manifest', 'bakeReceipt', 'glb', 'clip', 'clock']) assert.deepEqual(timing[key], subject[key]);
    assert.deepEqual(timing.probes, qa.probes);
    const annotations = reader.document(timing.annotations, 'contact-inputs/' + prefix + 'annotations.json');
    assert.deepEqual(annotations, {schemaVersion: 'bubo-performance-contact-timing-annotations/v1',
      package: timing.package, probes: timing.probes, clip: 'PerformanceFace', clock, events});
    assert.equal(timing.metrics.passed, true);
    assert.equal(timing.metrics.annotatedEvents, events.length);
    assert.equal(timing.metrics.matchedEvents, events.length);
    assert.equal(timing.metrics.withinEvents, events.length);
    assert.equal(timing.metrics.events.length, events.length);
    for (const [i, event] of events.entries()) {
      const actual = timing.metrics.events[i];
      for (const key of Object.keys(event)) assert.equal(actual[key], event[key]);
      assert.deepEqual(actual.bracket, {beforeTick: event.earliestTick, afterTick: event.latestTick});
      assert.equal(actual.crossings, 1);
      assert.equal(actual.outcome, 'within');
    }
  }
  const rows = qa.metrics.observations;
  assert.equal(rows.length, windows.length * 4);
  for (const window of windows) {
    const group = rows.filter(row => row.window === window.id);
    assert.deepEqual(group.map(row => row.tick), [0, 200, 400, 600].map(offset => String(Number(window.startTick) + offset)));
    for (const row of group) {
      assert.equal(row.kind, probe.kind);
      assert.equal(row.probe, probe.id);
      assert.equal(row.minimum, probe.minimumClearance ?? 0);
      assert.equal(row.maximum, probe.maximumGap);
      assert.ok(Number.isFinite(row.value));
      if (timing) assert.ok(row.value >= row.minimum, 'A scored search window included excessive penetration.');
      assert.equal(row.error, Math.max(0, row.minimum - row.value, row.value - row.maximum));
      assert.equal(row.passed, row.error === 0);
    }
  }
  assert.equal(qa.metrics.failureCount, rows.filter(row => !row.passed).length);
  assert.equal(qa.metrics.frames, new Set(rows.map(row => row.tick)).size);
  assert.equal(qa.metrics.passed, false);
  if (!timing) assert.equal(rows.filter(row => row.value < row.minimum).length, 2);
  return {name, probe, rows, events};
}

async function loadFixture(summary, expected, protectedBytes, media, build) {
  const directory = path.dirname(path.dirname(summary));
  const reader = fixtureReader(directory, media);
  const ref = {path: 'contact-inputs/contact-review.json', sha256: expected};
  assert.equal(summary, path.join(directory, ref.path));
  const selected = reader.document(ref, ref.path);
  assert.equal(selected.schemaVersion, 'bubo-performance-contact-review-fixture/v1');
  assert.deepEqual(Object.keys(selected).sort(), ['bilabial', 'intrusion', 'labiodental', 'producer', 'protectedWav', 'schemaVersion']);
  assert.deepEqual(selected.protectedWav, {path: protectedWav, bytes: String(protectedBytes)});
  const producer = selected.producer;
  assert.deepEqual(Object.keys(producer).sort(), ['blenderSha256', 'resourceCatalogSha256', 'rigReceipt', 'runtimeBuildSha256']);
  assert.ok(isDigest(producer.runtimeBuildSha256) && isDigest(producer.blenderSha256));
  assert.equal(producer.resourceCatalogSha256, build.resourceCatalogSha256);
  assert.equal(producer.runtimeBuildSha256, build.runtimeBuildSha256, 'The producer differs from the independently verified runtime build.');
  const timing = reader.timing(selected.labiodental), bilabial = reader.timing(selected.bilabial);
  assert.equal(timing.clip, 'PerformanceFace');
  assert.deepEqual(timing.clock, clock);
  const manifest = reader.document(timing.manifest, take + 'manifest.json');
  assert.equal(manifest.schemaVersion, 'bubo-performance-manifest/v1');
  assert.equal(manifest.directory, take.slice(0, -1));
  assert.equal(manifest.mode, 'directed');
  assert.equal(manifest.runtimeBuildSha256, producer.runtimeBuildSha256);
  const recipe = reader.document(manifest.recipe, 'contact-inputs/recipe.json');
  assert.deepEqual(recipe.clock, clock);
  assert.deepEqual(recipe.frameRate, {numerator: 120, denominator: 1});
  const bake = reader.document(timing.bakeReceipt, take + 'bake-receipt.json');
  assert.equal(bake.schemaVersion, 'bubo-performance-bake-receipt/v1');
  assert.deepEqual(bake.manifest, timing.manifest);
  assert.deepEqual(bake.package, timing.package);
  assert.deepEqual(bake.rigReceipt, producer.rigReceipt);
  const rig = reader.document(bake.rigReceipt, take + 'rig-receipt.json');
  assert.equal(rig.schemaVersion, 'bubo-performance-rig-receipt/v1');
  assert.deepEqual(rig.manifest, timing.manifest);
  assert.equal(rig.blenderSha256, producer.blenderSha256);
  assert.equal(rig.resourceCatalogSha256, build.resourceCatalogSha256);
  assert.match(bake.attempt, /^contact-handoff-staging\/bake-[a-f0-9]{32}$/);
  const portable = bake.attempt + '/portable/';
  const packageBytes = reader.get(bake.package, portable + 'package.json', 65536);
  const pkg = json(packageBytes);
  assert.equal(pkg.audio ?? null, null);
  assert.deepEqual(pkg.clock, clock);
  assert.equal(pkg.rigFingerprint, rig.rigFingerprint);
  assert.deepEqual(timing.glb, {path: portable + 'performance.glb', sha256: pkg.glb.sha256});
  const bindingRef = {path: portable + 'bindings.json', sha256: pkg.bindings.sha256};
  const checkInventory = () => assert.deepEqual(readdirSync(path.join(directory, portable)).sort(), inventory);
  checkInventory();
  const assets = {
    'package.json': packageBytes,
    'performance.glb': reader.get(timing.glb, portable + 'performance.glb', mib),
    'bindings.json': reader.get(bindingRef, portable + 'bindings.json', 65536)
  };
  const {bindings} = await readPerformancePackage({inventory, packageSha256: bake.package.sha256, read: name => assets[name]});
  assert.deepEqual(bindings.frameRate, {numerator: 30000, denominator: 1001});
  const curves = reader.document(bake.curves, take + 'composition/curves.json');
  assert.equal(curves.schemaVersion, 'bubo-performance-curves/v1');
  assert.deepEqual(curves.clock, clock);
  assert.equal(curves.rigFingerprint, pkg.rigFingerprint);
  assert.equal(curves.channels.length, 3);
  assert.equal(bindings.channels.length, 3);
  const signed = reader.qa(timing.contactReport);
  const cases = [
    verifyCase(reader, 'labiodental', signed, timing, timing, bindingRef, bake.curves, media.protect),
    verifyCase(reader, 'bilabial', reader.qa(bilabial.contactReport), bilabial, timing, bindingRef, bake.curves, media.protect),
    verifyCase(reader, 'intrusion', reader.qa(selected.intrusion), null, timing, bindingRef, bake.curves, media.protect)
  ];
  const ticks = [...new Set(cases.flatMap(item => item.rows.map(row => Number(row.tick))))].sort((a, b) => a - b);
  assert.equal(ticks.length, 224);
  const notes = cases.flatMap(item => item.events.map(event => ({kind: 'lip-closure', tick: Number(event.earliestTick),
    endTick: Number(event.latestTick), label: event.id + ' ' + event.transition})));
  const input = {files: Object.fromEntries(Object.entries(assets).map(([name, bytes]) => [name, bytes.toString('base64')])),
    packageSha256: bake.package.sha256, ticks, notes, lip: cases[0].probe, seal: cases[1].probe, captureTargets};
  const evidence = {summary: ref, package: bake.package, glb: timing.glb, bindings: bindingRef, blenderVersion: signed.blenderVersion,
    ...producer, clock, recipeRate: recipe.frameRate, sceneRate: bindings.frameRate,
    references: Object.fromEntries(reader.used)};
  return {input, evidence, curves, bindings, cases, directory, recheck() {
    checkInventory();
    reader.recheck();
  }};
}

// Runs inside an isolated real browser. No receipt paths, provider inputs or expected geometry values enter the page.
async function exercise({files, packageSha256, buildSha256, ticks, notes, lip, seal, captureTargets}) {
  const THREE = await import('/three/build/three.module.js');
  const {GLTFLoader} = await import('/three/examples/jsm/loaders/GLTFLoader.js');
  const {openThreePerformanceReview} = await import('/engines/threejs-performance-review.mjs');
  const {threeGltfNodeResolver} = await import('/engines/threejs-performance.mjs');
  function check(value, message) { if (!value) throw new Error(message); }
  const input = Object.fromEntries(Object.entries(files).map(([name, text]) => [name, Uint8Array.from(atob(text), c => c.charCodeAt(0))]));
  function read(name, {maxBytes}) {
    check(input[name]?.length > 0 && input[name].length <= maxBytes, 'Unexpected sealed asset.');
    return input[name].slice();
  }
  const world = (mesh, index) => mesh.localToWorld(mesh.getVertexPosition(index, new THREE.Vector3()));
  function point(mesh, {mesh: ref, vertices, triangle, weights}) {
    check(mesh.name === ref.name && mesh.geometry.index
      && vertices.every((v, i) => mesh.geometry.index.getX(3 * triangle + i) === v), 'Imported index order changed.');
    return vertices.reduce((result, v, i) => result.addScaledVector(world(mesh, v), weights[i]), new THREE.Vector3());
  }

  // This exact synthetic tooth is an axis-aligned cuboid. Its analytical signed distance provides an
  // independent check of Blender's BVH and winding-number result, scoped to this fixture only.
  function toothSurface(mesh) {
    const count = mesh.geometry.getAttribute('position').count;
    const index = mesh.geometry.index, axes = ['x', 'y', 'z'];
    check(count >= 8 && count <= 36 && index?.count === 36, 'Expected a closed tooth cuboid with twelve indexed triangles.');
    const vertices = Array.from({length: count}, (_, i) => world(mesh, i));
    const box = new THREE.Box3().setFromPoints(vertices);
    check(box.getSize(new THREE.Vector3()).distanceTo(new THREE.Vector3(.05, .02, .05)) < 1e-6, 'Tooth dimensions changed.');
    const corners = new Set(vertices.map(v => v.toArray().join(',')));
    check(corners.size === 8 && vertices.every(v => axes.every(a => v[a] === box.min[a] || v[a] === box.max[a])),
      'Expected the calibrated cuboid tooth.');
    const corner = vertices.map(vertex => axes.reduce((value, axis, bit) => value | (Number(vertex[axis] === box.max[axis]) << bit), 0));
    const faces = new Map();
    for (let offset = 0; offset < index.count; offset += 3) {
      const triplet = [0, 1, 2].map(i => index.getX(offset + i));
      check(triplet.every(value => Number.isInteger(value) && value >= 0 && value < count), 'Tooth triangle index escaped the imported vertices.');
      const ids = triplet.map(vertex => corner[vertex]);
      check(new Set(ids).size === 3, 'Degenerate cuboid tooth triangle.');
      const fixed = axes.filter((_, bit) => ids.every(id => (id & (1 << bit)) === (ids[0] & (1 << bit))));
      check(fixed.length === 1, 'Tooth triangle is not on one cuboid face.');
      const axis = fixed[0], bit = 1 << axes.indexOf(axis);
      const side = ids[0] & bit ? 'max' : 'min';
      const [a, b, c] = triplet.map(vertex => vertices[vertex]);
      const normal = b.clone().sub(a).cross(c.clone().sub(a));
      check(normal[axis] * (side === 'max' ? 1 : -1) > 0, 'Cuboid tooth triangle faces inward.');
      const key = axis + '-' + side;
      const face = faces.get(key) ?? {axis, side, bit, triangles: []};
      face.triangles.push({ids, offset});
      faces.set(key, face);
    }
    check(faces.size === 6, 'Indexed tooth geometry lost a closed cuboid face.');
    for (const {bit, triangles} of faces.values()) {
      check(triangles.length === 2, 'Each indexed tooth face requires two triangles.');
      const shared = triangles[0].ids.filter(id => triangles[1].ids.includes(id));
      check(shared.length === 2 && (shared[0] ^ shared[1]) === (7 ^ bit),
        'Duplicate or overlapping tooth triangles cannot cover a complete cuboid face.');
    }
    return {box, faces: [...faces.values()]};
  }

  function clearance(mesh, position) {
    const {box} = toothSurface(mesh);
    const q = position.clone().sub(box.getCenter(new THREE.Vector3()));
    const distance = new THREE.Vector3(Math.abs(q.x), Math.abs(q.y), Math.abs(q.z))
      .sub(box.getSize(new THREE.Vector3()).multiplyScalar(.5));
    return Math.min(0, Math.max(distance.x, distance.y, distance.z)) + distance.max(new THREE.Vector3()).length();
  }

  const scene = new THREE.Scene();
  const renderer = new THREE.WebGLRenderer({preserveDrawingBuffer: true, antialias: true});
  renderer.setSize(640, 420, false);
  document.body.append(renderer.domElement);
  scene.background = new THREE.Color(0x202934);
  scene.add(new THREE.HemisphereLight(0xffffff, 0x7096cb, 1.9));
  const light = new THREE.DirectionalLight(0xfff9ed, 2.8);
  light.position.set(2, 4, 3);
  scene.add(light);
  function camera(x, y, z) {
    const result = new THREE.PerspectiveCamera(34, 640 / 420, .001, 2);
    result.position.set(x, y, z);
    result.lookAt(0, .022, 0);
    return result;
  }
  const cameras = {'close-up': camera(0, .043, .14), 'three-quarter': camera(.099, .061, .099), gameplay: camera(.09, .075, .24)};
  let loaded, imports = 0, renders = 0, releases = 0, preview, lastRender;
  class ObservedLoader extends GLTFLoader {
    async parseAsync(...args) {
      imports++;
      loaded = await super.parseAsync(...args);
      return loaded;
    }
  }
  const runtime = {engine: 'THREEJS', buildSha256, packageSha256, inventory: Object.keys(input), read};
  const options = {THREE, GLTFLoader: ObservedLoader, runtime, cameras, diagnostics: {packageSha256, notes},
    render({actor, camera, frame}) {
      check(actor.parent === scene && cameras[frame.view] === camera, 'Rendered a different actor or camera.');
      renderer.render(scene, camera);
      check(renderer.info.render.calls >= 3 && !renderer.getContext().isContextLost(), 'Missing WebGL render.');
      renders++;
      lastRender = {render: renders, camera, frame};
    },
    releaseActor(value) {
      releases++;
      value.scene.traverse(node => {
        if (node.isMesh) { node.geometry.dispose(); node.material.dispose(); }
      });
    }};
  const gl = renderer.getContext(), extension = gl.getExtension('WEBGL_debug_renderer_info');
  const backend = extension ? gl.getParameter(extension.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER);
  const mutations = {};
  async function reject(name, changed, expected) {
    try {
      const unexpected = await openThreePerformanceReview(changed);
      await unexpected.dispose();
      throw new Error('Mutation accepted: ' + name);
    } catch (error) {
      check(expected.test(error.message), 'Unexpected rejection of ' + name + ': ' + error.message);
      mutations[name] = error.message;
    }
  }
  try {
    for (const file of Object.keys(input)) {
      const changed = {...runtime, read(name, limits) {
        const bytes = read(name, limits);
        if (file === name) bytes[bytes.length - 1] ^= 1;
        return bytes;
      }};
      await reject(file, {...options, runtime: changed}, /digest changed/);
    }
    await reject('wrongNoteSubject', {...options, diagnostics: {packageSha256: '0'.repeat(64), notes}}, /identify this exact package/);
    check(imports === 0, 'Substituted artifact reached the importer.');
    preview = await openThreePerformanceReview(options);
    check(loaded.scene === preview.actor && imports === 1 && preview.inspect().state === 'paused'
      && preview.inspect().tick === 0 && preview.inspect().audio === null, 'Unexpected initial review state.');
    scene.add(preview.actor);
    const resolve = threeGltfNodeResolver(loaded);
    const lower = resolve(lip.first.mesh.node, 0), upper = resolve(seal.first.mesh.node, 0), tooth = resolve(lip.teeth.node, 0);
    check(lower?.isMesh && upper?.isMesh && tooth?.isMesh && lower.name === 'LowerLip' && upper.name === 'UpperLip'
      && tooth.name === lip.teeth.name, 'The original glTF associations changed.');
    check(['Seal', 'Intrude', 'Labiodental'].every((name, i) => lower.morphTargetDictionary[name] === i), 'Unexpected morph routes.');
    function pose() {
      preview.actor.updateMatrixWorld(true);
      return {signedMeters: clearance(tooth, point(lower, lip.first)),
        sealMeters: point(upper, seal.first).distanceTo(point(lower, seal.second)),
        weights: [...lower.morphTargetInfluences]};
    }
    async function sample(tick) {
      const frame = await preview.seek(tick);
      check(frame.state === 'paused' && frame.tick === tick && frame.packageSha256 === packageSha256, 'Inexact sample seek.');
      return {tick, ...pose()};
    }
    const grid = [0];
    while (grid.at(-1) < 103200) {
      const frame = await preview.step(1);
      check(frame.tick > grid.at(-1) && grid.length < 140, 'Frame stepping did not progress.');
      grid.push(frame.tick);
    }
    const observations = [];
    for (const tick of ticks) observations.push(await sample(tick));
    await sample(52600);
    const {box: toothBox, faces: toothFaces} = toothSurface(tooth);
    const gapPoint = point(lower, lip.first);
    const distanceToFace = face => Math.abs(gapPoint[face.axis] - toothBox[face.side][face.axis]);
    const contactFace = [...toothFaces].sort((a, b) => distanceToFace(a) - distanceToFace(b))[0];
    const otherFace = toothFaces.find(face => face !== contactFace);
    const toothIndex = tooth.geometry.index;
    function rejectTooth(name, index, expected) {
      tooth.geometry.setIndex(index);
      try {
        try { pose(); } catch (error) {
          check(expected.test(error.message), 'Unexpected tooth mutation rejection: ' + error.message);
          mutations[name] = error.message;
          return;
        }
        throw new Error('Malformed indexed tooth qualified: ' + name);
      } finally { tooth.geometry.setIndex(toothIndex); }
    }
    const duplicate = toothIndex.clone();
    for (let i = 0; i < 3; i++) duplicate.setX(contactFace.triangles[1].offset + i, toothIndex.getX(contactFace.triangles[0].offset + i));
    rejectTooth('duplicateToothTriangle', duplicate, /Duplicate or overlapping tooth triangles/);
    const dropped = toothIndex.clone();
    for (const [i, face] of contactFace.triangles.entries()) {
      for (let j = 0; j < 3; j++) dropped.setX(face.offset + j, toothIndex.getX(otherFace.triangles[i].offset + j));
    }
    rejectTooth('droppedContactFace', dropped, /lost a closed cuboid face/);
    const contact = observations.find(row => row.tick === 52800);
    check(JSON.stringify(await sample(52800)) === JSON.stringify(contact), 'Reverse seek changed the contact pose.');
    const hold = lower.morphTargetInfluences[2];
    lower.morphTargetInfluences[2] = 0;
    const suppressed = pose();
    lower.morphTargetInfluences[2] = hold;
    check(suppressed.signedMeters > lip.maximumGap && contact.signedMeters <= lip.maximumGap, 'Detached morph escaped detection.');
    mutations.suppressedLabiodental = {tick: 52800, signedMeters: suppressed.signedMeters};
    const captures = {}, captureFrames = {};
    function captureFrame(view, tick, select = name => preview.selectView(name)) {
      const before = renders;
      const frame = select(view);
      check(lastRender?.render === before + 1 && renders === lastRender.render && lastRender.camera === cameras[view]
        && lastRender.frame === frame && frame.view === view && frame.tick === tick && frame.state === 'paused'
        && frame.packageSha256 === packageSha256, 'The requested camera and sample did not render a fresh frame.');
      return {view, tick, render: renders};
    }
    function rejectCapture(name, action) {
      try { action(); } catch (error) {
        check(/requested camera and sample/.test(error.message), 'Unexpected capture control rejection: ' + error.message);
        mutations[name] = error.message;
        return;
      }
      throw new Error('Incorrect capture qualified: ' + name);
    }
    rejectCapture('otherCameraCapture', () => captureFrame('close-up', 52800, () => preview.selectView('gameplay')));
    rejectCapture('wrongCaptureSample', () => captureFrame('close-up', 52801));
    for (const [name, tick] of captureTargets) {
      await sample(tick);
      for (const view of Object.keys(cameras)) {
        const label = name + '-' + view;
        captureFrames[label] = captureFrame(view, tick);
        const url = renderer.domElement.toDataURL('image/png');
        check(url.startsWith('data:image/png;base64,') && url.length <= 1024 * 1024, 'Missing or oversized canvas capture.');
        captures[label] = url.split(',')[1];
      }
    }
    const diagnostics = preview.diagnostics();
    await preview.dispose();
    check(releases === 1 && !loaded.scene.parent && preview.diagnostics().length === 0, 'The review leaked an actor or notes.');
    preview = null;
    return {backend, three: THREE.REVISION, renders, diagnostics, grid, observations, mutations, captures, captureFrames,
      toothSurface: {faces: toothFaces.length, triangles: toothFaces.reduce((sum, face) => sum + face.triangles.length, 0)}};
  } finally {
    if (preview) await preview.dispose();
    renderer.dispose();
    renderer.domElement.remove();
  }
}

function compareCase(item, observed, grid) {
  const samples = item.rows.map(row => {
    const position = observed.get(row.tick);
    const value = row.kind === 'lip-tooth-contact' ? position.signedMeters : position.sealMeters;
    const passed = value >= row.minimum && value <= row.maximum;
    const delta = Math.abs(value - row.value);
    assert.ok(delta <= toleranceMeters, 'Geometry differs at ' + row.tick + ' by ' + delta + ' m.');
    assert.equal(passed, row.passed, 'Contact verdict differs at ' + row.tick);
    return {window: row.window, tick: row.tick, blenderMeters: row.value, threeMeters: value, absoluteErrorMeters: delta, passed};
  });
  const transitions = item.events.map(event => {
    const track = samples.filter(row => row.window === event.window);
    const crossings = track.slice(1).flatMap((row, i) => row.passed !== track[i].passed && row.passed === (event.transition === 'close')
      ? [{beforeTick: track[i].tick, afterTick: row.tick}] : []);
    assert.deepEqual(crossings, [{beforeTick: event.earliestTick, afterTick: event.latestTick}], 'Transition bracket changed.');
    return {event: event.id, transition: event.transition, bracket: crossings[0],
      frameGridHit: grid.some(tick => tick >= Number(event.earliestTick) && tick <= Number(event.latestTick))};
  });
  return {samples, transitions, maxErrorMeters: Math.max(...samples.map(row => row.absoluteErrorMeters))};
}

function checkReview(fixture, result) {
  assert.equal(result.three, '180');
  assert.deepEqual(result.toothSurface, {faces: 6, triangles: 12});
  const captures = captureTargets.flatMap(([name, tick]) => views.map(view => [name + '-' + view, view, tick]));
  assert.deepEqual(Object.keys(result.captureFrames), captures.map(([label]) => label));
  let previousRender = 0;
  for (const [label, view, tick] of captures) {
    const frame = result.captureFrames[label];
    assert.deepEqual(frame, {view, tick, render: frame.render});
    assert.ok(Number.isInteger(frame.render) && frame.render > previousRender && frame.render <= result.renders);
    previousRender = frame.render;
  }
  for (const name of ['duplicateToothTriangle', 'droppedContactFace', 'otherCameraCapture', 'wrongCaptureSample'])
    assert.equal(typeof result.mutations[name], 'string');
  assert.deepEqual(result.diagnostics, fixture.input.notes);
  assert.deepEqual(result.grid, Array.from({length: 130}, (_, i) => Math.min(103200, Math.round(i * 24000 * 1001 / 30000))));
  assert.deepEqual(result.observations.map(row => row.tick), fixture.input.ticks);
  const observed = new Map(result.observations.map(row => [String(row.tick), row]));
  const controls = fixture.curves.channels.map(({id, target, keys}) => {
    const binding = fixture.bindings.channels.find(channel => channel.id === id);
    assert.ok(binding && binding.node === fixture.input.lip.first.mesh.node
      && binding.name === target.name && target.object === 'LowerLip');
    const authored = new Map(keys.map(key => [key.tick, key.value]));
    assert.equal(authored.size, keys.length);
    const maxError = Math.max(...Array.from(observed, ([tick, pose]) => {
      assert.ok(Number.isFinite(authored.get(tick)));
      return Math.abs(pose.weights[binding.targetIndex] - authored.get(tick));
    }));
    assert.ok(maxError <= .0001, 'Imported morph weight diverged from ' + id);
    return {id, name: target.name, index: binding.targetIndex, samples: observed.size, maxError};
  });
  assert.deepEqual(controls.map(item => item.name).sort(), ['Intrude', 'Labiodental', 'Seal']);
  const proof = Object.fromEntries(fixture.cases.map(item => [item.name, compareCase(item, observed, result.grid)]));
  assert.ok(proof.labiodental.transitions.every(item => !item.frameGridHit),
    'The diagnostic fixture requires contacts that can be missed by regular scene frame stepping.');
  const changed = structuredClone(fixture.cases[0]);
  changed.rows[2].value = .01;
  assert.throws(() => compareCase(changed, observed, result.grid), /Geometry differs/);
  const shifted = structuredClone(fixture.cases[0]);
  shifted.events[0].earliestTick = String(Number(shifted.events[0].earliestTick) + 1);
  assert.throws(() => compareCase(shifted, observed, result.grid), /Transition bracket changed/);
  result.mutations.wrongDistanceRejected = true;
  result.mutations.offByOneBracketRejected = true;
  return {controls, proof};
}

function lockedArchive(file, pin, read) {
  const compressed = read(file, 16 * mib);
  assert.equal('sha512-' + createHash('sha512').update(compressed).digest('base64'), pin.integrity,
    'The dependency archive does not match package-lock.json integrity.');
  const archive = gunzipSync(compressed, {maxOutputLength: 64 * mib});
  const entries = new Map();
  const text = bytes => bytes.toString('ascii').replace(/\0.*$/s, '');
  const octal = bytes => {
    const value = text(bytes).trim();
    assert.match(value, /^[0-7]+$/);
    return Number.parseInt(value, 8);
  };
  for (let offset = 0; offset + 512 <= archive.length;) {
    const header = archive.subarray(offset, offset + 512);
    if (!header.some(Boolean)) {
      assert.ok(archive.length - offset >= 1024 && !archive.subarray(offset).some(Boolean), 'Malformed dependency archive end.');
      return entries;
    }
    assert.equal(text(header.subarray(257, 263)), 'ustar');
    assert.ok(header[156] === 48 || header[156] === 0, 'Dependency archive may contain only regular files.');
    const name = text(header.subarray(0, 100)), prefix = text(header.subarray(345, 500));
    const member = prefix ? prefix + '/' + name : name;
    assert.ok(member.startsWith('package/') && /^[A-Za-z0-9_.@/-]+$/.test(member)
      && member.split('/').every(item => item && item !== '.' && item !== '..'), 'Invalid dependency archive path.');
    const relative = member.slice(8), size = octal(header.subarray(124, 136)), start = offset + 512;
    assert.ok(size <= 8 * mib && start + size <= archive.length && entries.size < 2048 && !entries.has(relative),
      'Dependency archive inventory exceeds its bounds.');
    entries.set(relative, archive.subarray(start, start + size));
    offset = start + Math.ceil(size / 512) * 512;
  }
  throw new Error('Missing bounded dependency archive end.');
}

function closedInventory(folder, members, label) {
  const names = new Set(members), directories = new Set();
  for (const relative of names) {
    assert.ok(typeof relative === 'string' && /^[A-Za-z0-9_.@/-]+$/.test(relative)
      && relative.split('/').every(part => part && part !== '.' && part !== '..'), 'Invalid member in ' + label);
    for (let parent = path.posix.dirname(relative); parent !== '.'; parent = path.posix.dirname(parent)) directories.add(parent);
  }
  function visit(relative) {
    for (const entry of readdirSync(path.join(folder, relative), {withFileTypes: true})) {
      const name = relative ? relative + '/' + entry.name : entry.name;
      if (entry.isDirectory() && !entry.isSymbolicLink() && directories.has(name)) visit(name);
      else assert.ok(entry.isFile() && !entry.isSymbolicLink() && names.delete(name), 'Unexpected physical member in ' + label + ': ' + name);
    }
  }
  assert.equal(realpathSync(folder), folder);
  visit('');
  assert.equal(names.size, 0, 'Missing member in ' + label);
}

function installedPackage(folder, archive, guardedRead) {
  function read(name) {
    assert.ok(archive.has(name), 'Dependency file is absent from the exact locked archive: ' + name);
    const expected = archive.get(name);
    const file = path.join(folder, name);
    if (expected.length === 0) {
      const stat = lstatSync(file);
      assert.ok(realpathSync(file) === file && stat.isFile() && stat.size === 0, 'Dependency file differs from the locked archive: ' + name);
      return expected;
    }
    const actual = guardedRead(file, expected.length);
    assert.ok(actual.equals(expected), 'Dependency file differs from the locked archive: ' + name);
    return actual;
  }
  function closed() {
    closedInventory(folder, archive.keys(), 'installed dependency');
    return digest(Buffer.from(JSON.stringify([...archive.keys()].sort().map(name => [name, digest(read(name))]))));
  }
  return {read, closed};
}

function verifiedBuild(options, catalogue, hashes, read) {
  const receipt = options['build-receipt'];
  assert.equal(path.basename(receipt), 'build-info.json');
  const bytes = read(receipt, mib);
  assert.equal(digest(bytes), options['build-receipt-sha256'], 'The Bubo build receipt does not match its independently supplied digest.');
  const {schemaVersion, sourceRevision, sourceDirty, capabilities} = json(bytes);
  assert.equal(schemaVersion, 'bubo-build/v1');
  assert.match(sourceRevision, /^[a-f0-9]{40}$/);
  assert.equal(sourceDirty, false, 'The Bubo build receipt must attest a clean producer.');
  assert.equal(capabilities.schemaVersion, 'bubo-capabilities/v1');
  assert.deepEqual(capabilities.apiVersions, [2]);
  assert.equal(capabilities.performance.schemaVersions.morphGeometry, 'bubo-performance-morph-geometry/v1');
  const build = capabilities.build;
  assert.equal(build.resourceCatalogSha256, catalogue);
  const launch = Object.entries(build.launch), assemblies = Object.entries(build.assemblies);
  const apphost = process.platform === 'win32' ? 'bubo.exe' : 'bubo';
  assert.deepEqual(Object.keys(build.launch).sort(), ['bubo.deps.json', 'bubo.runtimeconfig.json', apphost].sort());
  assert.ok(assemblies.length > 0 && assemblies.length <= 128 && assemblies.every(([name]) => /^[A-Za-z0-9_.-]+\.dll$/.test(name)));
  assert.equal(build.cliSha256, build.assemblies['bubo.dll']);
  const directory = path.dirname(receipt);
  assert.deepEqual(readdirSync(directory, {withFileTypes: true})
    .filter(entry => /\.(dll|so|dylib|exe)$/i.test(entry.name) || ['bubo', 'bubo.deps.json', 'bubo.runtimeconfig.json'].includes(entry.name))
    .map(entry => entry.name).sort(), [...assemblies, ...launch].map(([name]) => name).sort(),
  'The Bubo runtime has an unexpected or missing executable inventory member.');
  for (const [name, sha256] of [...assemblies, ...launch, ['resources/catalog.json', catalogue]]) {
    assert.ok(isDigest(sha256));
    assert.equal(digest(read(path.join(directory, name), 32 * mib)), sha256, 'Bubo executable inventory differs: ' + name);
  }
  const catalogueFiles = Object.entries(hashes);
  assert.ok(catalogueFiles.length > 0 && catalogueFiles.length <= 1024
    && catalogueFiles.every(([name, sha256]) => name.startsWith('resources/') && isDigest(sha256)));
  closedInventory(path.join(directory, 'resources'), ['catalog.json', ...catalogueFiles.map(([name]) => name.slice(10))],
    'Bubo runtime resources');
  for (const [name, sha256] of catalogueFiles) {
    assert.equal(digest(read(path.join(directory, name), 4 * mib)), sha256, 'Bubo runtime resource differs: ' + name);
  }
  return {receiptSha256: options['build-receipt-sha256'], sourceRevision, resourceCatalogSha256: catalogue,
    runtimeBuildSha256: digest(Buffer.from(JSON.stringify(build))), assemblies: assemblies.length, launchFiles: launch.length,
    resources: catalogueFiles.length};
}

function dependencies(options, protect) {
  const read = (file, limit) => bounded(file, limit, true, {protect});
  const lock = json(read(path.join(root, 'package-lock.json'), 65536));
  const threePin = lock.packages['node_modules/three'], playwrightPin = lock.packages['node_modules/playwright-core'];
  const threeFilesOnDisk = installedPackage(options.three, lockedArchive(options['three-archive'], threePin, read), read);
  const playwrightDirectory = path.dirname(options.playwright);
  assert.equal(options.playwright, path.join(playwrightDirectory, 'index.mjs'));
  const playwrightFilesOnDisk = installedPackage(playwrightDirectory, lockedArchive(options['playwright-archive'], playwrightPin, read), read);
  const three = json(threeFilesOnDisk.read('package.json'));
  const playwright = json(playwrightFilesOnDisk.read('package.json'));
  assert.equal(three.name, 'three');
  assert.equal(playwright.name, 'playwright-core');
  for (const pkg of [three, playwright]) assert.equal(pkg.version, lock.packages['node_modules/' + pkg.name].version);
  const routes = new Map([['/', Buffer.from('<!DOCTYPE html><meta charset="utf-8"><link rel="icon" href="data:,">'
    + '<script type="importmap">{"imports":{"three":"/three/build/three.module.js"}}</script><body></body>')]]);
  const engine = createHash('sha256');
  for (const name of threeFiles) {
    const bytes = threeFilesOnDisk.read(name);
    routes.set('/three/' + name, bytes);
    engine.update(name).update('\0').update(bytes).update('\0');
  }
  const catalog = read(path.join(root, 'resources/catalog.json'), mib);
  const compiledCatalogue = /public const string ExpectedSha256 = "([a-f0-9]{64})";/.exec(
    read(path.join(root, 'src/Bubo.Cli/RuntimeCatalog.cs'), 65536).toString('utf8'))?.[1];
  assert.equal(digest(catalog), compiledCatalogue, 'The observed Bubo catalogue differs from its compiled pin.');
  const hashes = json(catalog).files;
  for (const name of engineFiles) {
    const file = 'resources/model-to-performance/engines/' + name;
    const bytes = read(path.join(root, file), mib);
    assert.equal(digest(bytes), hashes[file], 'Bubo review module differs from its catalogue.');
    routes.set('/engines/' + name, bytes);
  }
  const producerBuild = verifiedBuild(options, compiledCatalogue, hashes, read);
  const playwrightInventorySha256 = playwrightFilesOnDisk.closed();
  function verifyBrowser() {
    assert.equal(digest(read(options.browser, 256 * mib)), options['browser-sha256'],
      'The selected browser executable differs from its independently supplied digest.');
  }
  verifyBrowser();
  return {routes, verifyBrowser, verifyPlaywright() { assert.equal(playwrightFilesOnDisk.closed(), playwrightInventorySha256); }, identity: {
    buildSha256: engine.digest('hex'), resourceCatalogSha256: compiledCatalogue, three: three.version, playwright: playwright.version,
    threeArchiveIntegrity: threePin.integrity, playwrightArchiveIntegrity: playwrightPin.integrity,
    playwrightEntrySha256: digest(playwrightFilesOnDisk.read('index.mjs')), playwrightInventorySha256,
    browserSha256: options['browser-sha256'], producerBuild,
    fixtureSha256: digest(read(import.meta.filename, mib)), node: process.version,
    markerFiles: Object.fromEntries(['performance-contact-timing-markers.json', 'performance-lip-tooth-timing-markers.json']
      .map(name => [name, digest(read(path.join(import.meta.dirname, 'fixtures', name), 65536))])),
    served: Object.fromEntries([...routes].map(([url, bytes]) => [url, digest(bytes)]))
  }};
}

async function browserReview(options, input, dependencies) {
  dependencies.verifyPlaywright();
  const {chromium} = await import(pathToFileURL(options.playwright).href);
  dependencies.verifyBrowser();
  const server = await chromium.launchServer({host: '127.0.0.1', executablePath: options.browser, headless: true,
    timeout: 20000, args: ['--disable-background-networking', '--no-first-run']});
  const child = server.process();
  const closed = child.exitCode !== null || child.signalCode !== null
    ? Promise.resolve() : new Promise(resolve => child.once('close', resolve));
  let browser;
  try {
    return await browserDeadline(async () => {
      browser = await chromium.connect(server.wsEndpoint(), {timeout: 5000});
      const context = await browser.newContext({serviceWorkers: 'block', acceptDownloads: false, viewport: {width: 720, height: 500}});
      // Playwright fulfills this reserved origin in memory. No HTTP server or package download routes.
      const origin = 'https://contact-review.invalid';
      const errors = [], served = new Set();
      const invalid = message => { if (errors.length < 4) errors.push(String(message).slice(0, 512)); };
      let requests = 0;
      await context.route('**/*', route => {
        const request = route.request(), url = new URL(request.url());
        const bytes = dependencies.routes.get(url.pathname);
        if (++requests > 24 || request.method() !== 'GET' || url.href !== origin + url.pathname || !bytes) {
          invalid('Unexpected browser resource request.');
          return route.abort();
        }
        served.add(url.pathname);
        return route.fulfill({status: 200, contentType: url.pathname === '/' ? 'text/html' : 'text/javascript', body: bytes});
      });
      await context.routeWebSocket(/.*/, socket => { invalid('Unexpected WebSocket.'); return socket.close(); });
      const page = await context.newPage();
      page.on('pageerror', invalid);
      await page.goto(origin + '/', {timeout: 12000});
      const result = await page.evaluate(exercise, {...input, buildSha256: dependencies.identity.buildSha256});
      assert.deepEqual(errors, []);
      assert.equal(served.size, dependencies.routes.size);
      assert.equal(context.pages().length, 1);
      await context.close();
      return {...result, browserVersion: browser.version()};
    }, 45000, 'Rendered contact review');
  } finally {
    try {
      await browserDeadline(async () => {
        await browser?.close();
        await server.close();
        await closed;
      }, 8000, 'Browser shutdown');
    } catch (error) {
      try {
        await browserDeadline(async () => {
          await server.kill();
          await closed;
        }, 5000, 'Browser owned process tree retirement');
      } catch (killError) {
        throw new AggregateError([error, killError], 'Could not verify browser shutdown and retirement.');
      }
      throw error;
    }
  }
}

function saveCaptures(directory, captures) {
  const saved = {};
  for (const view of views) {
    for (const [label] of captureTargets) {
      const name = label + '-' + view;
      const data = captures[name];
      assert.ok(typeof data === 'string' && data.length <= mib);
      const png = Buffer.from(data, 'base64');
      assert.ok(png.length > 1000 && png.toString('base64') === data
        && png.subarray(0, 16).toString('hex') === '89504e470d0a1a0a0000000d49484452'
        && png.readUInt32BE(16) === 640 && png.readUInt32BE(20) === 420);
      writeFileSync(path.join(directory, name + '.png'), png, {flag: 'wx'});
      saved[name] = digest(png);
    }
    assert.notEqual(saved['gap-' + view], saved['contact-' + view]);
  }
  return saved;
}

const keys = ['summary', 'summary-sha256', 'protected-wav-bytes', 'build-receipt', 'build-receipt-sha256', 'three', 'three-archive',
  'playwright', 'playwright-archive', 'browser', 'browser-sha256', 'evidence'];
const worker = process.platform === 'win32' && process.argv.length === 3 && process.argv[2] === '--owned-worker';
const args = worker ? await ownedArguments() : process.argv.slice(2);
const {values: options} = parseArgs({args, options: Object.fromEntries(keys.map(name => [name, {type: 'string'}]))});
assert.ok(keys.every(key => options[key]) && ['summary-sha256', 'build-receipt-sha256', 'browser-sha256'].every(key => isDigest(options[key]))
  && /^[1-9][0-9]{0,6}$/.test(options['protected-wav-bytes']), 'Supply the exact fixture, runtime build and browser digests, locked package archives and a fresh evidence directory.');

async function review() {
  const protectedBytes = BigInt(options['protected-wav-bytes']);
  assert.ok(protectedBytes <= BigInt(mib), 'Protected fixture WAV size exceeds its bound.');
  for (const key of ['summary', 'evidence']) options[key] = path.resolve(options[key]);
  const fixtureInputs = path.dirname(options.summary);
  assert.equal(path.basename(fixtureInputs), 'contact-inputs');
  assert.equal(path.basename(options.summary), 'contact-review.json');
  const media = protectedMedia(path.dirname(fixtureInputs), protectedBytes);
  for (const key of ['build-receipt', 'three', 'three-archive', 'playwright', 'playwright-archive', 'browser']) options[key] = realpathSync(options[key]);
  const tools = dependencies(options, media.protect);
  const fixture = await loadFixture(options.summary, options['summary-sha256'], protectedBytes, media, tools.identity.producerBuild);
  const parent = path.dirname(options.evidence);
  assert.equal(realpathSync(parent), parent);
  for (const input of [fixture.directory, options.three, ...['build-receipt', 'three-archive', 'playwright', 'playwright-archive', 'browser']
    .map(name => path.dirname(options[name]))]) {
    const relative = path.relative(input, options.evidence);
    assert.ok(path.isAbsolute(relative) || relative === '..' || relative.startsWith('..' + path.sep),
      'Keep new review evidence outside fixture and tool directories.');
  }
  const source = await qualificationSource(root);
  mkdirSync(options.evidence);
  const protectedRead = checkProtectedReader(options.evidence, protectedBytes);
  const result = await browserReview(options, fixture.input, tools);
  const {controls, proof} = checkReview(fixture, result);
  assert.deepEqual(dependencies(options, media.protect).identity, tools.identity);
  assert.deepEqual(await qualificationSource(root), source);
  fixture.recheck();
  const captures = saveCaptures(options.evidence, result.captures);
  delete result.captures;
  const report = {schemaVersion: 'bubo-rendered-contact-review/v1', ...source,
    scope: 'Synthetic directed take, paused sample seeks and fixture cameras. No audio or game-device qualification.',
    producer: fixture.evidence, tools: tools.identity, toleranceMeters, protectedRead, controls, result, proof, captures};
  const bytes = Buffer.from(JSON.stringify(report, null, 2) + '\n');
  assert.ok(bytes.length <= mib);
  return bytes;
}

// A worker may return candidate bytes, but only the outside process can accept them.
const bytes = process.platform === 'win32' && !worker ? ownedContactReview(import.meta.filename, args) : await review();
if (worker) {
  process.stdout.write(bytes.toString('base64') + '\n');
} else {
  assert.ok(bytes.length > 0 && bytes.length <= mib);
  const {result, proof} = json(bytes);
  writeFileSync(path.join(options.evidence, 'review.json'), bytes, {flag: 'wx'});
  console.log(JSON.stringify({file: 'review.json', sha256: digest(bytes), uniqueTicks: result.observations.length,
    cases: Object.fromEntries(Object.entries(proof).map(([name, item]) => [name, {
      samples: item.samples.length, transitions: item.transitions.length, maxErrorMeters: item.maxErrorMeters
    }]))}));
}
