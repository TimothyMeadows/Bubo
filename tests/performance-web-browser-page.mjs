import {bindBabylonPerformance} from '/engines/babylonjs-performance.mjs';
import {bindPhaserPerformance} from '/engines/phaserjs-performance.mjs';
import {readPerformancePackage} from '/engines/performance-package.mjs';
import {createWebAudioPerformanceTransport} from '/engines/web-audio-performance.mjs';

const packageSha256 = document.querySelector('#package-digest').content;
const demand = (result, message) => { if (!result) throw new Error(message); };
const near = (left, right, epsilon = 1e-5) => Math.abs(left - right) <= epsilon;
const waitFrame = () => new Promise(resolve => requestAnimationFrame(resolve));
const digest = async bytes => Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', bytes)),
  value => value.toString(16).padStart(2, '0')).join('');
async function readBytes(url, maxBytes) {
  const response = await fetch(url);
  demand(response.ok && Number(response.headers.get('Content-Length')) <= maxBytes, 'Unexpected fixture asset response');
  return new Uint8Array(await response.arrayBuffer());
}

function readFixturePackage(digest, packageUrl = '/asset/package.json') {
  return readPerformancePackage({
    inventory: ['package.json', 'bindings.json', 'performance.glb'], packageSha256: digest,
    read: (name, {maxBytes}) => readBytes(name === 'package.json' ? packageUrl : '/asset/' + name, maxBytes)
  });
}

function observeDecodedAudio(context, buffer, start, end) {
  const rate = buffer.sampleRate, sources = [], events = [];
  function position(source) {
    const {when, offset} = source.starts[0];
    const {contextTime} = context.getOutputTimestamp();
    if (contextTime < when) return null;
    return Math.min(end - start, Math.round(offset * rate) - start + Math.floor((contextTime - when) * rate));
  }
  const original = Object.getOwnPropertyDescriptor(context, 'createBufferSource');
  const create = context.createBufferSource.bind(context);
  context.createBufferSource = () => {
    const node = create(), index = sources.length;
    const source = {starts: [], stops: 0, disconnects: 0};
    const nativeStart = node.start.bind(node), nativeStop = node.stop.bind(node), nativeDisconnect = node.disconnect.bind(node);
    sources.push(source);
    node.start = (when, offset, duration) => {
      nativeStart(when, offset, duration);
      demand(node.buffer === buffer && node.playbackRate.value === 1, 'The scheduled source does not play the exact decoded fixture.');
      source.starts.push({when, offset, duration});
      events.push({event: 'start', index, when, offsetSamples: Math.round(offset * rate), durationSamples: Math.round(duration * rate)});
    };
    node.stop = (...args) => {
      const outputAtStop = position(source);
      nativeStop(...args);
      demand(args.length === 0, 'The old decoded audio source must stop immediately.');
      source.stops++;
      events.push({event: 'stop', index, outputAtStop});
    };
    node.disconnect = (...args) => {
      nativeDisconnect(...args);
      source.disconnects++;
      events.push({event: 'disconnect', index});
    };
    return node;
  };
  return {
    events,
    assertStarted(count, tick) {
      const active = sources.at(-1), scheduled = active?.starts[0];
      demand(sources.length === count && active.starts.length === 1 && !active.stops && !active.disconnects
        && Number.isFinite(scheduled.when) && near(scheduled.offset * rate, start + tick)
        && near(scheduled.duration * rate, end - start - tick)
        && sources.slice(0, -1).every(source => source.stops === 1 && source.disconnects === 1),
      'Actual AudioBufferSource scheduling, playable offset, duration or retirement disagrees.');
      const expected = sources.slice(0, -1).flatMap((_, index) =>
        [{event: 'start', index}, {event: 'stop', index}, {event: 'disconnect', index}]);
      expected.push({event: 'start', index: count - 1});
      demand(events.length === expected.length && events.every(({event, index}, position) =>
        event === expected[position].event && index === expected[position].index),
      'An old decoded audio source survived rescheduling.');
    },
    assertStopped(count) {
      demand(sources.length === count && sources.every(source =>
        source.starts.length === 1 && source.stops === 1 && source.disconnects === 1),
      'Pausing, seeking while paused or interrupting left an unexpected decoded source.');
    },
    outputTick: () => position(sources.at(-1)),
    restore() {
      if (original) Object.defineProperty(context, 'createBufferSource', original);
      else delete context.createBufferSource;
    }
  };
}

async function pausePlayback(face, audio, clock, sourceCount, verifyPresentation, render = () => {}) {
  const outputBefore = clock.outputTick();
  demand(Number.isSafeInteger(outputBefore) && outputBefore > 0,
    'Pause must start while the decoded source is playing at a nonzero position.');
  await face.pause();
  clock.assertStopped(sourceCount);
  const {outputAtStop} = clock.events.findLast(row => row.event === 'stop' && row.index === sourceCount - 1);
  face.present();
  render('paused');
  const tick = face.inspect().tick;
  demand(Number.isSafeInteger(outputAtStop) && outputBefore <= tick && tick <= outputAtStop,
    'Pause lost the position independently bracketed by the issued decoded audio source.');
  demand(audio.read().state === 'paused' && audio.read().tick === tick, 'The paused transport lost the retained face position.');
  const pose = verifyPresentation(tick, outputBefore, outputAtStop);
  await waitFrame();
  await waitFrame();
  face.present();
  render('held');
  demand(face.inspect().tick === tick && audio.read().state === 'paused' && audio.read().tick === tick,
    'The paused presentation advanced after retiring the decoded source.');
  const heldPose = verifyPresentation(tick, outputBefore, outputAtStop);
  return {tick, outputBefore, outputAtStop, pose, heldPose};
}

async function playingSamples(face, clock, minimumTick, count, rate, verifyPresentation, render = () => {}) {
  const deadline = performance.now() + 3000, samples = [];
  let previous = minimumTick;
  while (performance.now() < deadline && samples.length < count) {
    await waitFrame();
    const outputBefore = clock.outputTick();
    face.present();
    const outputAfter = clock.outputTick();
    const tick = face.inspect().tick;
    render();
    if (outputBefore === null || outputAfter === null || tick <= previous) continue;
    const driftSamples = Math.max(0, outputBefore - tick, tick - outputAfter);
    demand(driftSamples <= rate / 60, 'Presented sample drifted over one 60 Hz frame from the issued Web Audio source.');
    samples.push({tick, outputBefore, outputAfter, driftSamples, pose: verifyPresentation(tick, outputBefore, outputAfter)});
    previous = tick;
  }
  demand(samples.length === count, 'The issued Web Audio source did not produce distinct advancing presented samples.');
  return samples;
}

function instanceResolver(gltf, instance) {
  return (index, primitive) => {
    const pointer = primitive === undefined ? '/nodes/' + index : '/meshes/' + gltf.nodes[index].mesh + '/primitives/' + primitive;
    const matches = [...instance.meshes, ...instance.transformNodes].filter(node =>
      node._internalMetadata?.gltf?.pointers?.includes(pointer));
    demand(matches.length === 1, 'Fixture glTF pointer does not select exactly one imported node: ' + pointer);
    return matches[0];
  };
}

const fixtureMorphs = [
  ['blink.left', 'BlinkLeft', 0, 0], ['blink.left', 'BlinkLeft', 1, 0],
  ['blink.right', 'BlinkRight', 0, 1], ['blink.right', 'BlinkRight', 1, 1]
];
const sameValues = (left, right, tolerance) => left.length === right.length
  && left.every((value, index) => near(value, right[index], tolerance));
const sameRotation = (left, right) => sameValues(left, right, 1e-4) || sameValues(left, right.map(value => -value), 1e-4);

function actorFaceFixture(gltf, bindings, resolve) {
  const channels = bindings.channels.filter(channel => channel.kind === 'shapeKeyWeight');
  const faceIndex = gltf.nodes.findIndex(node => node.name === 'SmithFace');
  const mesh = gltf.meshes[gltf.nodes[faceIndex]?.mesh];
  demand(mesh?.primitives.length === 2 && channels.length === fixtureMorphs.length, 'The fixture lost its two face primitives.');
  const parts = [resolve(faceIndex, 0), resolve(faceIndex, 1)];
  demand(parts[0] !== parts[1] && parts[0].morphTargetManager !== parts[1].morphTargetManager,
    'Distinct glTF face primitives must have their own imported morph managers.');
  const targets = fixtureMorphs.map(([id, name, primitive, targetIndex]) => {
    const matching = channels.filter(row => row.id === id && row.name === name && row.node === faceIndex
      && row.primitive === primitive && row.targetIndex === targetIndex);
    const target = parts[primitive].morphTargetManager.getTarget(targetIndex);
    demand(matching.length === 1 && target.name === name && mesh.extras.targetNames[targetIndex] === name,
      'The expected blink is not bound to the exact glTF primitive and imported morph target.');
    return target;
  });
  demand(new Set(targets).size === fixtureMorphs.length, 'Facial target objects are aliased.');
  const jawIndex = gltf.nodes.findIndex(node => node.name === 'Jaw');
  const jawChannels = bindings.channels.filter(channel => channel.kind === 'boneRotation');
  const [bone] = jawChannels;
  demand(jawChannels.length === 1 && bone.id === 'jaw.open' && bone.name === 'Jaw' && bone.node === jawIndex
    && bone.path === 'rotation' && sameValues(bone.axis, [1, 0, 0]), 'The fixture lost its intended local Jaw rotation binding.');
  const jaw = resolve(jawIndex);
  const measure = () => ({morphs: targets.map(target => target.influence), jaw: jaw.rotationQuaternion.asArray()});
  const strengthAt = position => 1 - Math.abs(position - 24000) / 24000;
  function verify(tick, outputBefore = tick, outputAfter = tick) {
    const amount = strengthAt(tick);
    const left = .075 + .75 * amount, right = .16 * amount;
    const [x, , , w] = bone.neutralQuaternion;
    const angle = Math.atan2(x, w) + .15 * amount;
    const expectedRotation = [Math.sin(angle), 0, 0, Math.cos(angle)];
    const actual = measure();
    demand(sameValues(actual.morphs, [left, left, right, right], 2e-4),
      'Applied per-primitive blink weights disagree with the authored fixture at tick ' + tick);
    demand(sameRotation(actual.jaw, expectedRotation), 'Applied local Jaw rotation disagrees at tick ' + tick);
    const limits = [strengthAt(outputBefore), strengthAt(outputAfter)];
    if (outputBefore <= 24000 && outputAfter >= 24000) limits.push(1);
    const observedAmount = (actual.morphs[0] - .075) / .75;
    demand(observedAmount >= Math.min(...limits) - 3e-4 && observedAmount <= Math.max(...limits) + 3e-4,
      'The actual Babylon blink disagrees with the observed decoded Web Audio output interval.');
    return actual;
  }
  return {jaw, targets, verify};
}

async function verifyBabylonAudio(context, {actor, sealed, bindings, faceGroup, resolveNode, Quaternion, scene, actorFace, images}) {
  const digestFromDriver = document.querySelector('#babylon-audio-digest').content;
  const {sealed: diagnostic} = await readFixturePackage(digestFromDriver, '/babylon-audio-package.json');
  demand(diagnostic.glb.sha256 === sealed.glb.sha256 && diagnostic.bindings.sha256 === sealed.bindings.sha256
    && digestFromDriver !== packageSha256, 'The voiced diagnostic package lost its separate identity or exact original animation.');
  const bytes = await readBytes('/babylon-diagnostic.wav', 103000);
  const audioSha256 = await digest(bytes);
  const decoded = await context.decodeAudioData(bytes.buffer);
  demand(decoded.sampleRate === 24000 && decoded.length === 50500, 'Babylon requires the exact decoded 24 kHz fixture.');
  const gain = context.createGain();
  gain.gain.value = .08;
  gain.connect(context.destination);
  const audio = createWebAudioPerformanceTransport({context, destination: gain, resolveBuffer: async asset => {
    demand(asset === diagnostic.audio.assetId, 'Wrong Babylon diagnostic audio asset.');
    return decoded;
  }});
  const face = bindBabylonPerformance({actor, sealed: diagnostic, bindings, rigFingerprint: diagnostic.rigFingerprint,
    faceGroup, resolveNode, Quaternion, audio, releaseMs: 0});
  const clock = observeDecodedAudio(context, decoded, 1200, 49200);
  const sample = (minimum, count) => playingSamples(face, clock, minimum, count, 24000, actorFace.verify, () => scene.render());
  try {
    await face.prepare();
    await face.play();
    clock.assertStarted(1, 0);
    const initial = await sample(0, 12);
    const pausedRenders = [];
    const paused = await pausePlayback(face, audio, clock, 1, actorFace.verify, phase => {
      const previousRender = scene.getRenderId();
      scene.render();
      const renderId = scene.getRenderId();
      demand(renderId > previousRender, 'Babylon did not render the presented ' + phase + ' audio pose.');
      const file = 'babylon-' + phase + '.png';
      images[file] = scene.getEngine().getRenderingCanvas().toDataURL('image/png');
      pausedRenders.push({phase, file, renderId});
    });
    demand(pausedRenders.length === 2 && pausedRenders[1].renderId > pausedRenders[0].renderId
      && images[pausedRenders[0].file] === images[pausedRenders[1].file],
    'Babylon did not preserve the same rendered pose across two distinct paused frames.');
    await face.seek('24000');
    face.present();
    const seekTick = face.inspect().tick;
    demand(seekTick === 24000 && audio.read().tick === seekTick, 'Babylon did not seek both actual audio and face.');
    clock.assertStopped(1);
    actorFace.verify(seekTick);
    await face.resume();
    clock.assertStarted(2, seekTick);
    const resumed = await sample(seekTick, 2);
    await face.seek('36000');
    clock.assertStarted(3, 36000);
    const playingSeek = await sample(36000, 2);
    await face.interrupt();
    demand(audio.read().tick === 0, 'Babylon interruption did not retire actual audio.');
    clock.assertStopped(3);
    actorFace.verify(0);
    const samples = [...initial, ...resumed, ...playingSeek];
    return {audioSha256, audioSampleRate: decoded.sampleRate, audioFrames: decoded.length,
      diagnosticPackageSha256: digestFromDriver, maxDriftSamples: Math.max(...samples.map(row => row.driftSamples)),
      observedFrames: samples.length, pauseTick: paused.tick, paused, pausedRenders, seekTick, resumeTick: resumed[0].tick,
      playingSeekTick: playingSeek[0].tick, sourceEvents: clock.events, samples};
  } finally {
    try { await face.dispose(); }
    finally { clock.restore(); gain.disconnect(); }
  }
}

async function babylonProof(images, context, {sealed, bindings, glb}) {
  const {Engine, Scene, Vector3, ArcRotateCamera, HemisphericLight, Quaternion, ImportMeshAsync} =
    await import('@babylonjs/core/index.js');
  const {GLTFLoaderAnimationStartMode} = await import('@babylonjs/loaders/glTF/index.js');
  const jsonLength = new DataView(glb).getUint32(12, true);
  const gltf = JSON.parse(new TextDecoder().decode(new Uint8Array(glb, 20, jsonLength)));
  const canvas = document.querySelector('#babylon');
  const engine = new Engine(canvas, true, {preserveDrawingBuffer: true, stencil: true});
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true;
  let face1, face2;
  try {
    new HemisphericLight('fixture-key', new Vector3(0.3, 0.8, 1), scene).intensity = 1.2;
    const load = () => ImportMeshAsync(new Uint8Array(glb), scene, {
      pluginExtension: '.glb', pluginOptions: {gltf: {animationStartMode: GLTFLoaderAnimationStartMode.NONE}}
    });
    const first = await load(), second = await load();
    const root1 = first.meshes[0], root2 = second.meshes[0];
    const bounds = root1.getHierarchyBoundingVectors(true);
    const center = bounds.min.add(bounds.max).scale(.5);
    const extent = bounds.max.subtract(bounds.min);
    const spread = Math.max(extent.x, extent.y, extent.z);
    root1.position.x -= spread * .42;
    root2.position.x += spread * .42;
    const camera = new ArcRotateCamera('fixture-camera', Math.PI / 2, Math.PI / 2 - .08, spread * 2.45, center, scene);
    const resolve1 = instanceResolver(gltf, first), resolve2 = instanceResolver(gltf, second);
    const faceGroup1 = first.animationGroups.find(group => group.name === sealed.clip);
    const bodyGroup = first.animationGroups.find(group => group.name === bindings.bodyClip);
    demand(faceGroup1 && bodyGroup && !faceGroup1.isStarted, 'The sealed body or facial clip is unavailable.');
    let time1 = 0, time2 = 0;
    face1 = bindBabylonPerformance({actor: root1, sealed, bindings, rigFingerprint: sealed.rigFingerprint,
      faceGroup: faceGroup1, resolveNode: resolve1, Quaternion, now: () => time1, releaseMs: 0});
    face2 = bindBabylonPerformance({actor: root2, sealed, bindings, rigFingerprint: sealed.rigFingerprint,
      faceGroup: second.animationGroups.find(group => group.name === sealed.clip), resolveNode: resolve2,
      Quaternion, now: () => time2, releaseMs: 0});
    const actor1 = actorFaceFixture(gltf, bindings, resolve1), actor2 = actorFaceFixture(gltf, bindings, resolve2);
    demand(actor1.jaw !== actor2.jaw && actor1.targets.every(target => !actor2.targets.includes(target)),
      'The two actors share imported facial targets.');
    const nodeIndex = name => gltf.nodes.findIndex(node => node.name === name);
    const handIndex = nodeIndex('HandR'), hammerIndex = nodeIndex('Hammer');
    const hand = resolve1(handIndex), hammer = resolve1(hammerIndex);
    demand(gltf.nodes[handIndex]?.children?.includes(hammerIndex) && hammer.parent === hand
      && hand.parent === resolve1(nodeIndex('Root')) && !hammer.isDescendantOf(actor1.jaw)
      && bodyGroup.targetedAnimations.some(item => item.target === hand),
    'The exact ForgeIdle hand hierarchy or equipment parent is missing.');
    const hammerWorld = () => Array.from(hammer.computeWorldMatrix(true).asArray());
    bodyGroup.play(true);
    bodyGroup.pause();
    bodyGroup.goToFrame(bodyGroup.from);
    await face1.prepare();
    await face2.prepare();
    await scene.whenReadyAsync();
    scene.render();
    const idle = actor1.verify(0), otherIdle = actor2.verify(0);
    const hold = hand.position.asArray(), attached = hammer.position.asArray(), worldHammer = hammerWorld();
    images['babylon-neutral.png'] = canvas.toDataURL('image/png');
    await face1.play();
    await face2.play();
    time1 = 1000;
    face1.present();
    face2.present();
    scene.render();
    demand(face1.inspect().tick === 24000 && face2.inspect().tick === 0, 'Independent actor clocks failed at the first peak.');
    const peak = actor1.verify(24000);
    actor2.verify(0);
    demand(sameValues(hand.position.asArray(), hold) && sameValues(hammerWorld(), worldHammer),
      'Isolated facial sampling moved the ForgeIdle hand or hammer world transform.');
    images['babylon-peak.png'] = canvas.toDataURL('image/png');
    demand(images['babylon-peak.png'] !== images['babylon-neutral.png'], 'The face change did not reach the rendered pixels.');
    const gameplayTarget = camera.target.clone(), gameplayRadius = camera.radius;
    camera.setTarget(gameplayTarget.add(new Vector3(-spread * .42, 0, 0)));
    camera.radius = spread * 1.15;
    scene.render();
    images['babylon-closeup.png'] = canvas.toDataURL('image/png');
    camera.setTarget(gameplayTarget);
    camera.radius = gameplayRadius;
    time2 = 520;
    face2.present();
    demand(face2.inspect().tick === 12480 && face1.inspect().tick === 24000, 'Actors did not sample distinct nonzero ticks.');
    const otherPose = actor2.verify(12480);
    actor1.verify(24000);
    await face1.pause();
    time1 = 1420;
    face1.present();
    demand(face1.inspect().tick === 24000, 'A paused face clock advanced.');
    bodyGroup.goToFrame((bodyGroup.from + bodyGroup.to) / 2);
    scene.render();
    const handMoved = hand.position.asArray(), movedHammer = hammerWorld();
    demand(!sameValues(handMoved, hold) && !sameValues(movedHammer, worldHammer)
      && sameValues(hammer.position.asArray(), attached) && hammer.parent === hand,
    'Isolated ForgeIdle body sampling did not move the attached hammer with its hand.');
    actor1.verify(24000);
    actor2.verify(12480);
    await face1.seek('40000');
    face1.present();
    demand(face1.inspect().tick === 40000, 'A paused absolute seek did not sample the first face.');
    const afterSeek = actor1.verify(40000);
    await face1.resume();
    time1 += 100;
    face1.present();
    demand(face1.inspect().tick === 42400, 'Resume did not continue at the exact face clock.');
    actor1.verify(42400);
    await face1.interrupt();
    const interrupted = actor1.verify(0), otherAfterInterruption = actor2.verify(12480);
    demand(face2.inspect().state === 'playing' && face2.inspect().tick === 12480,
      'Interrupting one actor stopped or moved the other actor.');
    await face1.dispose();
    await face2.dispose();
    demand(face1.inspect().state === 'disposed' && face2.inspect().state === 'disposed', 'Face teardown was incomplete.');
    const audio = await verifyBabylonAudio(context, {actor: root1, sealed, bindings, faceGroup: faceGroup1,
      resolveNode: resolve1, Quaternion, scene, actorFace: actor1, images});
    const gl = canvas.getContext('webgl2') ?? canvas.getContext('webgl');
    const debug = gl.getExtension('WEBGL_debug_renderer_info');
    return {engine: Engine.Version, renderer: debug ? gl.getParameter(debug.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER),
      webGLVersion: engine.webGLVersion, glbSha256: sealed.glb.sha256, rigFingerprint: sealed.rigFingerprint,
      bodyClip: bodyGroup.name, faceClip: faceGroup1.name, actorCount: 2, idle, otherIdle, peak, otherPose, afterSeek,
      interrupted, otherAfterInterruption, handBefore: hold, handAfter: handMoved, hammerParent: hammer.parent.name,
      hammerWorldBefore: worldHammer, hammerWorldAfterBody: movedHammer,
      pauseTick: 24000, seekTick: 40000, resumeTick: 42400, secondActorTick: 12480, disposed: true, audio};
  } finally {
    await face1?.dispose();
    await face2?.dispose();
    scene.dispose();
    engine.dispose();
  }
}

function atlasFixture() {
  const canvas = document.createElement('canvas');
  canvas.width = 64;
  canvas.height = 32;
  const draw = canvas.getContext('2d');
  for (const offset of [0, 32]) {
    draw.fillStyle = offset ? '#f8be55' : '#80cee8';
    draw.fillRect(offset, 0, 32, 32);
    draw.fillStyle = '#162d43';
    draw.fillRect(offset + 8, 10, 4, offset ? 1 : 5);
    draw.fillRect(offset + 20, 10, 4, 5);
    draw.fillRect(offset + 11, 22, 10, 2);
  }
  const rect = x => ({frame: {x, y: 0, w: 32, h: 32}, rotated: false, trimmed: false,
    spriteSourceSize: {x: 0, y: 0, w: 32, h: 32}, sourceSize: {w: 32, h: 32}});
  return {canvas, data: {frames: {rest: rect(0), wink: rect(32)}, meta: {size: {w: 64, h: 32}}}};
}

async function phaserProof(images, context, sourcePackage) {
  const atlas = atlasFixture();
  images['phaser-atlas.png'] = atlas.canvas.toDataURL('image/png');
  const Phaser = globalThis.Phaser;
  demand(Phaser && context.state === 'running', 'Actual Phaser and running Web Audio are required.');
  const {game, scene, body, sprite, other} = await new Promise(resolve => {
    const game = new Phaser.Game({type: Phaser.CANVAS, width: 480, height: 192, parent: 'phaser',
      banner: false, backgroundColor: '#141d31', audio: {noAudio: true}, scene: {create() {
        this.textures.addAtlas('fixture-expression', atlas.canvas, atlas.data);
        const body = this.add.rectangle(130, 140, 80, 80, 0x6d7794);
        const sprite = this.add.sprite(130, 72, 'fixture-expression', 'rest').setScale(3);
        const other = this.add.sprite(320, 72, 'fixture-expression', 'rest').setScale(3);
        resolve({game, scene: this, body, sprite, other});
      }}});
  });
  const bytes = await readBytes('/diagnostic.wav', 204800);
  const audioSha256 = await digest(bytes);
  const sound = await context.decodeAudioData(bytes.buffer);
  demand(sound.length === 101000 && sound.sampleRate === 48000, 'The exact diagnostic WAV did not decode as expected.');
  const gain = context.createGain();
  gain.gain.value = .08;
  gain.connect(context.destination);
  const transport = createWebAudioPerformanceTransport({context, destination: gain, resolveBuffer: async asset => {
    demand(asset === 'fixture-220hz', 'Wrong diagnostic audio asset');
    return sound;
  }});
  const handoff = {schemaVersion: 'hephaera-performance-atlas/v1', engine: 'PHASERJS',
    sourcePackageSha256: sourcePackage.sha256,
    texture: 'fixture-expression', neutral: 'rest', clock: {rate: 48000, length: '96000'},
    audio: {assetId: 'fixture-220hz', playableStart: '2400', playableEnd: '98400'},
    frames: [{at: '0', frame: 'rest'}, {at: '2400', frame: 'wink'}, {at: '60000', frame: 'rest'}]};
  const face = bindPhaserPerformance({sprite, handoff, audio: transport});
  const clock = observeDecodedAudio(context, sound, 2400, 98400);
  const frameAt = tick => tick >= 2400 && tick < 60000 ? 'wink' : 'rest';
  function verifyFrame(tick, outputBefore = tick, outputAfter = tick) {
    demand(sprite.frame.name === frameAt(tick) && other.frame.name === 'rest',
      'Phaser did not apply the verified frame for the decoded audio sample on only the intended sprite.');
    if (frameAt(outputBefore) === frameAt(outputAfter))
      demand(sprite.frame.name === frameAt(outputBefore), 'Phaser frame disagrees with the independently observed Web Audio output interval.');
    return sprite.frame.name;
  }
  const sample = (minimum, count) => playingSamples(face, clock, minimum, count, 48000, verifyFrame);
  try {
    await face.prepare();
    await waitFrame();
    images['phaser-neutral.png'] = game.canvas.toDataURL('image/png');
    await face.play();
    clock.assertStarted(1, 0);
    const initial = await sample(2399, 3);
    const playedTick = initial[0].tick;
    demand(playedTick < 60000 && sprite.frame.name === 'wink', 'Phaser missed the advancing wink playback interval.');
    await waitFrame();
    images['phaser-peak.png'] = game.canvas.toDataURL('image/png');
    demand(images['phaser-peak.png'] !== images['phaser-neutral.png'] && other.frame.name === 'rest',
      'Phaser did not draw distinct frames on separate sprites.');
    const paused = await pausePlayback(face, transport, clock, 1, verifyFrame);
    await face.seek('80000');
    face.present();
    demand(face.inspect().tick === 80000, 'The paused seek missed the neutral atlas tick.');
    verifyFrame(80000);
    await face.seek('32000');
    face.present();
    demand(face.inspect().tick === 32000, 'The backward seek missed the wink tick.');
    verifyFrame(32000);
    clock.assertStopped(1);
    await face.resume();
    clock.assertStarted(2, 32000);
    const resumed = await sample(32000, 2);
    const resumeTick = resumed[0].tick;
    demand(resumeTick < 60000 && sprite.frame.name === 'wink', 'Phaser resumed outside the wink atlas interval.');
    await face.seek('76000');
    clock.assertStarted(3, 76000);
    const playingSeek = await sample(76000, 2);
    await face.seek('40000');
    clock.assertStarted(4, 40000);
    const beforeInterrupt = await sample(40000, 2);
    demand(beforeInterrupt.at(-1).pose === 'wink' && sprite.frame.name === 'wink',
      'Phaser interruption must start from an actually displayed non-neutral wink.');
    await face.interrupt();
    clock.assertStopped(4);
    demand(sprite.frame.name === 'rest' && other.frame.name === 'rest' && transport.read().tick === 0,
      'Skipped dialogue did not release the face and stop its audio.');
    demand(body.x === 130 && body.y === 140 && body.scene === scene, 'Face playback changed the host body layer.');
    await face.dispose();
    demand(face.inspect().state === 'disposed', 'Phaser face teardown is incomplete.');
    const samples = [...initial, ...resumed, ...playingSeek, ...beforeInterrupt];
    return {engine: Phaser.VERSION, renderer: game.renderer.type === Phaser.CANVAS ? 'Canvas' : 'unexpected',
      atlas: handoff, atlasTexture: atlas.data, atlasFrames: ['rest', 'wink'], playedTick,
      pauseTick: paused.tick, paused, resumeTick,
      playingSeekTick: playingSeek[0].tick, maxDriftSamples: Math.max(...samples.map(row => row.driftSamples)),
      interrupted: {before: beforeInterrupt.at(-1), after: sprite.frame.name}, sourceEvents: clock.events, samples,
      audioSha256, audioSampleRate: sound.sampleRate, audioFrames: sound.length, independentSprites: 2, disposed: true};
  } finally {
    try { await face.dispose(); }
    finally { clock.restore(); gain.disconnect(); game.destroy(true); }
  }
}

const button = document.querySelector('#run');
button.addEventListener('click', async () => {
  let babylonAudio, phaserAudio, result;
  try {
    const target = new URL(location.href).searchParams.get('engine');
    if (target !== 'phaser') babylonAudio = new AudioContext({sampleRate: 24000});
    if (target !== 'babylon') phaserAudio = new AudioContext({sampleRate: 48000});
    await Promise.all([babylonAudio?.resume(), phaserAudio?.resume()]);
    const source = {...await readFixturePackage(packageSha256), sha256: packageSha256};
    const {sealed, bindings} = source;
    demand(sealed.clock.rate === 24000 && sealed.clock.length === '48000'
      && sealed.audio == null && bindings.bodyClip === 'ForgeIdle', 'The exact source must be the unvoiced Blender fixture.');
    result = {images: {}};
    if (babylonAudio) result.babylon = await babylonProof(result.images, babylonAudio, source);
    if (phaserAudio) result.phaser = await phaserProof(result.images, phaserAudio, source);
  } catch (error) {
    result = {error: error.stack};
  } finally {
    try { await Promise.all([babylonAudio?.close(), phaserAudio?.close()]); }
    catch (error) { if (!result?.error) result = {error: error.stack}; }
    window.performanceProof = result;
  }
}, {once: true});
button.disabled = false;
