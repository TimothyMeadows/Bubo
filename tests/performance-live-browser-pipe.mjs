import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {lstat, realpath} from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';
import {setTimeout as delay} from 'node:timers/promises';

const endpointPattern = /^bubo-face-[a-f0-9]{32}$/;
const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/;
const sha256 = /^[a-f0-9]{64}$/;
const decimal = /^(0|[1-9][0-9]{0,5})$/;
const operations = new Map([
  ['open', ['request']], ['push-audio', ['ticket', 'sequence', 'position', 'frames']], ['read-audio', ['ticket', 'frames']],
  ['present', ['ticket', 'position']], ['flush', ['ticket']], ['close', ['ticket']], ['cancel', ['ticket']]
]);
const responseSchema = 'bubo-buffered-live-response/v1';
const maxReply = 98_304;
const commandLimit = 8192;
const preparedCapacity = 4800;
const utf8 = new TextDecoder('utf-8', {fatal: true});

function shape(value, keys) {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
    && Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
}

function tick(value) {
  assert.equal(typeof value, 'string', 'Pipe positions must use exact sample strings.');
  assert.match(value, decimal);
  return Number(value);
}

function ticketId(ticket) {
  assert.ok(shape(ticket, ['session', 'generation']) && typeof ticket.session === 'string'
    && uuid.test(ticket.session) && Number.isSafeInteger(ticket.generation) && ticket.generation >= 1,
  'Invalid fixture session ticket.');
  return ticket;
}

export function checkedControl(control) {
  assert.ok(shape(control, ['endpoint', 'open', 'opened', 'rig', 'binding', 'events', 'terminal']),
    'Invalid private browser fixture control.');
  assert.equal(typeof control.endpoint, 'string');
  assert.match(control.endpoint, endpointPattern);
  assert.ok(shape(control.open, ['path', 'sha256']) && control.open.path === 'inputs/open.json'
    && typeof control.open.sha256 === 'string' && sha256.test(control.open.sha256), 'Invalid exact local fixture request.');
  const {opened, rig, binding, events, terminal} = control;
  assert.ok(shape(opened, ['ticket', 'speech']) && shape(opened.speech, ['clock']));
  ticketId(opened.ticket);
  const {clock} = opened.speech;
  assert.ok(shape(clock, ['rate', 'length']) && clock.rate === 24000);
  const length = tick(clock.length);
  assert.equal(length, 28_800, 'Invalid bounded synthetic fixture duration.');
  assert.ok(shape(rig, ['rigFingerprint']) && typeof rig.rigFingerprint === 'string'
    && sha256.test(rig.rigFingerprint), 'Invalid synthetic rig fingerprint.');
  assert.deepEqual(binding, {'jaw-open': 0.1});
  assert.ok(shape(events, ['jaw-sustain']));
  const event = events['jaw-sustain'];
  assert.ok(Array.isArray(event) && event.length === 3 && Number.isSafeInteger(event[0]) && Number.isSafeInteger(event[1])
    && 0 < event[0] && event[0] < event[1] && event[1] < length
    && shape(event[2], ['channel', 'minimumValue', 'maximumValue']) && event[2].channel === 'jaw-open'
    && Number.isFinite(event[2].minimumValue) && Number.isFinite(event[2].maximumValue)
    && 0 <= event[2].minimumValue && event[2].minimumValue <= event[2].maximumValue && event[2].maximumValue <= 1,
  'The selected marked window is outside the synthetic line.');
  assert.ok(terminal === 'close' || terminal === 'cancel', 'Select one bounded session terminal.');
  return control;
}

async function unixEndpoint(directory, endpoint) {
  assert.equal(typeof directory, 'string', 'Supply the exact Linux apphost temporary directory.');
  assert.equal(path.resolve(directory), directory, 'Use an absolute physical Linux pipe directory.');
  assert.equal(await realpath(directory), directory, 'Use the physical Linux apphost temporary directory.');
  const root = await lstat(directory);
  assert.ok(root.isDirectory() && root.uid === process.getuid() && (root.mode & 0o077) === 0,
    'The Linux apphost temporary directory must be private to the fixture user.');
  const address = path.join(directory, 'CoreFxPipe_' + endpoint);
  assert.ok(Buffer.byteLength(address) <= 107, 'The local pipe socket path is too long.');
  return address;
}

async function connectLocal(endpoint, directory, deadline) {
  const windows = process.platform === 'win32';
  assert.ok(windows || process.platform === 'linux', 'The protected fixture pipe requires Windows or Linux.');
  const address = windows ? '\\\\.\\pipe\\' + endpoint : await unixEndpoint(directory, endpoint);
  while (performance.now() < deadline) {
    let socket;
    try {
      const before = windows ? null : await lstat(address);
      if (before) assert.ok(before.isSocket() && before.uid === process.getuid(), 'The admitted local pipe changed ownership.');
      socket = net.createConnection(address);
      socket.on('error', () => {}); // The bounded exchange owns errors after connection.
      await new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          socket.destroy();
          reject(new Error('The protected local pipe connection timed out.'));
        }, Math.max(1, deadline - performance.now()));
        socket.once('connect', () => { clearTimeout(timer); resolve(); });
        socket.once('error', error => { clearTimeout(timer); reject(error); });
      });
      if (before) {
        const after = await lstat(address);
        assert.ok(after.isSocket() && after.uid === before.uid && after.dev === before.dev && after.ino === before.ino,
          'The selected Linux pipe changed during connection.');
      }
      return socket;
    } catch (error) {
      socket?.destroy();
      if (!['ENOENT', 'ECONNREFUSED', 'EBUSY', 'EAGAIN'].includes(error.code)) throw error;
      await delay(Math.min(25, Math.max(1, deadline - performance.now())));
    }
  }
  throw new Error('The admitted local pipe was unavailable within its observation window.');
}

export class BoundedPipe {
  constructor(socket) {
    this.socket = socket;
    this.pending = null;
    this.failure = null;
    this.ended = false;
    socket.on('data', chunk => this.data(chunk));
    socket.on('end', () => this.end());
    socket.on('close', () => this.end());
    socket.on('error', error => this.fail(error));
  }

  end() {
    this.ended = true;
    if (this.pending) this.fail(new Error('The local pipe closed before a complete bounded reply.'));
  }

  fail(error) {
    this.failure ??= error;
    this.finish(error);
    this.socket.destroy();
  }

  finish(error, value) {
    const request = this.pending;
    if (!request) return;
    this.pending = null;
    clearTimeout(request.timer);
    if (error) request.reject(error);
    else request.resolve(value);
  }

  data(chunk) {
    const request = this.pending;
    const newline = chunk.indexOf(10);
    if (!request || request.length + chunk.length > maxReply + 1 || (newline >= 0 && newline !== chunk.length - 1)) {
      this.fail(new Error('The local pipe sent extra bytes or exceeded its bounded reply.'));
      return;
    }
    request.chunks.push(chunk);
    request.length += chunk.length;
    if (newline < 0) return;
    try {
      const value = JSON.parse(utf8.decode(Buffer.concat(request.chunks, request.length).subarray(0, -1)));
      this.finish(null, value);
    } catch (error) {
      this.fail(error);
    }
  }

  send(command, deadline) {
    if (this.failure) throw this.failure;
    assert.ok(!this.pending && !this.ended, 'The protected pipe needs exactly one active command.');
    const bytes = Buffer.from(JSON.stringify(command) + '\n');
    assert.ok(bytes.length <= commandLimit && performance.now() < deadline, 'The protected pipe command exceeded its budget.');
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => this.fail(new Error('The prepared Bubo transport did not return a timely reply.')),
        Math.min(5000, deadline - performance.now()));
      this.pending = {resolve, reject, chunks: [], length: 0, timer};
      this.socket.write(bytes, error => { if (error) this.fail(error); });
    });
  }

  close() {
    this.socket.destroy();
  }

  async confirmEnd(deadline) {
    while (!this.ended && !this.failure && performance.now() < deadline) await delay(10);
    if (this.failure) throw this.failure;
    assert.ok(this.ended, 'The local apphost pipe did not retire after its terminal reply.');
  }
}

export function fixturePcm16(value) {
  const sample = Math.round(value * 32768);
  assert.ok(Number.isFinite(value) && Math.abs(sample) <= Math.round(32767 * 0.015)
    && Math.abs(value - sample / 32768) <= 1e-8, 'The wire sample differs from a bounded PCM16 fixture value.');
  return sample;
}

export class FixturePipeSession {
  constructor(control, connect) {
    this.control = checkedControl(control);
    this.connect = connect;
    this.clock = control.opened.speech.clock;
    this.length = tick(this.clock.length);
    this.ticket = control.opened.ticket;
    this.pipe = null;
    this.busy = false;
    this.wirePcm = Buffer.alloc(this.length * 2);
    this.poses = new Map();
    this.queued = this.handed = this.presented = this.next = this.calls = 0;
    this.wireFrames = 0;
    this.flushed = this.staleRejected = false;
    this.terminal = null;
  }

  async exchange(operation, fields, deadline) {
    assert.ok(operations.has(operation) && shape(fields, operations.get(operation)) && !this.terminal
      && !this.busy && this.calls < 8192, 'The browser attempted an invalid protected pipe command.');
    this.calls++;
    this.busy = true;
    try {
      return await this.exchangeOnce(operation, fields, deadline);
    } finally {
      this.busy = false;
    }
  }

  async exchangeOnce(operation, fields, deadline) {
    let stale = false;
    if (operation === 'open') {
      assert.ok(!this.pipe, 'The browser can open only one prepared line.');
      assert.deepEqual(fields.request, this.control.open);
      this.pipe = await this.connect(this.control.endpoint, deadline);
    } else {
      assert.ok(this.wireFrames > 0, 'Open the exact prepared line before playback.');
      const ticket = ticketId(fields.ticket);
      stale = ticket.generation !== this.ticket.generation;
      assert.ok(ticket.session === this.ticket.session && (!stale || (operation === 'present' && !this.staleRejected
        && fields.position === '0')), 'The browser attempted to use a different generation.');
    }
    const {frames} = fields;
    if (operation === 'push-audio' || operation === 'read-audio') {
      assert.ok(Number.isSafeInteger(frames) && 0 < frames && frames <= this.wireFrames, 'Invalid selected pipe block size.');
    }
    if (operation === 'push-audio') {
      assert.ok(!this.flushed && fields.sequence === this.next && tick(fields.position) === this.queued
        && this.queued + frames <= this.length, 'The browser attempted an out-of-order PCM range.');
    } else if (operation === 'present' && !stale) {
      const position = tick(fields.position);
      assert.ok(this.presented <= position && position <= this.handed, 'Playback cursor exceeds handed PCM.');
    } else if (operation === 'flush') {
      assert.ok(!this.flushed && this.queued === this.length, 'A flush requires the complete exact line.');
    } else if (operation === 'close' || operation === 'cancel') {
      assert.ok(operation === this.control.terminal, 'The browser attempted a different terminal operation.');
      assert.ok(operation === 'close' ? this.flushed && this.presented === this.length
        : !this.flushed && 0 < this.presented && this.presented < this.handed && this.queued < this.length,
      'The required close or active cancellation did not occur at the observed pipe position.');
    }
    const reply = await this.pipe.send({schemaVersion: 'bubo-buffered-live-command/v1', operation, ...fields}, deadline);
    assert.ok(shape(reply, ['schemaVersion', 'operation', 'status', 'data']) && reply.schemaVersion === responseSchema
      && reply.operation === operation, 'The apphost reply did not match the exact local command.');
    const {status, data} = reply;
    if (stale) {
      assert.equal(status, 'stale');
      assert.deepEqual(data, {ticket: fields.ticket});
      this.staleRejected = true;
      return reply;
    }
    assert.ok(status === 'accepted' || (operation === 'push-audio' && status === 'backpressure'),
      'The exact selected Bubo apphost did not admit the pipe operation.');
    if (operation === 'open') {
      const info = data.info;
      assert.ok(shape(data, ['info', 'maximumWireFrames']) && shape(info, ['ticket', 'clock', 'rigFingerprint', 'channels',
        'audioChannels', 'maximumBlock', 'lifetime']) && info.audioChannels === 1 && typeof info.lifetime === 'string'
        && Number.isSafeInteger(info.maximumBlock) && Number.isSafeInteger(data.maximumWireFrames)
        && 0 < data.maximumWireFrames && data.maximumWireFrames <= Math.min(4096, info.maximumBlock));
      assert.deepEqual(info.ticket, this.ticket);
      assert.deepEqual(info.clock, this.clock);
      assert.deepEqual(info.rigFingerprint, this.control.rig.rigFingerprint);
      assert.deepEqual(info.channels, Object.keys(this.control.binding).sort());
      this.wireFrames = data.maximumWireFrames;
      return reply;
    }
    assert.deepEqual(data.ticket, this.ticket);
    if (operation === 'push-audio') {
      assert.ok(shape(data, ['ticket', 'status', 'nextSequence', 'nextStart', 'acceptedFrames', 'availableFrames']));
      const accepted = status === 'accepted';
      assert.deepEqual([data.nextSequence, tick(data.nextStart), data.acceptedFrames],
        [this.next + Number(accepted), this.queued + (accepted ? frames : 0), accepted ? frames : 0]);
      const start = tick(data.nextStart);
      assert.deepEqual([data.status, data.availableFrames],
        [accepted ? 0 : 1, Math.min(this.length - start, preparedCapacity - (start - this.handed))]);
      this.next = data.nextSequence;
      this.queued = start;
    } else if (operation === 'read-audio') {
      assert.ok(shape(data, ['ticket', 'frames', 'samples']) && Number.isSafeInteger(data.frames)
        && 0 <= data.frames && data.frames <= frames && this.handed + data.frames <= this.queued
        && Array.isArray(data.samples) && data.samples.length === data.frames, 'Unexpected prepared PCM block.');
      for (const [index, value] of data.samples.entries()) {
        this.wirePcm.writeInt16LE(fixturePcm16(value), (this.handed + index) * 2);
      }
      this.handed += data.frames;
    } else if (operation === 'present') {
      assert.ok(shape(data, ['ticket', 'pose', 'values']) && ['Waiting', 'Applied', 'Held', 'Released', 'Pause', 'Ended'].includes(data.pose)
        && Array.isArray(data.values) && data.values.length === 1
        && Number.isFinite(data.values[0]) && Math.abs(data.values[0]) <= 1);
      this.presented = tick(fields.position);
      this.poses.set(this.presented, {pose: data.pose, value: data.values[0]});
      if (this.presented === this.length) {
        assert.ok(data.pose === 'Ended' && Math.abs(data.values[0] - this.control.binding['jaw-open']) <= 1e-6);
      }
    } else if (operation === 'flush') {
      assert.ok(shape(data, ['ticket', 'end']) && tick(data.end) === this.length);
      this.flushed = true;
    } else {
      assert.deepEqual(data, {ticket: this.ticket});
      this.terminal = operation === 'close' ? 'closed' : 'canceled';
    }
    return reply;
  }

  async evidence(deadline, report) {
    assert.ok(this.terminal && this.handed > 0 && this.staleRejected && !this.busy,
      'No complete apphost-observed playback and stale generation rejection.');
    await this.pipe.confirmEnd(deadline);
    assert.deepEqual(report.ticket, this.ticket);
    const event = report.events?.['jaw-sustain'];
    const eventTick = tick(event?.tick);
    const [first, last, expected] = this.control.events['jaw-sustain'];
    const eventPose = this.poses.get(eventTick);
    assert.ok(first <= eventTick && eventTick <= last && eventPose?.pose === 'Applied'
      && expected.minimumValue <= eventPose.value && eventPose.value <= expected.maximumValue
      && Number.isFinite(event.value) && Math.abs(eventPose.value - event.value) <= 1e-6,
    'The browser jaw event has no matching live apphost pose reply.');
    const {tick: starvedAt, resumedAt} = report.browser.starvation;
    const heldPose = this.poses.get(starvedAt), resumedPose = this.poses.get(resumedAt);
    assert.ok(Number.isSafeInteger(starvedAt) && Number.isSafeInteger(resumedAt) && 0 < starvedAt && starvedAt < resumedAt
      && resumedAt <= this.presented && heldPose?.pose === 'Applied' && resumedPose?.pose === 'Applied'
      && expected.minimumValue <= heldPose.value && heldPose.value <= expected.maximumValue
      && Math.abs(heldPose.value - resumedPose.value) <= 1e-6,
    'The browser starvation and resume evidence has no matching held apphost pose replies.');
    const prefix = frames => ({frames: String(frames), sha256: createHash('sha256')
      .update(this.wirePcm.subarray(0, frames * 2)).digest('hex')});
    return {
      terminal: this.terminal, ticket: this.ticket, progress: {queued: String(this.queued), handedToPlayback: String(this.handed),
        presented: String(this.presented)},
      wirePcm16: prefix(this.handed), presentedPcm16: prefix(this.presented), staleGenerationRejected: true,
      pipePoses: {event: {tick: eventTick, ...eventPose}, held: {tick: starvedAt, ...heldPose}, resumed: {tick: resumedAt, ...resumedPose}},
    };
  }

  close() {
    this.pipe?.close();
    this.wirePcm.fill(0);
  }
}

export async function openFixturePipe(endpoint, directory, deadline) {
  assert.match(endpoint, endpointPattern);
  return new BoundedPipe(await connectLocal(endpoint, directory, deadline));
}
