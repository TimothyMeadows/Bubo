const digestPattern = /^[a-f0-9]{64}$/;
const sourceLimit = 128 * 1024 * 1024;
const videoTypes = new Set(['video/mp4', 'video/webm']);

function require(condition, message) {
  if (!condition) throw new Error(message);
}

function sample(value) {
  require(typeof value === 'string' && value.length <= 16, 'Source preview ticks must be canonical sample strings.');
  const number = Number(value);
  require(Number.isSafeInteger(number)
    && number >= 0 && String(number) === value, 'Source preview ticks must be canonical sample strings.');
  return number;
}

function pinnedApproval(value, packageSha256, length) {
  const {schemaVersion, purpose, packageSha256: subject, sha256, grantSha256, mimeType, bytes, clock, anchors, expiresAt} = value ?? {};
  require(schemaVersion === 'bubo-performance-source-preview/v1' && purpose === 'local-performance-review'
    && subject === packageSha256 && typeof sha256 === 'string' && sha256.length === 64 && digestPattern.test(sha256)
    && typeof grantSha256 === 'string' && grantSha256.length === 64 && digestPattern.test(grantSha256)
    && videoTypes.has(mimeType) && Number.isSafeInteger(bytes) && bytes > 0 && bytes <= sourceLimit,
  'The private source approval does not identify this candidate and a bounded local video.');
  const {rate, length: lengthText} = clock ?? {};
  const sourceLength = sample(lengthText);
  require(Number.isSafeInteger(rate) && rate > 0 && rate <= 1000000000 && sourceLength > 0
    && sourceLength <= rate * 3600 && typeof expiresAt === 'string' && expiresAt.length <= 32
    && Number.isFinite(Date.parse(expiresAt)), 'The private source approval has an invalid clock or expiry.');
  require(Array.isArray(anchors) && anchors.length >= 2 && anchors.length <= 4096,
    'Supply a bounded master-to-source retime map.');
  const pinned = anchors.map((anchor, index) => {
    require(Array.isArray(anchor) && anchor.length === 2, 'Source retime anchors need a master and source tick.');
    const master = sample(anchor[0]), source = sample(anchor[1]);
    require((index === 0 ? master === 0 : master > sample(anchors[index - 1][0]))
      && master <= length && source <= sourceLength && (index === 0 || source >= sample(anchors[index - 1][1])),
    'Source retime anchors must cover the candidate monotonically within both clocks.');
    return Object.freeze([...anchor]);
  });
  require(sample(pinned.at(-1)[0]) === length, 'The source retime map must reach the end of the candidate.');
  return Object.freeze({schemaVersion, purpose, packageSha256: subject, sha256, grantSha256, mimeType, bytes,
    clock: Object.freeze({rate, length: lengthText}), anchors: Object.freeze(pinned), expiresAt});
}

function mapTime(anchors) {
  const values = anchors.map(([master, source]) => [BigInt(master), BigInt(source)]);
  return position => {
    const master = BigInt(position);
    let left = 0, right = values.length - 1;
    while (right - left > 1) {
      const middle = Math.floor((left + right) / 2);
      if (values[middle][0] <= master) left = middle;
      else right = middle;
    }
    const [from, start] = values[left], [to, end] = values[right];
    const width = to - from;
    return Number(start + (2n * (master - from) * (end - start) + width) / (2n * width));
  };
}

function cancellable(action, signal, retire) {
  return new Promise((resolve, reject) => {
    const aborted = () => reject(signal.reason);
    const settle = () => signal.removeEventListener('abort', aborted);
    signal.addEventListener('abort', aborted, {once: true});
    Promise.resolve().then(() => {
      signal.throwIfAborted();
      return action();
    }).then(value => {
      settle();
      if (signal.aborted) {
        try { retire?.(value); } catch { /* A late result must never be published. */ }
        aborted();
      } else resolve(value);
    }, error => { settle(); reject(error); });
  });
}

function waitForVideo(video, event, signal, start) {
  return new Promise((resolve, reject) => {
    function finish(error) {
      clearTimeout(timeout);
      video.removeEventListener(event, loaded);
      video.removeEventListener('error', failed);
      signal.removeEventListener('abort', aborted);
      if (error) reject(error);
      else resolve();
    }
    function loaded() { finish(); }
    function failed() { finish(new Error('The local source video could not be decoded.')); }
    function aborted() { finish(signal.reason); }
    const timeout = setTimeout(() => finish(new Error('The local source video did not produce a frame.')), 10000);
    video.addEventListener(event, loaded, {once: true});
    video.addEventListener('error', failed, {once: true});
    signal.addEventListener('abort', aborted, {once: true});
    if (signal.aborted) aborted();
    else {
      try { start(); } catch (error) { finish(error); }
    }
  });
}

async function openVideo(bytes, approval, signal) {
  const video = document.createElement('video');
  const image = document.createElement('canvas');
  video.muted = true;
  video.defaultMuted = true;
  video.volume = 0;
  video.preload = 'auto';
  video.playsInline = true;
  const url = URL.createObjectURL(new Blob([bytes], {type: approval.mimeType}));
  function dispose() {
    image.width = 0;
    image.height = 0;
    video.pause();
    video.removeAttribute('src');
    URL.revokeObjectURL(url);
    video.load();
  }
  try {
    await waitForVideo(video, 'loadeddata', signal, () => { video.src = url; });
    require(Number.isFinite(video.duration) && video.duration > 0
      && video.duration + 1 / approval.clock.rate >= sample(approval.clock.length) / approval.clock.rate,
    'The decoded private video does not cover its approved source clock.');
    require(video.videoWidth > 0 && video.videoHeight > 0, 'The private source has no decoded image.');
    const scale = Math.min(1, 1920 / video.videoWidth, 1080 / video.videoHeight);
    image.width = Math.max(1, Math.round(video.videoWidth * scale));
    image.height = Math.max(1, Math.round(video.videoHeight * scale));
    const context = image.getContext('2d');
    require(context, 'The browser cannot sample the private source video.');
    return {image, dispose,
      async seek(seconds) {
        const target = Math.min(video.duration, seconds);
        if (target !== video.currentTime) {
          await waitForVideo(video, 'seeked', signal, () => { video.currentTime = target; });
        }
      },
      publish() {
        signal.throwIfAborted();
        context.drawImage(video, 0, 0, image.width, image.height);
      }
    };
  } catch (error) {
    dispose();
    throw error;
  }
}

export async function prepareLocalReviewSource(local, packageSha256, length, externalSignal) {
  if (local == null) return null;
  const approval = pinnedApproval(local.approval, packageSha256, length);
  const {read, assertCurrent, open = openVideo} = local;
  require(typeof read === 'function' && typeof assertCurrent === 'function' && typeof open === 'function',
    'A private local source reader and current rights check are required.');
  const lifetime = new AbortController();
  const signal = externalSignal ? AbortSignal.any([lifetime.signal, externalSignal]) : lifetime.signal;
  const deadline = Date.parse(approval.expiresAt);
  function current() {
    try { return !signal.aborted && Date.now() < deadline && assertCurrent(approval) === true; }
    catch { return false; }
  }
  const authorize = () => require(current(), 'The exact private source preview is no longer authorized.');
  const whileAuthorized = (action, retire) => cancellable(() => {
    authorize();
    signal.throwIfAborted();
    return action();
  }, signal, retire);
  const setupDeadline = setTimeout(() => lifetime.abort(new Error('The private source preview did not open before its deadline.')),
    Math.max(0, Math.min(20000, deadline - Date.now())));
  let decoder;
  try {
    const input = await whileAuthorized(() => read(approval, signal));
    authorize();
    require(input instanceof Uint8Array && input.byteLength === approval.bytes, 'The private video differs from its approved size.');
    const bytes = new Uint8Array(input);
    const digest = new Uint8Array(await whileAuthorized(() => globalThis.crypto.subtle.digest('SHA-256', bytes)));
    authorize();
    require(Array.from(digest, byte => byte.toString(16).padStart(2, '0')).join('') === approval.sha256,
      'The private video differs from its approved bytes.');
    decoder = await whileAuthorized(() => open(bytes, approval, signal), value => value?.dispose?.());
    authorize();
    require(decoder?.image != null && typeof decoder.seek === 'function' && typeof decoder.dispose === 'function'
      && typeof decoder.publish === 'function',
      'The private video decoder does not support synchronized seeking and disposal.');
  } catch (error) {
    lifetime.abort();
    decoder?.dispose?.();
    throw error;
  } finally {
    clearTimeout(setupDeadline);
  }
  const map = mapTime(approval.anchors);
  let disposed = false, seeking = false, moving = false, requested = null, presented = null, expiryTimer;
  function dispose() {
    if (disposed) return;
    disposed = true;
    clearTimeout(expiryTimer);
    signal.removeEventListener('abort', dispose);
    lifetime.abort();
    decoder.dispose();
  }
  function expire() {
    const remaining = deadline - Date.now();
    if (remaining <= 0) { dispose(); return; }
    expiryTimer = setTimeout(expire, Math.min(remaining, 2147483647));
    expiryTimer?.unref?.();
  }
  signal.addEventListener('abort', dispose, {once: true});
  expire();
  function tolerable(frame) {
    return frame !== null && requested !== null && (frame === requested
      || moving && requested > frame && (requested - frame) * 24 <= approval.clock.rate);
  }
  async function drive() {
    seeking = true;
    try {
      while (!disposed && requested !== presented && requested !== null) {
        authorize();
        const target = requested;
        const seekDeadline = setTimeout(() => lifetime.abort(new Error('The private source video did not seek in time.')), 10000);
        try {
          await whileAuthorized(() => decoder.seek(target / approval.clock.rate, signal));
          authorize();
          if (tolerable(target)) {
            decoder.publish();
            presented = target;
          }
        } finally {
          clearTimeout(seekDeadline);
        }
      }
    } catch {
      dispose();
    } finally {
      seeking = false;
    }
  }
  return {dispose, present(master, visible, playing) {
    if (disposed) return null;
    if (!current()) { dispose(); return null; }
    if (!visible) { requested = null; return null; }
    moving = playing;
    requested = map(master);
    if (!seeking && requested !== presented) void drive();
    if (disposed || !current()) { dispose(); return null; }
    const displayable = tolerable(presented);
    return {image: displayable ? decoder.image : null, sourceTick: requested,
      presentedTick: displayable ? presented : null, sourceRate: approval.clock.rate, pending: requested !== presented};
  }};
}
