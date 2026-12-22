import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {readFile, mkdir, readdir, writeFile, realpath} from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {readPerformancePackage} from '../resources/model-to-performance/engines/performance-package.mjs';
import {browserDeadline, qualificationSource, retireQualification} from './performance-web-browser-lifecycle.mjs';

const [portable, expectedPackage, babylonModules, phaser, automationModules, executable, output, target = 'both'] = process.argv.slice(2);
if (!portable || !/^[a-f0-9]{64}$/.test(expectedPackage ?? '') || !babylonModules || !phaser
  || !automationModules || !executable || !output || !['babylon', 'phaser', 'both'].includes(target)) {
  throw new Error('Usage: test-performance-web-browser.mjs PORTABLE PACKAGE_SHA256 BABYLON_NODE_MODULES PHASER_PACKAGE PLAYWRIGHT_NODE_MODULES BROWSER_EXECUTABLE NEW_EVIDENCE_DIRECTORY [babylon|phaser|both]');
}
const worktree = path.resolve(import.meta.dirname, '..');
const source = await qualificationSource(worktree);
assert.match(source.revision, /^[a-f0-9]{40}$/);
const engines = path.join(worktree, 'resources/model-to-performance/engines');
const modules = path.resolve(babylonModules, '@babylonjs');
const {chromium} = await import(pathToFileURL(path.resolve(automationModules, 'playwright-core/index.mjs')));
const browserPath = await realpath(executable);
const evidence = path.resolve(output);
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const read = async file => readFile(file);
const routes = new Map();
const packages = new Map();
function serve(route, bytes, contentType) {
  routes.set(route, {bytes, contentType});
}
const scriptType = 'text/javascript;charset=utf-8', jsonType = 'application/json';
const receiverFiles = ['babylonjs-performance.mjs', 'phaserjs-performance.mjs', 'performance-clock.mjs',
  'performance-package.mjs', 'web-audio-performance.mjs'];
const browserPage = 'performance-web-browser-page.mjs';
const fixtureFiles = [path.basename(import.meta.filename), browserPage, 'performance-web-browser-lifecycle.mjs'];
const fixtureSource = new Map(await Promise.all(fixtureFiles.map(async name =>
  [name, await read(path.join(import.meta.dirname, name))])));
for (const name of receiverFiles) {
  serve('/engines/' + name, await read(path.join(engines, name)), scriptType);
}
const inventory = ['bindings.json', 'package.json', 'performance.glb'];
const entries = await readdir(portable, {withFileTypes: true});
assert.ok(entries.every(entry => entry.isFile()), 'The exact portable fixture must contain only regular files.');
assert.deepEqual(entries.map(entry => entry.name).sort(), inventory, 'The exact portable fixture inventory changed.');
for (const name of inventory) {
  serve('/asset/' + name, await read(path.join(portable, name)), name.endsWith('.json') ? jsonType : 'model/gltf-binary');
}
const packageSha256 = sha(routes.get('/asset/package.json').bytes);
assert.equal(packageSha256, expectedPackage, 'The fixture package must match its trusted digest.');
const {sealed: silentPackage, bindings} = await readPerformancePackage({
  inventory, packageSha256, read: async name => routes.get('/asset/' + name).bytes
});
assert.deepEqual(silentPackage.clock, {rate: 24000, length: '48000'}, 'Provide the standard two-second Blender rig fixture.');
assert.equal(silentPackage.audio ?? null, null, 'Provide the unvoiced fixture as the source of the diagnostic package.');
assert.equal(bindings.bodyClip, 'ForgeIdle', 'The portable source must retain the independent ForgeIdle body clip.');
for (const name of ['core', 'loaders']) {
  const packageBytes = await read(path.join(modules, name, 'package.json'));
  packages.set('@babylonjs/' + name, JSON.parse(packageBytes).version);
}
packages.set('phaser', JSON.parse(await read(path.join(phaser, 'package.json'))).version);
serve('/phaser.js', await read(path.join(phaser, 'dist/phaser.min.js')), scriptType);
serve('/page.mjs', fixtureSource.get(browserPage), scriptType);
function diagnosticWave(rate, frames, start, end) {
  const wave = Buffer.alloc(44 + frames * 2);
  wave.write('RIFF', 0);
  wave.writeUInt32LE(wave.length - 8, 4);
  wave.write('WAVEfmt ', 8);
  wave.writeUInt32LE(16, 16);
  wave.writeUInt16LE(1, 20);
  wave.writeUInt16LE(1, 22);
  wave.writeUInt32LE(rate, 24);
  wave.writeUInt32LE(rate * 2, 28);
  wave.writeUInt16LE(2, 32);
  wave.writeUInt16LE(16, 34);
  wave.write('data', 36);
  wave.writeUInt32LE(wave.length - 44, 40);
  for (let frame = start; frame < end; frame++)
    wave.writeInt16LE(Math.round(3000 * Math.sin(2 * Math.PI * 220 * frame / rate)), 44 + frame * 2);
  return wave;
}
const wave = diagnosticWave(48000, 101000, 2400, 98400);
serve('/diagnostic.wav', wave, 'audio/wav');
const babylonWave = diagnosticWave(24000, 50500, 1200, 49200);
const babylonPackage = Buffer.from(JSON.stringify({...silentPackage,
  audio: {assetId: 'fixture-babylon-220hz', playableStart: '1200', playableEnd: '49200'}}));
serve('/babylon-diagnostic.wav', babylonWave, 'audio/wav');
serve('/babylon-audio-package.json', babylonPackage, jsonType);
await mkdir(evidence);
serve('/', Buffer.from(`<!doctype html><html lang="en"><meta charset="utf-8">
  <meta id="package-digest" content="${packageSha256}">
  <meta id="babylon-audio-digest" content="${sha(babylonPackage)}">
  <title>Performance engine fixture</title>
  <script type="importmap">{"imports":{"@babylonjs/core/":"/vendor/core/","@babylonjs/loaders/":"/vendor/loaders/"}}</script>
  <script src="/phaser.js"></script>
  <button id="run" type="button" disabled>Run fixture</button>
  <canvas id="babylon" width="640" height="360"></canvas><div id="phaser"></div>
  <script type="module" src="/page.mjs"></script></html>`), 'text/html;charset=utf-8');

const served = new Map();
const vendorPath = /^\/vendor\/(core|loaders)\/([A-Za-z0-9._/-]+\.js)$/;
const vendor = url => {
  const match = vendorPath.exec(url);
  return match && !match[2].split('/').some(part => !part || part === '.' || part === '..') ? match : null;
};
const server = http.createServer({requestTimeout: 10000, headersTimeout: 5000}, async (request, response) => {
  try {
    if (request.method !== 'GET') return response.writeHead(405).end();
    const url = new URL(request.url, 'http://127.0.0.1').pathname;
    let selected = routes.get(url);
    const dependency = vendor(url);
    if (!selected && dependency) {
      const bytes = await read(path.join(modules, dependency[1], dependency[2]));
      selected = {bytes, contentType: scriptType};
    }
    if (!selected) return response.writeHead(404).end();
    served.set(url, sha(selected.bytes));
    response.writeHead(200, {
      'Content-Type': selected.contentType, 'Content-Length': selected.bytes.length, 'Cache-Control': 'no-store'
    }).end(selected.bytes);
  } catch (error) {
    console.error(error);
    response.writeHead(500).end();
  }
});
await new Promise((resolve, reject) => {
  server.once('error', reject);
  server.listen(0, '127.0.0.1', resolve);
});
const origin = 'http://127.0.0.1:' + server.address().port;
let browser, browserServer, report, result;
try {
  browserServer = await chromium.launchServer({host: '127.0.0.1', executablePath: browserPath, headless: true, timeout: 30000,
    args: ['--disable-background-networking', '--no-first-run']});
  browser = await chromium.connect(browserServer.wsEndpoint(), {timeout: 10000});
  result = await browserDeadline(async () => {
    const context = await browser.newContext({viewport: {width: 820, height: 720}, serviceWorkers: 'block'});
    const blocked = [];
    await context.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin === origin && (routes.has(url.pathname) || vendor(url.pathname))) return route.continue();
      blocked.push(url.href);
      return route.abort();
    });
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(String(error)));
    page.on('console', message => {
      if (message.type() === 'error') console.error('browser:', message.text());
    });
    await page.goto(origin + '/?engine=' + target, {timeout: 30000});
    await page.getByRole('button', {name: 'Run fixture'}).click({timeout: 30000});
    await page.waitForFunction(() => Boolean(window.performanceProof), null, {timeout: 60000});
    const proof = await page.evaluate(() => window.performanceProof);
    assert.equal(proof.error, undefined, proof.error);
    assert.deepEqual(errors, []);
    assert.deepEqual(blocked, []);
    return proof;
  }, 120000, 'Browser playback scenario');
  const imageDigests = {};
  for (const [filename, uri] of Object.entries(result.images)) {
    assert.match(filename, /^(babylon|phaser)-[a-z]+\.png$/);
    assert.match(uri, /^data:image\/png;base64,/);
    const bytes = Buffer.from(uri.split(',')[1], 'base64');
    imageDigests[filename] = sha(bytes);
    await writeFile(path.join(evidence, filename), bytes, {flag: 'wx'});
  }
  delete result.images;
  report = {
    ...source,
    browserVersion: browser.version(), browserBinarySha256: sha(await read(browserPath)),
    os: {platform: os.platform(), release: os.release(), architecture: os.arch()},
    engineVersions: Object.fromEntries(packages), packageSha256,
    sourcePackage: {bindings: silentPackage.bindings, glb: silentPackage.glb, bodyClip: bindings.bodyClip},
    ...result, imageDigests,
    fixtureSha256: Object.fromEntries([...fixtureSource].map(([name, bytes]) => [name, sha(bytes)])),
    served: Object.fromEntries([...served].sort(([a], [b]) => a.localeCompare(b))),
    qualification: 'synthetic browser playback on this workstation'
  };
  const snapshot = path.join(evidence, 'portable');
  await mkdir(snapshot);
  for (const name of inventory)
    await writeFile(path.join(snapshot, name), routes.get('/asset/' + name).bytes, {flag: 'wx'});
  const receiverSource = path.join(evidence, 'receiver-source');
  await mkdir(receiverSource);
  for (const name of receiverFiles) {
    const bytes = routes.get('/engines/' + name).bytes;
    assert.equal(served.get('/engines/' + name), sha(bytes), 'The browser did not load the exact receiver source.');
    await writeFile(path.join(receiverSource, name), bytes, {flag: 'wx'});
  }
  const sourceSnapshot = path.join(evidence, 'fixture-source');
  await mkdir(sourceSnapshot);
  assert.equal(served.get('/page.mjs'), sha(fixtureSource.get(browserPage)), 'The browser did not load the exact fixture page.');
  for (const [name, bytes] of fixtureSource)
    await writeFile(path.join(sourceSnapshot, name), bytes, {flag: 'wx'});
  if (result.babylon) {
    await writeFile(path.join(evidence, 'babylon-audio-package.json'), babylonPackage, {flag: 'wx'});
    await writeFile(path.join(evidence, 'babylon-diagnostic.wav'), babylonWave, {flag: 'wx'});
  }
  if (result.phaser) {
    await writeFile(path.join(evidence, 'diagnostic.wav'), wave, {flag: 'wx'});
    await writeFile(path.join(evidence, 'phaser-atlas-handoff.json'), JSON.stringify(result.phaser.atlas, null, 2) + '\n', {flag: 'wx'});
    await writeFile(path.join(evidence, 'phaser-atlas-frames.json'), JSON.stringify(result.phaser.atlasTexture, null, 2) + '\n', {flag: 'wx'});
  }
} finally {
  await retireQualification(server, browser, browserServer);
}
await writeFile(path.join(evidence, 'qualification.json'), JSON.stringify(report, null, 2) + '\n', {flag: 'wx'});
console.log(JSON.stringify({evidence, browser: report.browserVersion, versions: report.engineVersions,
  babylonRenderer: result.babylon?.renderer, phaserRenderer: result.phaser?.renderer}));
