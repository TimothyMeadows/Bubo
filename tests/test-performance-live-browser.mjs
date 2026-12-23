import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {EventEmitter} from 'node:events';
import {lstat, mkdir, open, realpath, writeFile} from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {parseArgs} from 'node:util';
import {loadUnvoicedFixture} from './performance-web-browser-input.mjs';
import {browserDeadline, qualificationSource, retireQualification} from './performance-web-browser-lifecycle.mjs';
import {BoundedPipe, checkedControl, fixturePcm16, FixturePipeSession, openFixturePipe} from './performance-live-browser-pipe.mjs';

const root = path.resolve(import.meta.dirname, '..');
const scriptType = 'text/javascript;charset=utf-8';
const pageFile = 'performance-live-browser-page.mjs';
const workletFile = 'performance-live-browser-worklet.mjs';
const fixtureFiles = [path.basename(import.meta.filename), 'performance-live-browser-pipe.mjs', pageFile, workletFile];
const engineFiles = ['performance-package.mjs', 'performance-clock.mjs', 'threejs-performance.mjs'];
const vendorFiles = ['build/three.module.js', 'build/three.core.js', 'examples/jsm/loaders/GLTFLoader.js',
  'examples/jsm/utils/BufferGeometryUtils.js', 'examples/jsm/utils/SkeletonUtils.js'];
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const pngMagic = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);

async function readFileBounded(file, limit) {
  const selected = await lstat(file);
  assert.ok(selected.isFile() && selected.size > 0 && selected.size <= limit, 'Invalid fixture dependency: ' + path.basename(file));
  const handle = await open(file, 'r');
  try {
    const before = await handle.stat();
    const unchanged = current => current.isFile() && current.dev === selected.dev && current.ino === selected.ino
      && current.size === selected.size && current.mtimeMs === selected.mtimeMs && current.ctimeMs === selected.ctimeMs;
    assert.ok(unchanged(before), 'A fixture dependency changed before it was read.');
    const bytes = Buffer.alloc(before.size);
    let offset = 0;
    while (offset < bytes.length) {
      const {bytesRead} = await handle.read(bytes, offset, bytes.length - offset, offset);
      assert.ok(bytesRead > 0, 'A fixture dependency was truncated.');
      offset += bytesRead;
    }
    assert.ok(unchanged(await handle.stat()) && unchanged(await lstat(file)), 'A fixture dependency changed during its read.');
    return bytes;
  } finally {
    await handle.close();
  }
}

async function controlFromStdin() {
  const chunks = [];
  let size = 0;
  for await (const chunk of process.stdin) {
    size += chunk.length;
    assert.ok(size <= 65_536, 'The private browser fixture control exceeded its byte bound.');
    chunks.push(chunk);
  }
  assert.ok(size > 0, 'A private browser fixture control is required on stdin.');
  return checkedControl(JSON.parse(new TextDecoder('utf-8', {fatal: true}).decode(Buffer.concat(chunks, size))));
}

function indexHtml(packageSha256) {
  const importMap = JSON.stringify({imports: {three: '/vendor/three/build/three.module.js',
    'three/addons/': '/vendor/three/examples/jsm/'}});
  const inline = createHash('sha256').update(importMap).digest('base64');
  const csp = "default-src 'none'; connect-src 'self'; img-src 'self' data:; worker-src 'self'; base-uri 'none';"
    + ` script-src 'self' 'sha256-${inline}'; frame-ancestors 'none'; form-action 'none'`;
  const bytes = Buffer.from(`<!doctype html><html lang="en"><meta charset="utf-8"><title>Bubo live facial performance fixture</title>
<meta id="package-digest" content="${packageSha256}"><link rel="icon" href="data:,">
<script type="importmap">${importMap}</script>
<button id="run" type="button" disabled>Run fixture</button><output id="status"></output>
<canvas id="scene" width="640" height="360"></canvas><script type="module" src="/${pageFile}"></script></html>`);
  return {bytes, contentType: 'text/html;charset=utf-8', csp};
}

async function sourceRoutes(portable, packageSha256, threePath) {
  const {sealed, bindings, artifacts} = await loadUnvoicedFixture(portable, packageSha256);
  const routes = new Map([['/', indexHtml(packageSha256)]]);
  const serve = (url, bytes, contentType = scriptType) => routes.set(url, {bytes, contentType});
  for (const [name, bytes] of artifacts) serve('/asset/' + name, bytes, name.endsWith('.json') ? 'application/json' : 'model/gltf-binary');
  const fixtureFilesByName = await fixtureInventory();
  for (const name of [pageFile, workletFile]) serve('/' + name, fixtureFilesByName.get(name));
  const engines = path.join(root, 'resources/model-to-performance/engines');
  for (const name of engineFiles) serve('/engines/' + name, await readFileBounded(path.join(engines, name), 256 * 1024));
  const three = await realpath(threePath);
  const threePackage = JSON.parse(await readFileBounded(path.join(three, 'package.json'), 65_536));
  assert.ok(threePackage.name === 'three' && /^0\.180\.\d+$/.test(threePackage.version), 'Use the exact Three.js r180 fixture dependency.');
  for (const name of vendorFiles) serve('/vendor/three/' + name, await readFileBounded(path.join(three, name), 4 * 1024 * 1024));
  const fixtureSha256 = Object.fromEntries([...fixtureFilesByName].map(([name, bytes]) => [name, sha(bytes)]));
  const assetSha256 = Object.fromEntries([...artifacts].map(([name, bytes]) => [name, sha(bytes)]));
  return {sealed, bindings, routes, threeVersion: threePackage.version, fixtureSha256, assetSha256};
}

async function fixtureInventory() {
  return new Map(await Promise.all(fixtureFiles.map(async name =>
    [name, await readFileBounded(path.join(import.meta.dirname, name), 256 * 1024)])));
}

function checkedPng(bytes, width, height, maximum) {
  assert.ok(bytes.length >= 45 && bytes.length <= maximum && bytes.subarray(0, 8).equals(pngMagic),
    'Missing bounded PNG fixture evidence.');
  assert.ok(bytes.readUInt32BE(8) === 13 && bytes.toString('ascii', 12, 16) === 'IHDR'
    && bytes.readUInt32BE(16) === width && bytes.readUInt32BE(20) === height,
  'The PNG does not match the exact fixture canvas dimensions.');
  let offset = 8, imageEnd = false;
  const data = createHash('sha256');
  let imageBytes = 0;
  while (offset < bytes.length) {
    assert.ok(!imageEnd && offset + 12 <= bytes.length, 'The PNG contains missing or extra chunks.');
    const size = bytes.readUInt32BE(offset), name = bytes.toString('ascii', offset + 4, offset + 8);
    const end = offset + size + 12;
    assert.ok(end <= bytes.length, 'The PNG contains a truncated chunk.');
    if (name === 'IDAT') {
      data.update(bytes.subarray(offset + 8, end - 4));
      imageBytes += size;
    } else if (name === 'IEND') {
      assert.equal(size, 0, 'The PNG has an invalid terminal chunk.');
      imageEnd = true;
    }
    offset = end;
  }
  assert.ok(imageEnd && imageBytes > 0, 'The PNG does not contain a complete encoded image.');
  return data.digest('hex');
}

async function savePoseCaptures(page, evidence) {
  const captures = await page.evaluate(() => window.performanceCaptures);
  assert.deepEqual(Object.keys(captures ?? {}).sort(), ['held', 'neutral'], 'Missing the two exact canvas capture points.');
  const encoded = new Set();
  const result = {};
  for (const label of ['held', 'neutral']) {
    const uri = captures[label];
    const prefix = 'data:image/png;base64,';
    assert.ok(typeof uri === 'string' && uri.length <= 1024 * 1024 && uri.startsWith(prefix),
      'The observed canvas capture must be bounded PNG data.');
    const data = uri.slice(prefix.length);
    assert.match(data, /^[A-Za-z0-9+/]+={0,2}$/);
    const bytes = Buffer.from(data, 'base64');
    assert.equal(bytes.toString('base64'), data, 'The canvas capture must be canonical base64.');
    encoded.add(checkedPng(bytes, 640, 360, 786_432));
    const file = label + '.png';
    await writeFile(path.join(evidence, file), bytes, {flag: 'wx'});
    result[label] = {file, sha256: sha(bytes)};
  }
  assert.equal(encoded.size, 2, 'The held and neutral canvas images must differ.');
  return result;
}

async function loopbackServer(routes) {
  const served = new Map();
  const server = http.createServer({requestTimeout: 5000, headersTimeout: 3000}, (request, response) => {
    const file = routes.get(request.url);
    if (request.method !== 'GET') return response.writeHead(405).end();
    if (request.socket.remoteAddress !== '127.0.0.1' || request.headers.host !== `127.0.0.1:${server.address().port}`
      || !file) return response.writeHead(404).end();
    served.set(request.url, sha(file.bytes));
    response.writeHead(200, {'Content-Type': file.contentType, 'Content-Length': file.bytes.length,
      'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff', 'Cross-Origin-Resource-Policy': 'same-origin',
      ...(file.csp ? {'Content-Security-Policy': file.csp} : {})}).end(file.bytes);
  });
  server.maxHeadersCount = 32;
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  return {server, origin: `http://127.0.0.1:${server.address().port}`, served};
}

async function browserCase({chromium, browserPath, options, control, routes, evidence, expectedSha}) {
  const session = new FixturePipeSession(control, (endpoint, deadline) => openFixturePipe(endpoint, options['pipe-temp'], deadline));
  const {server, origin, served} = await loopbackServer(routes);
  const deadline = performance.now() + 28_000;
  const remaining = (limit = 28_000) => Math.max(1, Math.min(limit, Math.floor(deadline - performance.now())));
  let browserServer, browser;
  try {
    browserServer = await chromium.launchServer({host: '127.0.0.1', executablePath: browserPath, headless: true,
      timeout: remaining(12_000), args: ['--disable-background-networking', '--no-first-run']});
    browser = await chromium.connect(browserServer.wsEndpoint(), {timeout: remaining(5000)});
    return await browserDeadline(async () => {
      const context = await browser.newContext({viewport: {width: 720, height: 500}, serviceWorkers: 'block', acceptDownloads: false});
      const blocked = [];
      const errorMessages = [];
      const originPage = origin + '/';
      const invalid = label => { if (blocked.length < 8) blocked.push(label); };
      await context.route('**/*', route => {
        const request = route.request();
        const url = new URL(request.url());
        if (request.method() === 'GET' && url.origin === origin && !url.search && !url.hash && routes.has(url.pathname)) {
          return route.continue();
        }
        invalid(url.host);
        return route.abort();
      });
      await context.routeWebSocket(new RegExp('.'), socket => { invalid('websocket'); return socket.close(); });
      const page = await context.newPage();
      context.on('page', extra => {
        if (extra !== page) {
          invalid('unexpected browser page');
          void extra.close().catch(() => {});
        }
      });
      page.on('pageerror', error => { if (errorMessages.length < 8) errorMessages.push(String(error)); });
      const {endpoint: unused, ...publicControl} = control;
      await page.addInitScript(value => {
        Object.defineProperty(window, 'buboControl', {value, writable: false, configurable: false});
      }, {...publicControl, packageSha256: expectedSha});
      await page.exposeBinding('buboExchange', ({page: caller, frame}, operation, fields = {}) => {
        assert.ok(caller === page && frame === page.mainFrame() && frame.url() === originPage,
          'Only the selected fixture main frame may access the prepared Bubo port.');
        return session.exchange(operation, fields, deadline);
      });
      await page.goto(originPage, {timeout: remaining()});
      await page.locator('#run').click({timeout: remaining()});
      await page.waitForFunction(() => Boolean(window.performanceProof), null, {timeout: remaining()});
      const report = await page.evaluate(() => window.performanceProof);
      assert.equal(report?.status, 'passed', report?.error ?? 'The in-browser performance fixture did not pass.');
      assert.equal(report.schemaVersion, 'bubo-live-browser-proof/v1');
      assert.equal(report.profile, 'prepared-mono-pcm');
      assert.equal(report.terminal, control.terminal);
      const pipe = await session.evidence(Math.min(deadline, performance.now() + 2500), report);
      assert.deepEqual(report.progress, pipe.progress, 'Browser progress differs from the independent live pipe commands.');
      assert.equal(report.browser?.pcmSha256, pipe.presentedPcm16.sha256,
        'AudioWorklet output PCM differs from the exact consumed wire prefix.');
      assert.deepEqual(blocked, [], 'The browser attempted an unexpected network request.');
      assert.deepEqual(errorMessages, [], 'The browser emitted a fixture error.');
      for (const route of [`/${pageFile}`, `/${workletFile}`, ...engineFiles.map(name => '/engines/' + name),
        ...vendorFiles.map(name => '/vendor/three/' + name), '/asset/package.json', '/asset/bindings.json', '/asset/performance.glb']) {
        assert.ok(served.has(route), `The selected browser did not load ${route}.`);
      }
      const poseCaptures = await savePoseCaptures(page, evidence);
      const screenshot = await page.screenshot({timeout: remaining(4000), animations: 'disabled'});
      checkedPng(screenshot, 720, 500, 4 * 1024 * 1024);
      await writeFile(path.join(evidence, 'playback.png'), screenshot, {flag: 'wx'});
      return {report, ...pipe, poseCaptures, screenshot: {file: 'playback.png', sha256: sha(screenshot)},
        served: Object.fromEntries([...served].sort(([left], [right]) => left.localeCompare(right))),
        browserVersion: browser.version()};
    }, remaining(), 'Prepared live browser playback');
  } finally {
    session.close();
    await retireQualification(server, browser, browserServer);
  }
}

async function selfTest() {
  assert.deepEqual([fixturePcm16(492 / 32768), fixturePcm16(-492 / 32768)], [492, -492]);
  for (const value of [493 / 32768, -493 / 32768, 0.00001, '0.01', NaN]) assert.throws(() => fixturePcm16(value));
  const pixel = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j6uoAAAAASUVORK5CYII=', 'base64');
  assert.match(checkedPng(pixel, 1, 1, 1024), /^[a-f0-9]{64}$/);
  assert.throws(() => checkedPng(pixel, 640, 360, 1024));
  assert.throws(() => checkedPng(pixel.subarray(0, -1), 1, 1, 1024));
  class LocalSocket extends EventEmitter {
    write(_bytes, callback) { callback(); }
    destroy() { this.emit('close'); }
  }
  const until = () => performance.now() + 1000;
  const socket = new LocalSocket(), pipe = new BoundedPipe(socket);
  const reply = pipe.send({operation: 'open'}, until());
  socket.emit('data', Buffer.from('{"status":"accepted"}'));
  socket.emit('data', Buffer.from('\n'));
  socket.emit('end');
  assert.deepEqual(await reply, {status: 'accepted'});
  await pipe.confirmEnd(until());
  for (const invalid of [Buffer.from('{}\n{}\n'), Buffer.alloc(98_306), Buffer.from([255, 10])]) {
    const fixture = new LocalSocket(), broken = new BoundedPipe(fixture);
    const pending = broken.send({operation: 'open'}, until());
    fixture.emit('data', invalid);
    await assert.rejects(pending);
  }
  const {server, origin} = await loopbackServer(new Map([['/only', {bytes: Buffer.from('fixture'), contentType: 'text/plain'}]]));
  try {
    assert.equal(await (await fetch(origin + '/only')).text(), 'fixture');
    assert.equal((await fetch(origin + '/only', {method: 'POST'})).status, 405);
    assert.equal((await fetch(origin + '/only?substitute=1')).status, 404);
    assert.equal((await fetch(origin + '/rpc')).status, 404);
    const wrongHost = await new Promise((resolve, reject) => {
      http.get(origin + '/only', {headers: {Host: 'other'}}, response => {
        response.resume();
        resolve(response.statusCode);
      }).on('error', reject);
    });
    assert.equal(wrongHost, 404);
  } finally {
    await retireQualification(server);
  }
}

async function run() {
  const {values: options} = parseArgs({options: {
    playwright: {type: 'string'}, browser: {type: 'string'}, three: {type: 'string'}, package: {type: 'string'},
    'package-sha256': {type: 'string'}, evidence: {type: 'string'}, 'pipe-temp': {type: 'string'}, 'self-test': {type: 'boolean'},
  }});
  if (options['self-test']) {
    await selfTest();
    console.log(JSON.stringify({schemaVersion: 'bubo-live-browser-self-test/v1', status: 'passed'}));
    return;
  }
  assert.ok(options.playwright && options.browser && options.three && options.package && options.evidence
    && /^[a-f0-9]{64}$/.test(options['package-sha256'] ?? '')
    && (process.platform === 'win32' || (process.platform === 'linux' && options['pipe-temp'])),
  'Supply the explicit Playwright module, browser, Three package, sealed fixture and digest, evidence directory and Linux pipe temp.');
  const control = await browserDeadline(controlFromStdin, 5000, 'Private fixture control');
  const source = await qualificationSource(root);
  const playwright = await realpath(options.playwright);
  assert.ok((await lstat(playwright)).isFile(), 'Supply the explicit Playwright module file.');
  const {chromium} = await import(pathToFileURL(playwright).href);
  const browserPath = await realpath(options.browser);
  const browserBinarySha256 = sha(await readFileBounded(browserPath, 256 * 1024 * 1024));
  const packageSha256 = options['package-sha256'];
  const portable = await realpath(options.package);
  const {sealed, bindings, routes, threeVersion, fixtureSha256, assetSha256} = await sourceRoutes(portable, packageSha256, options.three);
  assert.equal(sealed.rigFingerprint, control.rig.rigFingerprint, 'The prepared Bubo rig differs from the sealed browser asset.');
  const evidence = path.resolve(options.evidence);
  await mkdir(evidence);
  const result = await browserCase({chromium, browserPath, options, control, routes, evidence, expectedSha: packageSha256});
  const after = await fixtureInventory();
  assert.deepEqual(Object.fromEntries([...after].map(([name, bytes]) => [name, sha(bytes)])), fixtureSha256,
    'The closed browser fixture source changed during qualification.');
  const {artifacts} = await loadUnvoicedFixture(portable, packageSha256);
  assert.deepEqual(Object.fromEntries([...artifacts].map(([name, bytes]) => [name, sha(bytes)])), assetSha256,
    'The sealed browser fixture package changed during qualification.');
  const proof = {
    schemaVersion: 'bubo-live-browser-qualification/v1', ...source, ...result, browserBinarySha256, threeVersion, packageSha256,
    fixtureSha256, assetSha256,
    sourcePackage: {glb: sealed.glb, bindings: sealed.bindings, bodyClip: bindings.bodyClip},
    os: {platform: os.platform(), release: os.release(), architecture: os.arch()},
    scope: 'Prepared synthetic PCM and AudioWorklet render clock', providerInference: false, assetAcceptance: false,
  };
  const json = JSON.stringify(proof) + '\n';
  assert.ok(Buffer.byteLength(json) <= 128 * 1024, 'The browser qualification result exceeded its byte bound.');
  await writeFile(path.join(evidence, 'qualification.json'), json, {flag: 'wx'});
  process.stdout.write(json);
}

try {
  await run();
} catch (error) {
  process.stdin.destroy();
  console.error(error);
  process.exitCode = 1;
}
