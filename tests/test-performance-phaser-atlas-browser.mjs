import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {mkdir, readFile, realpath, writeFile} from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {loadUnvoicedFixture} from './performance-web-browser-input.mjs';
import {browserDeadline, qualificationSource, retireQualification} from './performance-web-browser-lifecycle.mjs';

const [portable, packageSha256, modules, phaser, playwright, executable, output] = process.argv.slice(2);
if (!portable || !/^[a-f0-9]{64}$/.test(packageSha256 ?? '') || !modules || !phaser || !playwright || !executable || !output)
  throw new Error('Usage: test-performance-phaser-atlas-browser.mjs PORTABLE PACKAGE_SHA256 THREE_NODE_MODULES PHASER_PACKAGE PLAYWRIGHT_NODE_MODULES BROWSER NEW_EVIDENCE_DIRECTORY');

const worktree = path.resolve(import.meta.dirname, '..');
const evidence = path.resolve(output);
const engines = path.join(worktree, 'resources/model-to-performance/engines');
const source = await qualificationSource(worktree);
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const {artifacts, sealed} = await loadUnvoicedFixture(portable, packageSha256);
const executablePath = await realpath(executable);
const {chromium} = await import(pathToFileURL(path.resolve(playwright, 'playwright-core/index.mjs')));
const javascript = 'text/javascript;charset=utf-8';
const routes = new Map();
async function serve(url, file, type = javascript) {
  routes.set(url, {bytes: await readFile(file), type});
}

const fixture = 'performance-phaser-atlas-browser-page.mjs';
for (const name of ['phaserjs-atlas.mjs', 'phaserjs-performance.mjs', 'threejs-performance.mjs',
  'performance-package.mjs', 'performance-clock.mjs']) {
  await serve('/engines/' + name, path.join(engines, name));
}
for (const name of ['build/three.module.js', 'build/three.core.js', 'examples/jsm/loaders/GLTFLoader.js',
  'examples/jsm/utils/BufferGeometryUtils.js']) {
  await serve('/three/' + name, path.resolve(modules, 'three', name));
}
await serve('/phaser.js', path.resolve(phaser, 'dist/phaser.min.js'));
await serve('/page.mjs', path.join(import.meta.dirname, fixture));
for (const [name, bytes] of artifacts) {
  routes.set('/asset/' + name, {bytes, type: name.endsWith('.json') ? 'application/json' : 'model/gltf-binary'});
}
const html = `<!doctype html><html lang="en"><meta charset="utf-8">
  <meta id="package-digest" content="${packageSha256}"><title>Phaser baked atlas qualification</title>
  <script type="importmap">{"imports":{"three":"/three/build/three.module.js"}}</script>
  <script src="/phaser.js"></script><button id="run" type="button" disabled>Run fixture</button>
  <script type="module" src="/page.mjs"></script></html>`;
routes.set('/', {bytes: Buffer.from(html), type: 'text/html;charset=utf-8'});

await mkdir(evidence);
const served = new Map();
const server = http.createServer({requestTimeout: 10000, headersTimeout: 5000}, (request, response) => {
  const selected = request.method === 'GET' && routes.get(request.url);
  if (!selected) return response.writeHead(404).end();
  served.set(request.url, sha256(selected.bytes));
  response.writeHead(200, {'Content-Type': selected.type, 'Content-Length': selected.bytes.length, 'Cache-Control': 'no-store'});
  response.end(selected.bytes);
});
await new Promise((resolve, reject) => {
  server.once('error', reject);
  server.listen(0, '127.0.0.1', resolve);
});

let browser, owned, proof, browserVersion;
try {
  const origin = 'http://127.0.0.1:' + server.address().port;
  owned = await chromium.launchServer({host: '127.0.0.1', executablePath, headless: true, timeout: 30000,
    args: ['--disable-background-networking', '--no-first-run']});
  browser = await chromium.connect(owned.wsEndpoint(), {timeout: 10000});
  browserVersion = browser.version();
  proof = await browserDeadline(async () => {
    const context = await browser.newContext({viewport: {width: 820, height: 640}, serviceWorkers: 'block'});
    const blocked = [];
    await context.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin === origin && routes.has(url.pathname)) return route.continue();
      blocked.push(url.href);
      return route.abort();
    });
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(String(error)));
    await page.goto(origin, {timeout: 30000});
    await page.getByRole('button', {name: 'Run fixture'}).click({timeout: 30000});
    await page.waitForFunction(() => Boolean(window.performanceProof), null, {timeout: 60000});
    const result = await page.evaluate(() => window.performanceProof);
    assert.equal(result.error, undefined, result.error);
    assert.deepEqual(blocked, []);
    assert.deepEqual(errors, []);
    return result;
  }, 120000, 'Browser atlas baking and playback');
} finally {
  await retireQualification(server, browser, owned);
}

const {images: encodedImages, ...observed} = proof;
const images = {};
for (const [name, uri] of Object.entries(encodedImages)) {
  assert.match(name, /^phaser-(atlas|neutral|peak|interrupted)\.png$/);
  assert.match(uri, /^data:image\/png;base64,/);
  const bytes = Buffer.from(uri.slice(uri.indexOf(',') + 1), 'base64');
  images[name] = sha256(bytes);
  await writeFile(path.join(evidence, name), bytes, {flag: 'wx'});
}
assert.equal(Object.keys(images).length, 4, 'All four rendered atlas and playback captures are required.');
assert.equal(proof.three, '182', 'Select the locked Three.js build.');
const outputs = {};
for (const [name, value] of [['handoff.json', proof.handoff], ['atlas.json', proof.atlas]]) {
  const bytes = Buffer.from(JSON.stringify(value, null, 2) + '\n');
  await writeFile(path.join(evidence, name), bytes, {flag: 'wx'});
  outputs[name] = sha256(bytes);
}

const report = {...source, browserVersion, browserBinarySha256: sha256(await readFile(executablePath)),
  packageSha256, glbSha256: sealed.glb.sha256, bindingsSha256: sealed.bindings.sha256,
  runnerSha256: sha256(await readFile(import.meta.filename)), images, outputs,
  served: Object.fromEntries([...served].sort(([left], [right]) => left.localeCompare(right))), observed,
  qualification: 'Synthetic exact Blender GLB, physical WebGL atlas baking and Phaser Canvas playback with a controlled local clock'};
await writeFile(path.join(evidence, 'qualification.json'), JSON.stringify(report, null, 2) + '\n', {flag: 'wx'});
console.log(JSON.stringify({evidence, browser: browserVersion, frames: proof.handoff.frames.length,
  terminalTick: proof.terminalTick, peakTick: proof.peak.at, three: proof.three, phaser: proof.phaser, renderer: proof.device}));
