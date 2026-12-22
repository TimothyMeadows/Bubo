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

function instanceResolver(gltf, instance) {
  return (index, primitive) => {
    const pointer = primitive === undefined ? '/nodes/' + index : '/meshes/' + gltf.nodes[index].mesh + '/primitives/' + primitive;
    const matches = [...instance.meshes, ...instance.transformNodes].filter(node =>
      node._internalMetadata?.gltf?.pointers?.includes(pointer));
    demand(matches.length === 1, 'Fixture glTF pointer does not select exactly one imported node: ' + pointer);
    return matches[0];
  };
}

async function verifyBabylonAudio(context, {actor, sealed, bindings, faceGroup, resolveNode, Quaternion, scene}) {
  const digestFromDriver = document.querySelector('#babylon-audio-digest').content;
  const {sealed: diagnostic} = await readPerformancePackage({
    inventory: ['package.json', 'bindings.json', 'performance.glb'], packageSha256: digestFromDriver,
    read: (name, {maxBytes}) => readBytes(name === 'package.json' ? '/babylon-audio-package.json' : '/asset/' + name, maxBytes)
  });
  demand(diagnostic.glb.sha256 === sealed.glb.sha256, 'The diagnostic audio changed the approved geometry and animation.');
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
  try {
    await face.prepare();
    await face.play();
    const deadline = performance.now() + 3000;
    const differences = [];
    let presented;
    while (performance.now() < deadline && differences.length < 12) {
      await waitFrame();
      face.present();
      const clock = audio.read();
      presented = face.inspect().tick;
      if (clock.state === 'playing' && presented > 0) differences.push(Math.abs(presented - clock.tick));
      scene.render();
    }
    demand(differences.length === 12 && !differences.some((value, index) => value > 400 && differences[index + 1] > 400),
      'Babylon face and Web Audio sustained drift greater than one 60 Hz frame.');
    await face.pause();
    face.present();
    const pauseTick = face.inspect().tick;
    await waitFrame();
    face.present();
    demand(face.inspect().tick === pauseTick && audio.read().tick === pauseTick, 'Babylon actual audio pause advanced.');
    await face.seek('24000');
    face.present();
    const seekTick = face.inspect().tick;
    demand(seekTick === 24000 && audio.read().tick === seekTick, 'Babylon did not seek both actual audio and face.');
    await face.resume();
    const resumeDeadline = performance.now() + 3000;
    do {
      await waitFrame();
      face.present();
      presented = face.inspect().tick;
    } while (presented === seekTick && performance.now() < resumeDeadline);
    demand(presented > seekTick, 'Babylon actual audio never resumed.');
    await face.interrupt();
    demand(audio.read().tick === 0, 'Babylon interruption did not retire actual audio.');
    return {audioSha256, audioSampleRate: decoded.sampleRate, audioFrames: decoded.length,
      maxDriftSamples: Math.max(...differences), observedFrames: differences.length, pauseTick, seekTick, resumeTick: presented};
  } finally {
    await face.dispose();
    gain.disconnect();
  }
}

async function babylonProof(images, context) {
  const {Engine, Scene, Vector3, ArcRotateCamera, HemisphericLight, Quaternion, ImportMeshAsync} =
    await import('@babylonjs/core/index.js');
  const {GLTFLoaderAnimationStartMode} = await import('@babylonjs/loaders/glTF/index.js');
  const {sealed, bindings, glb} = await readPerformancePackage({
    inventory: ['package.json', 'bindings.json', 'performance.glb'], packageSha256,
    read: (name, {maxBytes}) => readBytes('/asset/' + name, maxBytes)
  });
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
    const morph1 = bindings.channels.filter(channel => channel.kind === 'shapeKeyWeight');
    const morphs = resolve => morph1.map(channel => resolve(channel.node, channel.primitive)
      .morphTargetManager.getTarget(channel.targetIndex).influence);
    const bone = bindings.channels.find(channel => channel.kind === 'boneRotation');
    const jaw = resolve1(bone.node);
    const hand = bodyGroup.targetedAnimations.find(item => item.target.name === 'HandR')?.target;
    const hammer = first.meshes.find(node => node.name === 'Hammer');
    demand(hand && hammer, 'The fixture lost its independently animated hand or equipment.');
    bodyGroup.play(true);
    bodyGroup.pause();
    bodyGroup.goToFrame(bodyGroup.from);
    await face1.prepare();
    await face2.prepare();
    await scene.whenReadyAsync();
    const idle = morphs(resolve1), otherIdle = morphs(resolve2);
    const jawIdle = jaw.rotationQuaternion.asArray();
    const hold = hand.position.asArray(), attached = hammer.position.asArray(), worldHammer = hammer.getAbsolutePosition().asArray();
    scene.render();
    images['babylon-neutral.png'] = canvas.toDataURL('image/png');
    await face1.play();
    await face2.play();
    time1 = 1000;
    face1.present();
    face2.present();
    scene.render();
    const peak = morphs(resolve1), otherPeak = morphs(resolve2);
    const jawPeak = jaw.rotationQuaternion.asArray();
    demand(face1.inspect().tick === 24000 && peak[0] > .5 && near(peak[0], peak[1])
      && peak[0] > peak[2] && near(peak[2], peak[3]), 'The asymmetric split-primitive face peak was lost.');
    demand(otherPeak.every((value, index) => near(value, otherIdle[index])), 'The second actor inherited the first actor pose.');
    demand(jawPeak.some((value, index) => !near(value, jawIdle[index])), 'The mixed local jaw rotation did not change.');
    demand(hold.every((value, index) => near(hand.position.asArray()[index], value)), 'Facial sampling moved the hand.');
    images['babylon-peak.png'] = canvas.toDataURL('image/png');
    demand(images['babylon-peak.png'] !== images['babylon-neutral.png'], 'The face change did not reach the rendered pixels.');
    const gameplayTarget = camera.target.clone(), gameplayRadius = camera.radius;
    camera.setTarget(gameplayTarget.add(new Vector3(-spread * .42, 0, 0)));
    camera.radius = spread * 1.15;
    scene.render();
    images['babylon-closeup.png'] = canvas.toDataURL('image/png');
    camera.setTarget(gameplayTarget);
    camera.radius = gameplayRadius;
    await face1.pause();
    time1 = 1420;
    face1.present();
    demand(face1.inspect().tick === 24000, 'A paused face clock advanced.');
    bodyGroup.goToFrame((bodyGroup.from + bodyGroup.to) / 2);
    face1.present();
    scene.render();
    const handMoved = hand.position.asArray(), movedHammer = hammer.getAbsolutePosition().asArray();
    demand(handMoved.some((value, index) => !near(value, hold[index]))
      && movedHammer.some((value, index) => !near(value, worldHammer[index]))
      && hammer.position.asArray().every((value, index) => near(value, attached[index])),
    'The original body loop or parented prop movement is missing.');
    demand(morphs(resolve1).every((value, index) => near(value, peak[index])), 'Body motion reset a paused face.');
    await face1.seek('40000');
    face1.present();
    const afterSeek = morphs(resolve1);
    demand(face1.inspect().tick === 40000 && afterSeek[0] < peak[0], 'A paused absolute seek did not sample the face.');
    await face1.resume();
    time1 += 100;
    face1.present();
    demand(face1.inspect().tick === 42400, 'Resume did not continue at the exact face clock.');
    time2 = 520;
    face2.present();
    demand(face2.inspect().tick === 12480, 'The two independently clocked actors lost their positions.');
    await face1.interrupt();
    demand(morphs(resolve1).every((value, index) => near(value, idle[index])), 'Interrupted face did not return to neutral.');
    await face1.dispose();
    await face2.dispose();
    demand(face1.inspect().state === 'disposed' && face2.inspect().state === 'disposed', 'Face teardown was incomplete.');
    const audio = await verifyBabylonAudio(context, {actor: root1, sealed, bindings, faceGroup: faceGroup1,
      resolveNode: resolve1, Quaternion, scene});
    const gl = canvas.getContext('webgl2') ?? canvas.getContext('webgl');
    const debug = gl.getExtension('WEBGL_debug_renderer_info');
    return {engine: Engine.Version, renderer: debug ? gl.getParameter(debug.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER),
      webGLVersion: engine.webGLVersion, glbSha256: sealed.glb.sha256, rigFingerprint: sealed.rigFingerprint,
      bodyClip: bodyGroup.name, faceClip: faceGroup1.name, actorCount: 2, idle, peak, otherPeak, afterSeek,
      jawIdle, jawPeak, handBefore: hold, handAfter: handMoved, hammerParent: hammer.parent.name,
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

async function phaserProof(images, context) {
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
  const handoff = {schemaVersion: 'hephaera-performance-atlas/v1', engine: 'PHASERJS', sourcePackageSha256: packageSha256,
    texture: 'fixture-expression', neutral: 'rest', clock: {rate: 48000, length: '96000'},
    audio: {assetId: 'fixture-220hz', playableStart: '2400', playableEnd: '98400'},
    frames: [{at: '0', frame: 'rest'}, {at: '2400', frame: 'wink'}, {at: '60000', frame: 'rest'}]};
  const face = bindPhaserPerformance({sprite, handoff, audio: transport});
  try {
    await face.prepare();
    await waitFrame();
    images['phaser-neutral.png'] = game.canvas.toDataURL('image/png');
    await face.play();
    async function sample(predicate) {
      const deadline = performance.now() + 3000;
      while (performance.now() < deadline) {
        face.present();
        const seen = face.inspect().tick;
        if (predicate(seen)) return seen;
        await waitFrame();
      }
      throw new Error('The actual audio output clock did not reach the expected atlas interval.');
    }
    const playedTick = await sample(seen => seen >= 2400 && seen < 60000 && sprite.frame.name === 'wink');
    await waitFrame();
    images['phaser-peak.png'] = game.canvas.toDataURL('image/png');
    demand(images['phaser-peak.png'] !== images['phaser-neutral.png'] && other.frame.name === 'rest',
      'Phaser did not draw distinct frames on separate sprites.');
    await face.pause();
    face.present();
    const pauseTick = face.inspect().tick;
    await waitFrame();
    await waitFrame();
    face.present();
    demand(face.inspect().tick === pauseTick, 'Paused Web Audio advanced the atlas.');
    await face.seek('80000');
    face.present();
    demand(face.inspect().tick === 80000 && sprite.frame.name === 'rest', 'The paused seek missed the neutral atlas frame.');
    await face.seek('32000');
    face.present();
    demand(face.inspect().tick === 32000 && sprite.frame.name === 'wink', 'The backward seek missed the wink frame.');
    await face.resume();
    const resumeTick = await sample(seen => seen > 32000 && seen < 60000 && sprite.frame.name === 'wink');
    await face.interrupt();
    demand(sprite.frame.name === 'rest' && other.frame.name === 'rest' && transport.read().tick === 0,
      'Skipped dialogue did not release the face and stop its audio.');
    demand(body.x === 130 && body.y === 140 && body.scene === scene, 'Face playback changed the host body layer.');
    await face.dispose();
    demand(face.inspect().state === 'disposed', 'Phaser face teardown is incomplete.');
    return {engine: Phaser.VERSION, renderer: game.renderer.type === Phaser.CANVAS ? 'Canvas' : 'unexpected',
      atlas: handoff, atlasTexture: atlas.data, atlasFrames: ['rest', 'wink'], playedTick, pauseTick, resumeTick,
      audioSha256, audioSampleRate: sound.sampleRate, audioFrames: sound.length, independentSprites: 2, disposed: true};
  } finally {
    await face.dispose();
    gain.disconnect();
    game.destroy(true);
  }
}

const button = document.querySelector('#run');
button.addEventListener('click', async () => {
  let babylonAudio, phaserAudio;
  try {
    const target = new URL(location.href).searchParams.get('engine');
    const result = {images: {}};
    if (target !== 'phaser') babylonAudio = new AudioContext({sampleRate: 24000});
    if (target !== 'babylon') phaserAudio = new AudioContext({sampleRate: 48000});
    await Promise.all([babylonAudio?.resume(), phaserAudio?.resume()]);
    if (babylonAudio) result.babylon = await babylonProof(result.images, babylonAudio);
    if (phaserAudio) result.phaser = await phaserProof(result.images, phaserAudio);
    window.performanceProof = result;
  } catch (error) {
    window.performanceProof = {error: error.stack};
  } finally {
    await Promise.all([babylonAudio?.close(), phaserAudio?.close()]);
  }
}, {once: true});
button.disabled = false;
