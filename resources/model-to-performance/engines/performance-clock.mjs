const activeActors = new WeakSet();
const activeTransports = new WeakSet();
const clockStates = new Set(['scheduled', 'playing', 'paused', 'ended', 'lost']);

function fail(message) {
  throw new Error(message);
}

export function tick(value, label) {
  if (typeof value === 'string' && /^(0|[1-9][0-9]*)$/.test(value)) value = Number(value);
  if (!Number.isSafeInteger(value) || value < 0) fail(label + ' must be an exact, nonnegative sample position.');
  return value;
}

export function range(value, min, max, label) {
  if (!Number.isFinite(value) || value < min || value > max) fail(label + ' is outside its declared range.');
  return value;
}

function silentClock(now, length, rate) {
  let position = 0, started, speed = 1;
  const sample = () => started === undefined ? position
    : Math.min(length, position + Math.max(0, Math.round((now() - started) * rate * speed / 1000)));
  return {
    prepare() { position = 0; started = undefined; speed = 1; },
    play() { if (started === undefined) started = now(); },
    pause() { position = sample(); started = undefined; },
    seek(value) { position = value; if (started !== undefined) started = now(); },
    setRate(value) { position = sample(); speed = value; if (started !== undefined) started = now(); },
    stop() { position = 0; started = undefined; },
    read() {
      const current = sample();
      return {tick: current, state: started === undefined ? 'paused' : current >= length ? 'ended' : 'playing'};
    }
  };
}

export function playbackBounds(performance) {
  const rate = tick(performance.clock?.rate, 'Clock rate');
  const length = tick(performance.clock?.length, 'Clock length');
  range(rate, 1, 1000000000, 'Clock rate');
  range(length, 1, rate * 3600, 'Clock length');
  const duration = length / rate;
  const outputRate = performance.frameRate;
  const frameDuration = typeof outputRate === 'number' ? 1 / outputRate
    : outputRate ? tick(outputRate.denominator, 'Frame-rate denominator')
    / tick(outputRate.numerator, 'Frame-rate numerator') : 1 / 60;
  range(frameDuration, 1 / 240, 3600, 'Output frame duration');
  return {rate, length, duration, frameDuration};
}

export function playableAudio(sealed) {
  if (sealed.audio === undefined || sealed.audio === null) return null;
  const {assetId, playableStart, playableEnd} = sealed.audio;
  const start = tick(playableStart, 'Playable start');
  const end = tick(playableEnd, 'Playable end');
  if (typeof assetId !== 'string' || !assetId.trim() || end - start !== tick(sealed.clock.length, 'Clock length'))
    fail('The audio interval does not match the sealed playback duration.');
  return {assetId, start};
}

export function bindClockedPerformance(options) {
  return bindClock(options, false);
}

/** Bind the local review controller with paused sampling from the ready state. */
export function bindClockedPerformanceReview(options) {
  return bindClock(options, true);
}

function bindClock({
  actor, performance, curves, audio, now = () => globalThis.performance.now(), releaseMs = 100
}, review) {
  if (!actor || activeActors.has(actor) || typeof now !== 'function') fail('A free actor instance and a renderer clock are required.');
  const {rate, length} = playbackBounds(performance);
  range(releaseMs, 0, 1000, 'Interrupt release');
  let transport;
  let asset = null;
  if (performance.audio !== null) {
    const {assetId, start} = performance.audio ?? {};
    if (typeof assetId !== 'string' || !assetId.trim()) fail('A voiced package requires its exact audio asset ID.');
    const offset = tick(start, 'Audio interval start');
    tick(offset + length, 'Audio interval end');
    asset = {assetId, start: offset, length, rate};
    if (!audio || !['prepare', 'play', 'pause', 'seek', 'setRate', 'stop', 'read'].every(key => typeof audio[key] === 'function'))
      fail('A voiced package requires a sample-position audio transport.');
    if (activeTransports.has(audio)) fail('An audio transport already belongs to another performance.');
    transport = audio;
  } else {
    transport = silentClock(now, length, rate);
  }
  activeActors.add(actor);
  activeTransports.add(transport);
  let state = 'bound';
  let flight = null;
  let generation = 0;
  let releasing = null;
  let disposal;
  let prepared = false;
  let retirement;
  const owned = curve => !curve.ownsTarget || curve.ownsTarget();
  const resetPose = () => { for (const curve of curves) if (owned(curve)) curve.reset(); };
  let lastTime = 0;

  function requireTargets() {
    if (curves.every(owned)) return;
    // Stop the audio without writing a partial pose. Cleanup may still restore
    // the channels that remain on this actor.
    if (state === 'playing' || state === 'paused') endPlayback(false);
    fail('A bound facial target changed or left its actor.');
  }

  function enforce(...from) {
    if (flight || !from.includes(state)) fail('Operation is unavailable during ' + state + '.');
  }

  async function change(method, args, next, prior, stopImmediately = false) {
    const controller = new AbortController();
    const id = ++generation;
    const operation = {generation: id, signal: controller.signal};
    const task = Promise.resolve().then(async () => {
      if (prior && stopImmediately) {
        // A transport may finish an operation after abort. Silence it now and again
        // after the stale operation settles, so a late restart cannot become audible.
        const silence = Promise.resolve().then(() => {
          controller.signal.throwIfAborted();
          return transport.stop(operation);
        });
        await Promise.allSettled([prior, silence]);
      } else if (prior) {
        await Promise.allSettled([prior]);
      }
      controller.signal.throwIfAborted();
      const control = ['seek', 'pause', 'setRate'].includes(method);
      if (control && playbackLost()) return false;
      // Dispatch is deferred. Targets can change after the caller last presented
      // or even after the public control returned its pending promise.
      if (control || method === 'play') requireTargets();
      const outcome = await transport[method](...args, operation);
      // The transport's own output sample may have failed after our preflight.
      return !(control && outcome?.state === 'lost');
    });
    flight = {task, controller};
    try {
      const applied = await task;
      controller.signal.throwIfAborted();
      if (id !== generation) return;
      if (applied) state = next;
      else {
        // Ending must not drain the control that just detected the loss.
        flight = null;
        endPlayback(true);
      }
    } finally {
      if (flight?.task === task) flight = null;
    }
  }

  async function halt(next, ease = false, holdPose = false) {
    if (state === 'disposed') return;
    // Enter the new generation synchronously before an old prepare or seek can finish.
    ++generation;
    const prior = flight;
    prior?.controller.abort(new Error('Performance generation retired.'));
    state = next;
    releasing = ease && releaseMs
      ? {started: now(), channels: curves.filter(owned).map(curve => ({curve, apply: curve.release()}))} : null;
    if (!releasing && !holdPose) resetPose();
    await change('stop', [], next, prior?.task, next !== 'ended');
  }

  function endPlayback(lost) {
    const ending = halt('ended', false, !lost);
    retirement = ending;
    const clear = () => { if (retirement === ending) retirement = undefined; };
    void ending.then(clear, clear);
  }

  function playbackLost() {
    return state === 'playing' && transport.read().state === 'lost';
  }

  return Object.freeze({
    async prepare() {
      if (retirement) await retirement;
      enforce('bound', 'ready', 'ended');
      requireTargets();
      lastTime = 0;
      prepared = false;
      releasing = null;
      resetPose();
      const id = generation + 1;
      await change('prepare', [asset], 'ready');
      if (generation === id) prepared = true;
    },
    play() {
      enforce('ready', 'paused');
      if (!prepared) fail('Prepare the performance before play.');
      requireTargets();
      if (releasing) {
        releasing = null;
        resetPose();
      }
      return change('play', [], 'playing');
    },
    pause() {
      enforce('playing');
      return change('pause', [], 'paused');
    },
    resume() {
      enforce('paused');
      requireTargets();
      return change('play', [], 'playing');
    },
    async seek(position) {
      if (retirement) await retirement;
      enforce('ready', 'playing', 'paused', 'ended');
      const destination = range(tick(position, 'Seek'), 0, length, 'Seek');
      return change('seek', [destination], state === 'ended' ? 'paused' : state);
    },
    setRate(value) {
      enforce('ready', 'playing', 'paused');
      return change('setRate', [range(value, 0.25, 4, 'Playback rate')], state);
    },
    interrupt() { return halt(prepared ? 'ready' : 'bound', state === 'playing' || state === 'paused'); },
    stop() { return halt(prepared ? 'ready' : 'bound'); },
    reset() { prepared = false; lastTime = 0; return halt('bound'); },
    present(detail = 'full') {
      if (!['full', 'reduced', 'culled'].includes(detail)) fail('Unknown facial presentation detail.');
      if (releasing) {
        const amount = Math.max(0, Math.min(1, (now() - releasing.started) / releaseMs));
        for (const {curve, apply} of releasing.channels) if (owned(curve)) apply(amount);
        if (amount === 1) releasing = null;
        return;
      }
      if (state !== 'playing' && state !== 'paused') return;
      const sample = transport.read();
      if (!clockStates.has(sample?.state)) fail('Audio transport returned unknown playback state.');
      if (sample.state === 'lost') {
        endPlayback(true);
        return;
      }
      // The host's clock callback may itself recycle an actor.
      requireTargets();
      if (sample.state === 'scheduled' && !review) {
        resetPose();
        return;
      }
      const position = range(tick(sample.tick, 'Playback position'), 0, length, 'Playback position');
      lastTime = position;
      if (detail === 'culled') resetPose();
      else for (const curve of curves) {
        if (detail === 'reduced' && !curve.reduced) curve.reset();
        else curve.apply(position / rate, detail);
      }
      if (sample.state === 'ended') endPlayback(false);
    },
    inspect() { return {state, tick: lastTime, generation, pending: Boolean(flight)}; },
    dispose() {
      if (!disposal) disposal = halt('disposed').finally(() => {
        activeActors.delete(actor);
        activeTransports.delete(transport);
      });
      return disposal;
    },
    ...(review ? {
      observeLoss() {
        if (!playbackLost()) return false;
        endPlayback(true);
        return true;
      },
      async scrub(position) {
        if (retirement) await retirement;
        enforce('ready', 'paused', 'ended');
        const destination = range(tick(position, 'Seek'), 0, length, 'Seek');
        releasing = null;
        await change('seek', [destination], 'paused');
        lastTime = destination;
      }
    } : {})
  });
}
