import {playableAudio, playbackBounds, range, tick} from './performance-clock.mjs';
import {readPerformancePackage} from './performance-package.mjs';
import {prepareLocalReviewSource} from './performance-review-source.mjs';
import {bindPerformanceReview, prepareSealedThreePerformance, threeGltfNodeResolver} from './threejs-performance.mjs';
import {createWebAudioPerformanceTransport} from './web-audio-performance.mjs';

const digestPattern = /^[a-f0-9]{64}$/;
const assetIdPattern = /^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$/;
const views = ['close-up', 'three-quarter', 'gameplay'];
const passes = ['picture-and-audio', 'muted-motion', 'audio-only'];
const noteKinds = new Set(['cue', 'tracking-loss', 'retime-anchor', 'lip-closure', 'worst-frame']);
const audioLimit = 128 * 1024 * 1024;

function require(condition, message) {
  if (!condition) throw new Error(message);
}

function isDigest(value) {
  return typeof value === 'string' && value.length === 64 && digestPattern.test(value);
}

function namedClip(animations, name) {
  const matches = animations.filter(clip => clip.name === name);
  require(matches.length === 1, 'The reviewed package needs one exact imported clip named ' + name + '.');
  return matches[0];
}

function pinReviewNotes(diagnostics, packageSha256) {
  if (diagnostics == null) return [];
  const {packageSha256: subject, notes} = diagnostics;
  require(subject === packageSha256 && Array.isArray(notes) && notes.length <= 2048,
    'Private notes must be bounded and identify this exact package.');
  return notes.map(note => {
    const {kind, tick: start, endTick, label} = note ?? {};
    require(noteKinds.has(kind) && typeof label === 'string' && label.length <= 160
      && !/[\u0000-\u001f\u007f]/.test(label), 'Invalid private review annotation.');
    const from = tick(start, 'Diagnostic tick');
    return Object.freeze({kind, tick: from, endTick: tick(endTick ?? from, 'Diagnostic end'), label});
  });
}

const localDialogueError = 'Supply only the separately approved local audio bytes and exact playable interval for this package.';

function canonicalSample(value) {
  if (typeof value !== 'string' || value.length > 16) return NaN;
  const sample = Number(value);
  return Number.isSafeInteger(sample) && sample >= 0 && String(sample) === value ? sample : NaN;
}

function pinLocalDialogue(local) {
  if (local == null) return null;
  const {approval, bytes} = local;
  require(approval && bytes instanceof Uint8Array && bytes.length > 0 && bytes.length <= audioLimit, localDialogueError);
  const {assetId, sha256, playableStart, playableEnd, sampleRate, decodedFrames} = approval;
  const start = canonicalSample(playableStart);
  const end = canonicalSample(playableEnd);
  require(typeof assetId === 'string' && assetId.length <= 80 && assetId.trim() === assetId
    && assetIdPattern.test(assetId) && isDigest(sha256)
    && Number.isSafeInteger(sampleRate) && sampleRate > 0 && sampleRate <= 1000000000
    && Number.isSafeInteger(decodedFrames) && decodedFrames <= sampleRate * 3600
    && start < end && end <= decodedFrames,
  localDialogueError);
  return {approval: {assetId, sha256, playableStart, playableEnd, sampleRate, decodedFrames}, bytes: new Uint8Array(bytes)};
}

function verifyWaveClock(bytes, sampleRate, frames) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const invalid = 'The local dialogue must be one bounded RIFF/WAVE PCM or float stream.';
  require(bytes.length >= 44 && view.getUint32(0) === 0x52494646 // RIFF
    && view.getUint32(4, true) === bytes.length - 8 && view.getUint32(8) === 0x57415645, invalid); // WAVE

  let chunks = 0;
  function readChunk(offset, boundary) {
    require(boundary - offset >= 8 && ++chunks <= 64, invalid);
    const tag = view.getUint32(offset);
    const length = view.getUint32(offset + 4, true);
    const start = offset + 8;
    const end = start + length;
    const next = end + (length & 1);
    require(next <= boundary && (!(length & 1) || view.getUint8(end) === 0), invalid);
    return {tag, length, start, next};
  }

  const list = 0x4c495354; // LIST
  function verifyList(start, length) {
    require(length >= 4 && view.getUint32(start) !== 0x7761766c, invalid); // wavl, an alternate audio data list
    const boundary = start + length;
    for (let offset = start + 4; offset < boundary;) {
      const child = readChunk(offset, boundary);
      if (child.tag === list) verifyList(child.start, child.length);
      offset = child.next;
    }
  }

  let format = 0, alignment = 0, channels = 0, dataLength = 0, factFrames;
  for (let offset = 12; offset < bytes.length;) {
    const {tag, length, start, next} = readChunk(offset, bytes.length);
    offset = next;
    if (tag === 0x666d7420) { // fmt
      require(!alignment && (length === 16 || (length === 18 && view.getUint16(start + 16, true) === 0)), invalid);
      format = view.getUint16(start, true);
      channels = view.getUint16(start + 2, true);
      const rate = view.getUint32(start + 4, true);
      alignment = view.getUint16(start + 12, true);
      const bits = view.getUint16(start + 14, true);
      require((channels === 1 || channels === 2)
        && ((format === 1 && [16, 24, 32].includes(bits)) || (format === 3 && bits === 32))
        && alignment === channels * bits / 8 && view.getUint32(start + 8, true) === rate * alignment, invalid);
      require(rate === sampleRate, 'Local WAV native sample rate differs from its approval.');
    } else if (tag === 0x64617461) { // data
      require(alignment && !dataLength && length > 0 && length % alignment === 0, invalid);
      dataLength = length;
    } else if (tag === 0x66616374) { // fact
      require(factFrames === undefined && length >= 4, invalid);
      factFrames = view.getUint32(start, true);
    } else if (tag === list) verifyList(start, length);
  }
  require(dataLength > 0, invalid);
  require(format !== 3 || factFrames !== undefined, 'Local IEEE float WAV needs a fact frame count.');
  require(dataLength / alignment === frames, 'Local WAV native frame count differs from its approval.');
  require(factFrames === undefined || factFrames === frames, 'Local WAV fact frame count differs from its PCM data.');
  return channels;
}

function releaseDialogue(dialogue) {
  if (!dialogue) return;
  try { dialogue.transport.dispose(); }
  finally { dialogue.gain.disconnect(); }
}

async function verifyDialogueBytes({approval, bytes}, signal) {
  const digest = new Uint8Array(await globalThis.crypto.subtle.digest('SHA-256', bytes));
  signal?.throwIfAborted();
  require(Array.from(digest, byte => byte.toString(16).padStart(2, '0')).join('') === approval.sha256,
    'The local dialogue bytes differ from the approved take.');
  return verifyWaveClock(bytes, approval.sampleRate, approval.decodedFrames);
}

async function bindLocalDialogue(context, local, channels, sealed, signal) {
  const audio = playableAudio(sealed);
  if (!audio) {
    require(local == null, 'A silent package does not admit a local dialogue take.');
    return null;
  }
  const approval = local?.approval;
  const {rate} = playbackBounds(sealed);
  require(approval?.assetId === audio.assetId
    && approval.playableStart === sealed.audio.playableStart && approval.playableEnd === sealed.audio.playableEnd
    && approval.sampleRate === rate, localDialogueError);
  require(context?.sampleRate === rate && typeof context.decodeAudioData === 'function'
    && typeof context.createGain === 'function', 'The review AudioContext must use the approved sample clock.');
  const buffer = await context.decodeAudioData(local.bytes.buffer);
  signal?.throwIfAborted();
  require(buffer.sampleRate === rate && buffer.length === approval.decodedFrames && buffer.numberOfChannels === channels,
    'Decoded local dialogue differs from its approved sample rate, frame count or WAV channels.');
  const gain = context.createGain();
  try {
    gain.connect(context.destination);
    const transport = createWebAudioPerformanceTransport({context, destination: gain, resolveBuffer(assetId) {
      require(assetId === approval.assetId, 'The review transport was asked for another audio asset.');
      return buffer;
    }});
    return {gain, transport, assetId: audio.assetId, sha256: approval.sha256, start: audio.start};
  } catch (error) {
    gain.disconnect();
    throw error;
  }
}

function createFrameStep(frameRate, rate, length) {
  const declared = frameRate ?? 60;
  let numerator, denominator;
  if (typeof declared === 'number') {
    const [whole, fraction = ''] = String(declared).split('.');
    numerator = BigInt(whole + fraction);
    denominator = 10n ** BigInt(fraction.length);
  } else {
    numerator = BigInt(declared.numerator);
    denominator = BigInt(declared.denominator);
  }
  const ticksPerRate = denominator * BigInt(rate);
  const count = Number((BigInt(length) * numerator + ticksPerRate - 1n) / ticksPerRate);
  const frameTick = index => Number((2n * BigInt(index) * ticksPerRate + numerator) / (2n * numerator));
  const at = index => index >= count ? length : Math.min(length, frameTick(index));
  return (position, direction) => {
    const target = position + (direction === 1 ? 1 : 0);
    let left = 0, right = count;
    while (left < right) {
      const middle = Math.floor((left + right) / 2);
      if (at(middle) < target) left = middle + 1;
      else right = middle;
    }
    return at(direction === 1 ? left : Math.max(0, left - 1));
  };
}

/**
 * Open one local, unqualified reviewer preview. The caller supplies its exact
 * engine build, file reader, renderer, selected cameras and separately approved
 * audio. Its render loop calls present(). The only model loaded is the sealed
 * package's own actor, using the caller's installed Three.js GLTFLoader.
 */
export async function openThreePerformanceReview({
  THREE, GLTFLoader, runtime, cameras, render, audioContext, localAudio, localSource, diagnostics, signal, now, releaseActor
}) {
  const {engine, buildSha256: engineBuildSha256, packageSha256, inventory, read} = runtime ?? {};
  require(engine === 'THREEJS' && isDigest(engineBuildSha256) && isDigest(packageSha256)
    && typeof GLTFLoader === 'function' && typeof render === 'function'
    && (releaseActor === undefined || typeof releaseActor === 'function'),
  'Supply the selected Three.js build, its trusted GLTFLoader and a local render port.');
  require(views.every(name => cameras?.[name]?.isCamera)
    && new Set(views.map(name => cameras[name])).size === views.length,
  'Supply distinct close-up, three-quarter and actual gameplay cameras.');
  const selectedCameras = Object.fromEntries(views.map(name => [name, cameras[name]]));
  signal?.throwIfAborted();
  let selectedAudio = pinLocalDialogue(localAudio);
  let sealed, rate, length, frameStep, notes = pinReviewNotes(diagnostics, packageSha256);
  let dialogue, source, imported, actor, mixer, action, bodyClip, player, closing;

  async function retireActor(acquired) {
    if (!acquired) return;
    acquired.scene?.removeFromParent();
    await releaseActor?.(acquired);
  }

  async function release() {
    selectedAudio = null;
    const playback = player?.dispose();
    try {
      try { source?.dispose(); }
      finally { releaseDialogue(dialogue); }
    } finally {
      dialogue = null;
      source = null;
      mixer?.stopAllAction();
      mixer?.uncacheRoot(actor);
      notes = [];
      const acquired = imported;
      imported = null;
      actor = null;
      await Promise.all([playback, retireActor(acquired)]);
    }
  }

  function close() {
    closing ??= Promise.resolve().then(release);
    return closing;
  }

  async function initialize() {
    const channels = selectedAudio ? await verifyDialogueBytes(selectedAudio, signal) : undefined;
    signal?.throwIfAborted();
    const candidate = await readPerformancePackage({inventory, read, packageSha256, signal});
    signal?.throwIfAborted();
    const {bindings, glb} = candidate;
    sealed = candidate.sealed;
    const bounds = playbackBounds({...sealed, frameRate: bindings.frameRate});
    ({rate, length} = bounds);
    frameStep = createFrameStep(bindings.frameRate, rate, length);
    for (const note of notes) {
      range(note.tick, 0, length, 'Diagnostic tick');
      range(note.endTick, note.tick, length, 'Diagnostic end');
    }
    const admittedSource = await prepareLocalReviewSource(localSource, packageSha256, length, signal);
    if (signal?.aborted) {
      admittedSource?.dispose();
      signal.throwIfAborted();
    }
    source = admittedSource;

    const manager = new THREE.LoadingManager();
    manager.setURLModifier(url => {
      require(typeof url === 'string' && /^(blob:|data:)/.test(url), 'The review actor requires an external resource.');
      return url;
    });
    {
      const acquired = await new GLTFLoader(manager).parseAsync(glb, '');
      if (signal?.aborted) {
        await retireActor(acquired);
        signal.throwIfAborted();
      }
      imported = acquired;
      actor = acquired.scene;
    }
    const audioBinding = bindLocalDialogue(audioContext, selectedAudio, channels, sealed, signal);
    selectedAudio = null;
    const admittedDialogue = await audioBinding;
    if (signal?.aborted) {
      releaseDialogue(admittedDialogue);
      signal.throwIfAborted();
    }
    dialogue = admittedDialogue;
    const resolveNode = threeGltfNodeResolver(imported);
    const performance = prepareSealedThreePerformance(sealed, bindings, resolveNode);
    const clip = namedClip(imported.animations, sealed.clip);
    if (bindings.bodyClip != null) {
      bodyClip = namedClip(imported.animations, bindings.bodyClip);
      const faceTracks = new Set(performance.bindings.map(binding => binding.trackName));
      range(bodyClip.duration, 0, 3600, 'Review body clip duration');
      require(bodyClip !== clip && bodyClip.tracks.every(track => !faceTracks.has(track.name)),
        'The review body clip conflicts with the declared facial bindings.');
      mixer = new THREE.AnimationMixer(actor);
      action = mixer.clipAction(bodyClip);
      action.setLoop(THREE.LoopOnce, 1).play();
      action.clampWhenFinished = true;
    }
    player = bindPerformanceReview({THREE, actor, performance, clip, rigFingerprint: sealed.rigFingerprint,
      resolveNode, audio: dialogue?.transport, now, releaseMs: 0});
    await player.prepare();
    signal?.throwIfAborted();
    await player.scrub(0);
    signal?.throwIfAborted();
    player.present();
    mixer?.setTime(0);
  }

  let rejectOnAbort;
  const interrupted = signal && new Promise((_, reject) => { rejectOnAbort = reject; });
  function abort() {
    void close().catch(() => {});
    rejectOnAbort(signal.reason);
  }
  signal?.addEventListener('abort', abort, {once: true});
  try {
    const initializing = initialize();
    await (interrupted ? Promise.race([initializing, interrupted]) : initializing);
    signal?.throwIfAborted();
  } catch (error) {
    const releasing = close().catch(() => {});
    if (!signal?.aborted) await (interrupted ? Promise.race([releasing, interrupted]) : releasing);
    signal?.throwIfAborted();
    throw error;
  } finally {
    signal?.removeEventListener('abort', abort);
  }

  let view = 'gameplay', pass = 'picture-and-audio', speed = 1;
  const ready = () => require(!closing, 'The performance review is closed.');
  function inspect() {
    return {...player.inspect(), view, pass, speed, rate, length, packageSha256, engineBuildSha256,
      clip: sealed.clip, rigFingerprint: sealed.rigFingerprint, bodyClip: bodyClip?.name ?? null,
      audio: dialogue ? {assetId: dialogue.assetId, sha256: dialogue.sha256, start: dialogue.start,
        end: dialogue.start + length} : null};
  }

  function present() {
    ready();
    player.present();
    const frame = inspect();
    if (action && pass !== 'audio-only') {
      action.paused = false;
      action.enabled = true;
      mixer.setTime(Math.min(frame.tick / rate, bodyClip.duration));
    }
    const sourceView = source?.present(frame.tick, pass !== 'audio-only', frame.state === 'playing');
    render({actor, camera: selectedCameras[view], frame, ...(sourceView ? {sourceView} : {})});
    return frame;
  }

  async function scrub(sample) {
    const wasEnded = player.inspect().state === 'ended';
    await player.scrub(sample);
    if (wasEnded) await player.setRate(speed);
  }

  async function seek(position) {
    ready();
    const sample = range(tick(position, 'Review seek'), 0, length, 'Review seek');
    if (player.observeLoss()) return present();
    if (player.inspect().state === 'playing') await player.seek(sample);
    else await scrub(sample);
    return present();
  }

  return Object.freeze({
    actor, inspect, present, seek,
    diagnostics() { return [...notes]; },
    async play() {
      ready();
      if (player.observeLoss()) return present();
      const current = player.inspect();
      if (current.state === 'ended' || current.tick === length) await scrub(0);
      await player.play();
      return present();
    },
    async pause() {
      ready();
      if (!player.observeLoss() && player.inspect().state !== 'ended') await player.pause();
      return present();
    },
    async setSpeed(value) {
      ready();
      require(value === 0.5 || value === 1, 'Select normal or half-speed review playback.');
      player.observeLoss();
      if (player.inspect().state !== 'ended') await player.setRate(value);
      speed = value;
      return present();
    },
    async step(direction) {
      ready();
      require(direction === -1 || direction === 1, 'Step exactly one frame backwards or forwards.');
      if (player.observeLoss()) return present();
      if (player.inspect().state === 'playing') {
        await player.pause();
        if (player.inspect().state === 'ended') return present();
      }
      player.present();
      return seek(frameStep(player.inspect().tick, direction));
    },
    selectView(value) {
      ready();
      require(views.includes(value), 'Unknown review camera.');
      view = value;
      return present();
    },
    selectPass(value) {
      ready();
      require(passes.includes(value) && (value !== 'audio-only' || dialogue), 'Review pass is unavailable.');
      pass = value;
      actor.visible = value !== 'audio-only';
      if (dialogue) dialogue.gain.gain.value = value === 'muted-motion' ? 0 : 1;
      return present();
    },
    dispose: close
  });
}
