import assert from 'node:assert/strict';
import {once} from 'node:events';
import http from 'node:http';
import test from 'node:test';
import {browserDeadline, retireQualification} from './performance-web-browser-lifecycle.mjs';

const stalled = () => new Promise(() => {});

async function fixtureServer() {
  const server = http.createServer(() => {});
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return server;
}

test('a timed-out browser close cannot hold the local HTTP server or its active connection', async () => {
  const server = await fixtureServer();
  const requestReceived = once(server, 'request');
  const client = http.get('http://127.0.0.1:' + server.address().port);
  client.on('error', () => {});
  const clientClosed = new Promise(resolve => client.once('close', resolve));
  await requestReceived;
  let killed = 0;
  const browserServer = {
    close: () => assert.fail('A stalled browser client cannot reach graceful process shutdown.'),
    kill: async () => {
      assert.equal(server.listening, false);
      killed++;
    }
  };
  await Promise.all([
    assert.rejects(retireQualification(server, {close: stalled}, browserServer, 100), /Browser shutdown timed out/),
    clientClosed
  ]);
  assert.equal(killed, 1);
});

test('a stalled forced shutdown falls back to signalling the owned browser process', async () => {
  const server = await fixtureServer(), signals = [];
  const browserServer = {
    close: stalled, kill: stalled, process: () => ({kill: signal => signals.push(signal)})
  };
  await assert.rejects(retireQualification(server, null, browserServer, 100), /graceful and forced shutdown failed/);
  assert.deepEqual(signals, ['SIGKILL']);
  assert.equal(server.listening, false);
});

test('a stalled browser scenario reaches teardown without a playback receipt', async () => {
  const server = await fixtureServer(), events = [];
  const browserServer = {close: async () => events.push('owned browser closed')};
  const browser = {close: async () => events.push('client closed')};
  await assert.rejects(async () => {
    try {
      await browserDeadline(stalled, 100, 'Browser playback scenario');
      events.push('receipt');
    } finally {
      await retireQualification(server, browser, browserServer, 100);
    }
  }, /Browser playback scenario timed out/);
  assert.deepEqual(events, ['client closed', 'owned browser closed']);
  assert.equal(server.listening, false);
});
