import {playbackBounds} from './performance-clock.mjs';
import {readPerformancePackage} from './performance-package.mjs';

const maxAtlasSide = 4096;
const maxAtlasPixels = 16 * 1024 * 1024;
const maxAtlasFrames = 4096;

function sampleTicks({rate, length}, numerator, denominator) {
  if (numerator > BigInt(rate) * denominator)
    throw new Error('The atlas frame rate cannot oversample the master clock.');

  // Count frames whose independently rounded tick is less than the terminal tick.
  const twiceStep = 2n * BigInt(rate) * denominator;
  const limit = (2n * BigInt(length) - 1n) * numerator;
  const count = (limit + twiceStep - 1n) / twiceStep;
  if (count + 2n > BigInt(maxAtlasFrames))
    throw new Error('The face atlas exceeds its frame count budget.');

  const ticks = Array.from({length: Number(count)}, (_, index) =>
    Number((BigInt(index) * twiceStep + numerator) / (2n * numerator)));
  ticks.push(length);
  return ticks;
}

function atlasLayout(count, width, height) {
  const minColumns = Math.ceil(count / Math.floor(maxAtlasSide / height));
  const maxColumns = Math.min(count, Math.floor(maxAtlasSide / width));
  let best;
  for (let columns = minColumns; columns <= maxColumns; columns++) {
    const w = columns * width;
    const h = Math.ceil(count / columns) * height;
    if (w * h > maxAtlasPixels) continue;
    const edge = Math.max(w, h);
    if (!best || edge < best.edge || (edge === best.edge && w * h < best.w * best.h))
      best = {columns, w, h, edge};
  }
  if (!best) throw new Error('The face atlas exceeds its dimensions or pixel budget.');
  return best;
}

/**
 * Bake a sealed face performance for Phaser in the host's offline renderer.
 * The trusted render port owns a dedicated scene and returns one CanvasImageSource per sample.
 */
export async function bakePhaserPerformanceAtlas({
  inventory, read, packageSha256, texture, width, height, frameRate, createCanvas, renderFrame, signal
}) {
  signal?.throwIfAborted();
  if (typeof texture !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(texture)
      || Object.hasOwn(Object.prototype, texture))
    throw new Error('A portable Phaser texture key is required.');
  if (typeof createCanvas !== 'function' || typeof renderFrame !== 'function')
    throw new Error('Explicit offline atlas rendering ports are required.');
  if (![width, height].every(side => Number.isSafeInteger(side) && side > 0 && side <= maxAtlasSide))
    throw new Error('Face atlas frame dimensions must be positive integers within the atlas size limit.');
  const {numerator, denominator} = frameRate ?? {};
  if (![numerator, denominator].every(value => Number.isSafeInteger(value) && value > 0))
    throw new Error('An exact positive rational atlas frame rate is required.');
  const rateNumerator = BigInt(numerator);
  const rateDenominator = BigInt(denominator);
  if (rateNumerator > 240n * rateDenominator || rateNumerator * 3600n < rateDenominator)
    throw new Error('The atlas frame rate must be within the playback bounds.');

  const source = await readPerformancePackage({inventory, read, packageSha256, signal});
  signal?.throwIfAborted();
  const {sealed} = source;
  const ticks = sampleTicks(playbackBounds({clock: sealed.clock}), rateNumerator, rateDenominator);
  const {columns, w, h} = atlasLayout(ticks.length + 1, width, height);
  const {rate, length} = sealed.clock;
  const audio = sealed.audio;
  const frames = ticks.map((position, index) => ({at: String(position), frame: 'frame-' + index}));
  const handoff = {
    schemaVersion: 'hephaera-performance-atlas/v1', engine: 'PHASERJS', sourcePackageSha256: packageSha256,
    texture, neutral: 'rest', clock: {rate, length},
    ...(audio == null ? {} : {audio: {
      assetId: audio.assetId, playableStart: audio.playableStart, playableEnd: audio.playableEnd
    }}),
    frames
  };
  const atlas = {frames: {}, meta: {size: {w, h}}};

  const canvas = await createCanvas(w, h);
  signal?.throwIfAborted();
  const context = typeof canvas?.getContext === 'function' ? canvas.getContext('2d') : null;
  if (canvas?.width !== w || canvas.height !== h
      || typeof context?.clearRect !== 'function' || typeof context.drawImage !== 'function')
    throw new Error('The face atlas requires a matching canvas with a 2D context.');
  context.clearRect(0, 0, w, h);

  for (let cell = 0; cell <= ticks.length; cell++) {
    signal?.throwIfAborted();
    const neutral = cell === 0;
    const image = await renderFrame(source, {tick: neutral ? null : ticks[cell - 1], neutral, signal});
    signal?.throwIfAborted();
    const imageWidth = image?.videoWidth ?? image?.naturalWidth ?? image?.displayWidth ?? image?.width;
    const imageHeight = image?.videoHeight ?? image?.naturalHeight ?? image?.displayHeight ?? image?.height;
    if (imageWidth !== width || imageHeight !== height)
      throw new Error('The rendered face frame dimensions differ from the atlas cell.');
    if (canvas.width !== w || canvas.height !== h)
      throw new Error('The face atlas canvas dimensions changed during rendering.');

    const x = (cell % columns) * width;
    const y = Math.floor(cell / columns) * height;
    context.drawImage(image, x, y);
    atlas.frames[neutral ? handoff.neutral : frames[cell - 1].frame] = {frame: {x, y, w: width, h: height}};
  }
  signal?.throwIfAborted();
  return {handoff, atlas, canvas};
}
