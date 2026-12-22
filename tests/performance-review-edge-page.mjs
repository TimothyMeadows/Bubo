import * as THREE from 'three';
import {GLTFLoader} from '/three/examples/jsm/loaders/GLTFLoader.js';
import {openThreePerformanceReview} from '/performance/threejs-performance-review.mjs';
import {finalBodyX, finalWink, initialBodyX, initialWink, makeReviewFixture, rate} from './performance-review-preview-fixture.mjs';

function require(condition, message) {
  if (!condition) throw new Error(message);
}

function camera(x, y, z) {
  const result = new THREE.PerspectiveCamera(38, 4 / 3, 0.01, 20);
  result.position.set(x, y, z);
  result.lookAt(0.4, 0.4, 0);
  return result;
}

function pose(actor) {
  return [...actor.getObjectByName('Face').children.map(mesh => mesh.morphTargetInfluences[0]),
    actor.getObjectByName('Body').position.x];
}

function verifyAuthoredPose(actor, tick) {
  const firstHalf = tick <= 12000;
  const amount = (tick - (firstHalf ? 0 : 12000)) / 12000;
  const interpolate = (start, end) => start + (end - start) * amount;
  const wink = firstHalf ? interpolate(initialWink, 0.9) : interpolate(0.9, finalWink);
  const bodyX = firstHalf ? interpolate(initialBodyX, 0.2) : interpolate(0.2, finalBodyX);
  require(pose(actor).every((value, index) => Math.abs(value - [wink, wink, bodyX][index]) < 1e-6),
    'The review cursor did not match the sampled face and body pose.');
}

try {
  const audioContext = new AudioContext({sampleRate: rate});
  const fixture = await makeReviewFixture({silent: true, float: true, extendedFloat: false});
  fixture.runtime.buildSha256 = document.getElementById('engine-build').content;
  const cameras = {'close-up': camera(0.4, 0.4, 2), 'three-quarter': camera(2, 1.4, 3),
    gameplay: camera(2.5, 2.8, 4)};
  const scene = new THREE.Scene();
  scene.add(new THREE.HemisphereLight(0xffffff, 0x94a3b8, 3));
  const renderer = new THREE.WebGLRenderer({antialias: true});
  renderer.setSize(480, 360);
  renderer.setClearColor(0x182336, 1);
  document.getElementById('review-image').append(renderer.domElement);
  let selectedCamera;
  const terminalRenders = [];
  const preview = await openThreePerformanceReview({THREE, GLTFLoader, ...fixture, audioContext, cameras,
    render({actor, camera: activeCamera, frame}) {
      selectedCamera = activeCamera;
      renderer.render(scene, activeCamera);
      if (frame.state === 'ended' && actor.visible) terminalRenders.push({pose: pose(actor), drawCalls: renderer.info.render.calls});
    }, releaseActor({scene: actor}) {
      actor.traverse(object => {
        object.geometry?.dispose();
        object.material?.dispose();
      });
    }});
  const firstPose = preview.actor.getObjectByName('Face').children.map(mesh => mesh.morphTargetInfluences[0]);
  const firstBodyX = preview.actor.getObjectByName('Body').position.x;
  require(preview.inspect().state === 'paused' && preview.inspect().tick === 0
    && firstPose.length === 2 && firstPose.every(weight => Math.abs(weight - initialWink) < 1e-6)
    && Math.abs(firstBodyX - initialBodyX) < 1e-6,
  'The new review must hold its first facial and body keys before playback.');
  scene.add(preview.actor);
  preview.present();
  const start = document.getElementById('start');
  start.disabled = false;
  start.addEventListener('click', async () => {
    start.disabled = true;
    try {
      await audioContext.resume();
      await preview.step(1);
      require(preview.inspect().tick === 801, 'Paused frame step did not use the exported frame rate.');
      preview.selectView('close-up');
      require(selectedCamera === cameras['close-up'], 'Review discarded its close-up camera.');
      await preview.seek(6000);
      preview.selectView('three-quarter');
      require(selectedCamera === cameras['three-quarter'], 'Review discarded its requested camera.');
      preview.selectPass('muted-motion');
      await preview.setSpeed(0.5);
      await preview.play();
      const activeSeek = await preview.seek(3500);
      require(activeSeek.state === 'playing' && activeSeek.tick >= 3500 && activeSeek.tick < 4000,
        'Playing seek did not display the new audio position.');
      verifyAuthoredPose(preview.actor, activeSeek.tick);
      const activeNormal = await preview.setSpeed(1);
      verifyAuthoredPose(preview.actor, activeNormal.tick);
      const activeHalf = await preview.setSpeed(0.5);
      verifyAuthoredPose(preview.actor, activeHalf.tick);
      require(activeNormal.state === 'playing' && activeHalf.state === 'playing'
        && activeNormal.tick >= activeSeek.tick && activeHalf.tick >= activeNormal.tick,
      'Changing playback speed moved the active preview cursor backward.');
      const deadline = performance.now() + 4000;
      while (preview.present().tick < 7000 && performance.now() < deadline)
        await new Promise(requestAnimationFrame);
      const played = preview.inspect().tick;
      require(played >= 7000 && played < 24000, 'Actual Web Audio position did not advance through the approved interval.');
      preview.selectPass('audio-only');
      require(!preview.actor.visible && renderer.info.render.calls === 0, 'Audio-only pass rendered the actor.');
      preview.selectPass('picture-and-audio');
      await preview.pause();
      const paused = preview.inspect().tick;
      const frozen = pose(preview.actor);
      const pauseStarted = audioContext.currentTime;
      await new Promise(resolve => setTimeout(resolve, 125));
      const pausedClockAdvance = audioContext.currentTime - pauseStarted;
      require(pausedClockAdvance > 0 && preview.present().tick === paused
        && pose(preview.actor).every((value, index) => value === frozen[index]),
      'Pause did not hold the cursor, face and body while output time advanced.');
      await preview.setSpeed(1);
      const resumedAt = (await preview.play()).tick;
      require(resumedAt === paused, 'Resume changed the paused cursor.');
      verifyAuthoredPose(preview.actor, resumedAt);
      const endDeadline = performance.now() + 4000;
      let firstResumed = null;
      let previousTick = resumedAt;
      let next;
      do {
        renderer.info.reset();
        next = preview.present();
        require(next.tick >= previousTick, 'The resumed cursor went backward.');
        previousTick = next.tick;
        if (next.tick > paused) firstResumed ??= next.tick;
        if (next.state === 'ended') break;
        await new Promise(requestAnimationFrame);
      } while (performance.now() < endDeadline);
      const normalEnd = next.tick;
      require(firstResumed > paused && firstResumed < normalEnd && next.state === 'ended' && normalEnd === 24000
        && next.audio.start + normalEnd === 24120, 'Uninterrupted resume did not advance through the exact remaining interval.');
      await new Promise(requestAnimationFrame);
      renderer.info.reset();
      require(preview.present().state === 'ended', 'A subsequent presentation restarted the completed take.');
      const expectedFinal = [finalWink, finalWink, finalBodyX];
      require(terminalRenders.length === 2, 'Expected two visible end frames.');
      renderer.info.reset();
      const slowerAfterEnd = await preview.setSpeed(0.5);
      require(slowerAfterEnd.state === 'ended' && slowerAfterEnd.tick === normalEnd,
        'Changing speed changed the completed take position.');
      const audioOnlyStarted = audioContext.currentTime;
      const scheduledReplay = await preview.play();
      require(scheduledReplay.state === 'playing' && scheduledReplay.tick === 0,
        'The new replay still reports the previous terminal position while waiting for audio.');
      preview.selectPass('audio-only');
      const audioOnlyDeadline = performance.now() + 4000;
      let audioOnlyEnd;
      do {
        audioOnlyEnd = preview.present();
        if (audioOnlyEnd.state === 'ended') break;
        await new Promise(requestAnimationFrame);
      } while (performance.now() < audioOnlyDeadline);
      require(audioOnlyEnd.state === 'ended' && audioOnlyEnd.tick === normalEnd && renderer.info.render.calls === 0,
        'Audio-only playback must finish at the same position without drawing the actor.');
      const audioOnlyElapsed = audioContext.currentTime - audioOnlyStarted;
      require(audioOnlyElapsed >= 1.8 && audioOnlyElapsed <= 4, 'Audio-only replay did not use the selected half speed.');
      renderer.info.reset();
      preview.selectPass('picture-and-audio');
      require(terminalRenders.length === 4 && terminalRenders.every(frame => frame.drawCalls > 0
        && frame.pose.length === expectedFinal.length
        && frame.pose.every((value, index) => Math.abs(value - expectedFinal[index]) < 1e-6)),
      'The terminal draw, following presentation and return from audio-only must show the authored facial and body pose.');
      await preview.seek(12000);
      preview.selectView('gameplay');
      const drawCalls = renderer.info.render.calls;
      require(selectedCamera === cameras.gameplay && drawCalls > 0, 'Injected gameplay camera did not render the actor.');
      window.previewFixture = {firstPose, firstBodyX, activeSeek: activeSeek.tick, activeNormal: activeNormal.tick,
        activeHalf: activeHalf.tick, played, paused, pausedClockAdvance, resumedAt, firstResumed,
        normalEnd, sourceEnd: next.audio.start + normalEnd, replayStart: scheduledReplay.tick,
        audioOnlyEnd: audioOnlyEnd.tick, audioOnlyElapsed, terminalRenders,
        drawCalls, threeRevision: THREE.REVISION,
        sampleRate: audioContext.sampleRate, packageSha256: fixture.runtime.packageSha256,
        audioSha256: fixture.localAudio.approval.sha256, engineBuildSha256: fixture.runtime.buildSha256};
    } catch (error) {
      window.previewFixture = {error: error.stack ?? String(error)};
    }
  });
  window.releasePreviewFixture = async () => {
    await preview.dispose();
    renderer.dispose();
    await audioContext.close();
    require(preview.actor.parent === null, 'Review actor was not detached on disposal.');
  };
} catch (error) {
  window.previewFixture = {error: error.stack ?? String(error)};
}
