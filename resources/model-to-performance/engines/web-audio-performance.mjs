/**
 * Bridge a host-owned AudioContext and pre-admitted AudioBuffers to the
 * performance sample clock. The host resolves assets and resumes audio under
 * its normal user activation policy.
 */
export function createWebAudioPerformanceTransport({context, destination = context?.destination, resolveBuffer, leadSeconds = 0.02}) {
  if (!context || typeof context.getOutputTimestamp !== 'function' || destination?.context !== context
      || typeof resolveBuffer !== 'function' || !Number.isFinite(leadSeconds) || leadSeconds < 0 || leadSeconds > 0.25)
    throw new Error('Provide a host AudioContext with output timestamps and its verified audio resolver.');

  let range;
  let buffer;
  let source;
  let scheduledAt;
  let position = 0;
  let lastObserved = 0;
  let speed = 1;
  let retired = false;
  let terminal = false;

  function ready() {
    if (retired || !range || !buffer) throw new Error('Prepare a playable audio interval first.');
  }

  function stopSource() {
    if (!source) return;
    const active = source;
    source = undefined;
    try { active.stop(); } finally { active.disconnect(); }
  }

  function read() {
    if (!source) return {state: terminal ? 'ended' : 'paused', tick: position};
    if (context.state !== 'running') return {state: 'lost', tick: lastObserved};
    const {contextTime} = context.getOutputTimestamp();
    if (!Number.isFinite(contextTime) || contextTime < 0) return {state: 'lost', tick: lastObserved};
    if (contextTime < scheduledAt) return {state: 'scheduled', tick: position};
    const tick = Math.min(range.length, position + Math.floor((contextTime - scheduledAt) * range.rate * speed));
    lastObserved = tick;
    return {state: tick >= range.length ? 'ended' : 'playing', tick};
  }

  function suspendSource() {
    const sample = read();
    position = sample.tick;
    stopSource();
    terminal = false;
    return sample;
  }

  function start() {
    ready();
    if (source) return;
    terminal = position === range.length;
    if (terminal) return;
    if (context.state !== 'running') throw new Error('Resume the host AudioContext before starting dialogue.');
    scheduledAt = context.currentTime + leadSeconds;
    const node = context.createBufferSource();
    try {
      node.buffer = buffer;
      node.playbackRate.value = speed;
      node.connect(destination);
      node.start(scheduledAt, (range.start + position) / range.rate, (range.length - position) / range.rate);
      lastObserved = position;
      source = node;
    } catch (error) {
      node.disconnect();
      throw error;
    }
  }

  return Object.freeze({
    async prepare(asset, {signal}) {
      if (retired || !asset || typeof asset.assetId !== 'string' || !asset.assetId
          || ![asset.rate, asset.start, asset.length].every(Number.isSafeInteger)
          || asset.rate <= 0 || asset.start < 0 || asset.length <= 0 || !Number.isSafeInteger(asset.start + asset.length))
        throw new Error('Provide the exact admitted audio interval.');
      signal.throwIfAborted();
      stopSource();
      range = undefined;
      buffer = undefined;
      const selected = await resolveBuffer(asset.assetId, {signal});
      signal.throwIfAborted();
      if (retired || !selected || selected.sampleRate !== asset.rate || selected.length < asset.start + asset.length)
        throw new Error('Decoded audio rate or interval does not match its admission.');
      range = {...asset};
      buffer = selected;
      position = 0;
      speed = 1;
      terminal = false;
    },
    read,
    play({signal}) {
      signal.throwIfAborted();
      start();
    },
    pause({signal}) {
      signal.throwIfAborted();
      const sample = suspendSource();
      if (sample.state === 'lost') return sample;
    },
    seek(tick, {signal}) {
      signal.throwIfAborted();
      ready();
      if (!Number.isSafeInteger(tick) || tick < 0 || tick > range.length) throw new Error('Seek exceeds the playable interval.');
      const restart = Boolean(source);
      const sample = suspendSource();
      if (sample.state === 'lost') return sample;
      position = tick;
      if (restart) start();
    },
    setRate(value, {signal}) {
      signal.throwIfAborted();
      ready();
      if (!Number.isFinite(value) || value < 0.25 || value > 4) throw new Error('Playback rate is outside 0.25 through 4.');
      const restart = Boolean(source);
      const sample = suspendSource();
      if (sample.state === 'lost') return sample;
      speed = value;
      if (restart) start();
    },
    stop() {
      stopSource();
      position = 0;
      terminal = false;
    },
    dispose() {
      retired = true;
      try { stopSource(); }
      finally {
        buffer = undefined;
        resolveBuffer = undefined;
        range = undefined;
        position = 0;
        terminal = false;
      }
    }
  });
}
