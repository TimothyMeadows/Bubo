import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import fs from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import {pathToFileURL} from 'node:url';

const [threeModules, automationModules, executable, evidence] = process.argv.slice(2);
if (!threeModules || !automationModules || !executable || !evidence)
  throw new Error('Usage: test-performance-review-edge.mjs THREE_NODE_MODULES PLAYWRIGHT_NODE_MODULES EDGE_EXECUTABLE NEW_EVIDENCE_DIRECTORY');
const {chromium} = await import(pathToFileURL(path.resolve(automationModules, 'playwright-core/index.mjs')));
const browserPath = await fs.realpath(executable);
const output = path.resolve(evidence);
await fs.mkdir(output);
const routes = new Map();
const approvedThree = [
  'build/three.module.js', 'build/three.core.js',
  'examples/jsm/loaders/GLTFLoader.js', 'examples/jsm/utils/BufferGeometryUtils.js'
];
const engineHash = createHash('sha256');
for (const name of approvedThree) {
  const bytes = await fs.readFile(path.resolve(threeModules, 'three', name));
  engineHash.update(name).update('\0').update(bytes).update('\0');
  routes.set('/three/' + name, bytes);
}
for (const name of ['performance-review-edge-page.mjs', 'performance-review-preview-fixture.mjs', 'performance-engine-fixture.mjs'])
  routes.set('/' + name, await fs.readFile(path.join(import.meta.dirname, name)));
const engines = path.resolve(import.meta.dirname, '../resources/model-to-performance/engines');
for (const name of ['threejs-performance-review.mjs', 'performance-review-source.mjs', 'threejs-performance.mjs', 'performance-clock.mjs',
  'performance-package.mjs', 'web-audio-performance.mjs'])
  routes.set('/performance/' + name, await fs.readFile(path.join(engines, name)));
routes.set('/', Buffer.from(`<!doctype html><html lang="en"><meta charset="utf-8">
  <meta id="engine-build" content="${engineHash.digest('hex')}">
  <title>Synthetic performance review fixture</title>
  <script type="importmap">{"imports":{"three":"/three/build/three.module.js"}}</script>
  <main><button id="start" type="button" disabled>Start synthetic review</button><div id="review-image"></div></main>
  <script type="module" src="/performance-review-edge-page.mjs"></script></html>`));
const listener = http.createServer((request, response) => {
  const body = request.method === 'GET' ? routes.get(request.url) : undefined;
  if (!body) { response.writeHead(404).end(); return; }
  response.writeHead(200, {'Content-Type': request.url === '/' ? 'text/html;charset=utf-8' : 'text/javascript;charset=utf-8',
    'Cache-Control': 'no-store', 'Content-Length': body.length});
  response.end(body);
});
await new Promise((resolve, reject) => {
  listener.once('error', reject);
  listener.listen(0, '127.0.0.1', resolve);
});

let browser;
try {
  const origin = 'http://127.0.0.1:' + listener.address().port;
  browser = await chromium.launch({executablePath: browserPath, headless: true, timeout: 20000,
    args: ['--disable-background-networking', '--no-first-run']});
  const context = await browser.newContext({viewport: {width: 500, height: 420}, serviceWorkers: 'block'});
  const blocked = [];
  await context.route('**/*', request => {
    const address = new URL(request.request().url());
    if (address.origin === origin && routes.has(address.pathname)) return request.continue();
    blocked.push(address.origin);
    return request.abort();
  });
  const page = await context.newPage();
  await page.goto(origin, {timeout: 15000});
  await page.getByRole('button', {name: 'Start synthetic review'}).click({timeout: 15000});
  await page.waitForFunction(() => Boolean(window.previewFixture), null, {timeout: 10000});
  const result = await page.evaluate(() => window.previewFixture);
  assert.equal(result.error, undefined, result.error);
  assert.deepEqual(blocked, []);
  await page.locator('canvas').screenshot({path: path.join(output, 'gameplay-camera.png'), timeout: 10000});
  await page.evaluate(() => window.releasePreviewFixture());
  const report = {...result, browserVersion: browser.version(), qualification: 'synthetic preview integration only'};
  await fs.writeFile(path.join(output, 'review-preview.json'), JSON.stringify(report, null, 2) + '\n', {flag: 'wx'});
  console.log(JSON.stringify(report));
} finally {
  try { await browser?.close(); }
  finally {
    listener.closeAllConnections();
    await new Promise(resolve => listener.close(resolve));
  }
}
