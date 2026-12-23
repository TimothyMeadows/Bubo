import * as THREE from 'three';
import {GLTFLoader} from '/three/examples/jsm/loaders/GLTFLoader.js';
import {bakePhaserPerformanceAtlas} from '/engines/phaserjs-atlas.mjs';
import {bindPhaserPerformance} from '/engines/phaserjs-performance.mjs';
import {bindPerformanceReview, prepareSealedThreePerformance, threeGltfNodeResolver} from '/engines/threejs-performance.mjs';

const WIDTH = 96;
const HEIGHT = 96;
const inventory = ['package.json', 'bindings.json', 'performance.glb'];
const frameRate = {numerator: 30000, denominator: 1001};

function check(condition, message) {
  if (!condition) throw new Error(message);
}

async function hash(bytes) {
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
  return Array.from(digest, value => value.toString(16).padStart(2, '0')).join('');
}

function makeCanvas(width, height) {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  return canvas;
}

async function read(name, {maxBytes, signal}) {
  check(inventory.includes(name), 'Read escaped the approved portable inventory.');
  const response = await fetch('/asset/' + name, {signal});
  const length = Number(response.headers.get('Content-Length'));
  check(response.ok && Number.isSafeInteger(length) && length > 0 && length <= maxBytes,
    'The exact sealed fixture could not be loaded within its byte bound.');
  const bytes = new Uint8Array(await response.arrayBuffer());
  check(bytes.byteLength === length, 'The sealed artifact response changed during the read.');
  return bytes;
}

async function makeRenderer({sealed, bindings, glb}) {
  const actor = await new GLTFLoader().parseAsync(glb, '');
  const resolveNode = threeGltfNodeResolver(actor);
  const performance = prepareSealedThreePerformance(sealed, bindings, resolveNode);
  const clip = actor.animations.find(candidate => candidate.name === bindings.clip);
  const body = actor.animations.find(candidate => candidate.name === bindings.bodyClip);
  const hand = actor.scene.getObjectByName('HandR');
  const hammer = actor.scene.getObjectByName('Hammer');
  check(body?.name === 'ForgeIdle' && hammer?.parent === hand, 'The body clip or attachment was lost on import.');
  const bodyMixer = new THREE.AnimationMixer(actor.scene);
  bodyMixer.clipAction(body).play();
  bodyMixer.setTime(0.25);

  const player = bindPerformanceReview({THREE, actor: actor.scene, performance: {...performance, audio: null},
    clip, resolveNode, rigFingerprint: sealed.rigFingerprint});
  try {
    await player.prepare();
  } catch (error) {
    await player.dispose();
    throw error;
  }

  const renderer = new THREE.WebGLRenderer({alpha: true, preserveDrawingBuffer: true, antialias: true});
  const gl = renderer.getContext();
  const debug = gl.getExtension('WEBGL_debug_renderer_info');
  check(debug, 'The browser did not expose the physical renderer identity.');
  const device = gl.getParameter(debug.UNMASKED_RENDERER_WEBGL);
  check(/NVIDIA|AMD|Intel|Apple|Qualcomm/i.test(device) && !/SwiftShader|llvmpipe|software/i.test(device),
    'The GLB atlas fixture requires a physical WebGL renderer.');
  renderer.setPixelRatio(1);
  renderer.setSize(WIDTH, HEIGHT, false);
  renderer.setClearColor(0x000000, 0);
  const scene = new THREE.Scene();
  scene.add(actor.scene, new THREE.HemisphereLight(0xffffff, 0x65809b, 2.4));
  const light = new THREE.DirectionalLight(0xffe5cd, 2.2);
  light.position.set(1, 2, 3);
  scene.add(light);
  const camera = new THREE.PerspectiveCamera(35, WIDTH / HEIGHT, 0.02, 25);
  camera.position.set(0.2, 1.51, 1.32);
  camera.lookAt(0, 1.51, 0);

  scene.updateMatrixWorld(true);
  const handAtRest = hand.matrixWorld.toArray();
  const hammerAtRest = hammer.matrixWorld.toArray();
  const blink = side => bindings.channels.filter(channel => channel.id === 'blink.' + side)
    .map(channel => resolveNode(channel.node, channel.primitive).morphTargetInfluences[channel.targetIndex]);
  return {
    device,
    webgl: gl.getParameter(gl.VERSION),
    async draw({tick, neutral}) {
      if (!neutral) {
        await player.scrub(tick);
        player.present();
        check(player.inspect().tick === tick, 'The review sampler lost the exact atlas cue tick.');
      }
      renderer.render(scene, camera);
      check(renderer.info.render.calls > 0, 'The Blender actor did not render.');
      check(hammer.parent === hand && handAtRest.every((value, index) => hand.matrixWorld.elements[index] === value)
        && hammerAtRest.every((value, index) => hammer.matrixWorld.elements[index] === value),
      'A face sample moved a body-owned node.');
      return {image: renderer.domElement, tick, left: blink('left'), right: blink('right')};
    },
    async dispose() {
      try { await player.dispose(); }
      finally { renderer.dispose(); renderer.forceContextLoss(); }
    }
  };
}

function nextFrame() {
  return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
}

async function playAtlas(baked, peak) {
  const Phaser = globalThis.Phaser;
  check(Phaser?.VERSION === '3.90.0', 'Select the pinned Phaser build.');
  const parent = document.createElement('div');
  document.body.append(parent);
  const {game, sprite, other, body} = await new Promise(resolve => {
    const game = new Phaser.Game({type: Phaser.CANVAS, width: 384, height: 160, parent,
      banner: false, backgroundColor: '#141d31', audio: {noAudio: true}, scene: {create() {
        this.textures.addAtlas(baked.handoff.texture, baked.canvas, baked.atlas);
        const body = this.add.rectangle(96, 116, 70, 56, 0x6d7794);
        const sprite = this.add.sprite(96, 70, baked.handoff.texture, baked.handoff.neutral);
        const other = this.add.sprite(288, 70, baked.handoff.texture, baked.handoff.neutral);
        resolve({game, body, sprite, other});
      }}});
  });
  let now = 0, otherNow = 0;
  const first = bindPhaserPerformance({sprite, handoff: baked.handoff, now: () => now});
  const second = bindPhaserPerformance({sprite: other, handoff: baked.handoff, now: () => otherNow});
  const {rate} = baked.handoff.clock;
  const png = () => game.canvas.toDataURL('image/png');
  async function halves() {
    await nextFrame();
    const ctx = game.canvas.getContext('2d');
    return Promise.all([0, 192].map(x => hash(ctx.getImageData(x, 0, 192, 160).data)));
  }
  try {
    check(game.renderer.type === Phaser.CANVAS, 'The selected Phaser Canvas handoff was not used.');
    await Promise.all([first.prepare(), second.prepare()]);
    const neutral = await halves();
    const neutralImage = png();
    await first.play();
    now = Number(peak.at) * 1000 / rate;
    first.present();
    check(first.inspect().tick === Number(peak.at) && sprite.frame.name === peak.frame && other.frame.name === baked.handoff.neutral,
      'Playing one actor did not isolate the sealed wink sprite.');
    const atPeak = await halves();
    const peakImage = png();
    check(atPeak[0] !== neutral[0] && atPeak[1] === neutral[1], 'Canvas pixels did not isolate the animated actor.');

    await first.pause();
    now += 500;
    first.present();
    check(first.inspect().tick === Number(peak.at) && sprite.frame.name === peak.frame, 'Paused playback did not hold the sampled wink.');
    const terminal = baked.handoff.frames.at(-1);
    await first.seek(terminal.at);
    first.present();
    check(first.inspect().tick === Number(terminal.at) && sprite.frame.name === terminal.frame,
      'Seeking the exact terminal cue did not select its baked frame.');
    await first.seek(peak.at);
    first.present();
    await second.play();
    otherNow = Number(peak.at) * 1000 / rate;
    second.present();
    await first.interrupt();
    const interrupted = await halves();
    check(sprite.frame.name === baked.handoff.neutral && other.frame.name === peak.frame,
      'Interruption changed the wrong actor or did not reset neutral.');
    check(interrupted[0] === neutral[0] && interrupted[1] !== neutral[1], 'Canvas interruption did not isolate the remaining actor.');
    check(body.x === 96 && body.y === 116, 'Phaser facial playback moved the separate body layer.');
    return {renderer: 'Canvas', phaser: Phaser.VERSION, pauseTick: Number(peak.at), terminalTick: Number(terminal.at),
      independentActors: 2, neutral, atPeak, interrupted, images: {'phaser-neutral.png': neutralImage,
        'phaser-peak.png': peakImage, 'phaser-interrupted.png': png()}};
  } finally {
    try { await Promise.all([first.dispose(), second.dispose()]); }
    finally { game.destroy(true); }
  }
}

async function run() {
  const packageSha256 = document.querySelector('#package-digest').content;
  const samples = [];
  let renderer, baked;
  try {
    baked = await bakePhaserPerformanceAtlas({inventory, read, packageSha256, texture: 'blender-fixture-face',
      width: WIDTH, height: HEIGHT, frameRate, createCanvas: makeCanvas, async renderFrame(source, sample) {
        renderer ??= await makeRenderer(source);
        const {image, ...observation} = await renderer.draw(sample);
        samples.push(observation);
        return image;
      }});
  } finally { await renderer?.dispose(); }

  const {handoff, atlas, canvas} = baked;
  check(handoff.sourcePackageSha256 === packageSha256 && handoff.audio == null
    && handoff.clock.rate === 24000 && handoff.clock.length === '48000',
  'The baked handoff changed the source digest, silence or clock.');
  const positions = handoff.frames.map(cue => Number(cue.at));
  const expected = [];
  for (let frame = 0; ; frame++) {
    const tick = Math.round(frame * 24000 * frameRate.denominator / frameRate.numerator);
    if (tick >= 48000) break;
    expected.push(tick);
  }
  expected.push(48000);
  check(positions.length === expected.length && positions.every((tick, index) => tick === expected[index]),
    'The atlas cues did not use independent rational sample positions through the endpoint.');
  check(samples.length === positions.length + 1 && samples[0].tick === null
    && samples.slice(1).every((sample, index) => sample.tick === positions[index]),
  'Atlas rendering skipped the neutral sample or rendered a noncanonical cue.');
  check(samples[0].left.every(value => Math.abs(value - 0.075) < 0.00001), 'Missing calibrated left-eye neutral.');
  const peakSample = samples.slice(1).reduce((first, second) => second.left[0] > first.left[0] ? second : first);
  check(peakSample.left.length === 2 && peakSample.right.length === 2
    && peakSample.left.every(value => value > 0.7) && peakSample.right.every(value => value < 0.3),
  'The baked wink lost its asymmetry or one split primitive.');
  const peak = handoff.frames.find(cue => Number(cue.at) === peakSample.tick);
  const ctx = canvas.getContext('2d');
  async function tile(name) {
    const {x, y, w, h} = atlas.frames[name].frame;
    check(w === WIDTH && h === HEIGHT && x >= 0 && y >= 0 && x + w <= canvas.width && y + h <= canvas.height,
      'The baked tile escaped the atlas.');
    const {data} = ctx.getImageData(x, y, w, h);
    check(data.some((value, index) => index % 4 === 3 && value > 0), 'The rendered face tile was empty.');
    return hash(data);
  }
  const neutralDigest = await tile(handoff.neutral);
  const peakDigest = await tile(peak.frame);
  const terminalDigest = await tile(handoff.frames.at(-1).frame);
  check(neutralDigest !== peakDigest && terminalDigest !== peakDigest, 'Atlas pixels did not retain the separate wink, neutral and terminal poses.');

  const playback = await playAtlas(baked, peak);
  const {images, ...verified} = playback;
  return {...verified, atlas, handoff, peak, samples, webgl: renderer.webgl, device: renderer.device,
    tileDigests: {neutral: neutralDigest, peak: peakDigest, terminal: terminalDigest}, three: THREE.REVISION,
    images: {'phaser-atlas.png': canvas.toDataURL('image/png'), ...images}};
}

const button = document.querySelector('#run');
button.addEventListener('click', async () => {
  try { window.performanceProof = await run(); }
  catch (error) { window.performanceProof = {error: error.stack}; }
}, {once: true});
button.disabled = false;
