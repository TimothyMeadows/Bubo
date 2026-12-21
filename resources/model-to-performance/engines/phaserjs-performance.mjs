import {bindClockedPerformance, playableAudio, playbackBounds, tick} from './performance-clock.mjs';

/**
 * Bind a separately reviewed 2D performance atlas. The sprite belongs to the
 * actor's face layer. Keep body sprites and their animations under game ownership.
 */
export function bindPhaserPerformance({sprite, handoff, audio, now}) {
  if (handoff?.schemaVersion !== 'hephaera-performance-atlas/v1' || handoff.engine !== 'PHASERJS'
      || !/^([a-f0-9]{64})$/.test(handoff.sourcePackageSha256)
      || !sprite?.texture || sprite.texture.key !== handoff.texture
      || typeof sprite.setFrame !== 'function' || !sprite.frame || sprite.anims?.isPlaying)
    throw new Error('Select the exact reviewed atlas and an idle facial sprite.');
  const performance = {clock: handoff.clock, audio: playableAudio(handoff)};
  const {rate, length} = playbackBounds(performance);
  const validFrame = name => typeof name === 'string' && name.length > 0 && name.length <= 128
    && name !== '__BASE' && sprite.texture.has(name);
  if (!validFrame(handoff.neutral) || !Array.isArray(handoff.frames) || !handoff.frames.length || handoff.frames.length > 216001)
    throw new Error('A bounded atlas frame sequence with neutral is required.');
  const cues = handoff.frames.map(({at, frame}, index) => {
    const position = tick(at, 'Atlas frame time');
    if (!validFrame(frame) || (!index && position !== 0) || position > length
        || (index && position <= tick(handoff.frames[index - 1].at, 'Prior atlas frame time')))
      throw new Error('Atlas frames must exist and start at zero in strictly increasing sample order.');
    return {position, frame};
  });
  const reset = () => sprite.setFrame(handoff.neutral);
  const curves = [{reduced: true, reset, release: () => reset, apply(seconds) {
    const position = Math.round(seconds * rate);
    let left = 0, right = cues.length - 1;
    while (left < right) {
      const middle = Math.ceil((left + right) / 2);
      if (cues[middle].position <= position) left = middle;
      else right = middle - 1;
    }
    if (sprite.frame.name !== cues[left].frame) sprite.setFrame(cues[left].frame);
  }}];
  return bindClockedPerformance({actor: sprite, performance, curves, audio, now, releaseMs: 0});
}
