# Receiving a facial performance

Receive `package.json`, `bindings.json` and `performance.glb` together. Keep the authorized audio in the game's existing audio inventory under the sealed asset ID. Resolve and verify that audio through the game. Obtain the exact package digest from the trusted host delivery record.

## Web engines

`performance-package.mjs` verifies the portable inventory, face bindings and self-contained GLB using project-supplied bounded byte reads. Pass the resulting buffer into the selected engine's GLB loader. Bind a new actor instance with its own morph and bone state. The game retains its body controller, renderer and animation/audio update order.

```js
const {sealed, bindings, glb} = await readPerformancePackage({
  inventory, read: readPublishedAsset, packageSha256, signal
});
const loaded = await gltfLoader.parseAsync(glb, '');
const resolveNode = threeGltfNodeResolver(loaded);
const performance = prepareSealedThreePerformance(sealed, bindings, resolveNode);
const face = bindPerformance({
  THREE, actor: loaded.scene, performance, resolveNode, audio,
  clip: loaded.animations.find(clip => clip.name === sealed.clip),
  rigFingerprint: actorRigFingerprint
});
await face.prepare();
await face.play();
```

Call `present()` after the body controller and before rendering. Pause, resume, seek and change rates through the face controller so audio and animation share the master clock. Interrupt when dialogue is skipped and dispose during actor removal. Use a dedicated audio transport and resolve the verified asset's decoded sample format. The supplied Web Audio transport reads the output timestamp, supports scheduled starts and respects the engine-owned AudioContext. It never captures audio.

The game chooses `present('full')`, `present('reduced')` or `present('culled')` for each actor. For a reduced profile, pass `{reducedChannels}` as the fourth argument to `prepareSealedThreePerformance` or include `reducedChannels` in the `bindBabylonPerformance` options. Use the reviewed semantic channel IDs for that rig, including the articulation needed at gameplay distance. A selected ID applies to every bound primitive for that control. The receiver rejects unknown and duplicate IDs. With neither a game profile nor a legacy reduced mask, reduced presentation retains the full facial mask. Culled presentation resets the face while the clock advances. Choosing full or reduced again samples the current playback position. Review the reduced pose at the intended distance with the final audio.

Babylon.js accepts the exact face animation group from a right-handed scene imported with animation auto-start disabled. Supply the glTF primitive association for each instance. The receiver writes only the admitted morph and quaternion tracks. Leave the face group stopped and let the receiver sample it after body motion.

### Bake a Phaser face atlas

Use `bakePhaserPerformanceAtlas` from `phaserjs-atlas.mjs` during an explicitly selected 2D asset preparation. The verified Bubo build advertises the module through `performance.phaserAtlasBake`. It reads the verified sealed GLB and bindings before allocating an atlas or rendering. Choose a fixed camera and framing for the face layer, the cell dimensions and an explicit rational output rate. Use a new texture key of at most 128 ASCII letters, numbers, periods, underscores or hyphens, starting with a letter or digit. JavaScript object prototype names are reserved. Render the calibrated neutral separately from the animated sample at tick zero.

```js
const {handoff, atlas, canvas} = await bakePhaserPerformanceAtlas({
  inventory, read: readPublishedAsset, packageSha256,
  texture: 'blacksmith-face', width: 96, height: 96,
  frameRate: {numerator: 30, denominator: 1},
  createCanvas: (width, height) => new OffscreenCanvas(width, height),
  renderFrame: renderVerifiedFaceCell,
  signal
});
const png = await canvas.convertToBlob({type: 'image/png'});
```

The trusted `renderVerifiedFaceCell` port receives `{sealed, bindings, glb}` and `{tick, neutral, signal}`. Load the supplied GLB into a disposable scene from those exact bytes. A Three.js authoring scene can call `prepareSealedThreePerformance` and `bindPerformanceReview` with a silent local review clock. Prepare for neutral. For each motion cell call `scrub(tick)` and `present()` before rendering the fixed camera. Return the cell canvas immediately, and retire the staging actor and its renderer when baking ends. This tool runs during asset preparation. The Phaser game receives just the resulting atlas image, frame rectangles, timing handoff and separately authorized audio asset.

The bake samples each frame against the master clock, includes the exact terminal tick and keeps the sealed audio asset ID and interval. The atlas has a maximum side of 4096 pixels and a bounded number of cells. Choose shorter takes, smaller cells or a lower output rate if the selected layout exceeds the limit. Review the exact image, Phaser frame JSON and `hephaera-performance-atlas/v1` handoff together, including missed closures at the selected rate. Load the reviewed image and frame JSON using `handoff.texture` on an independent face-layer sprite, then bind it with `bindPhaserPerformance`. Playback switches discrete frames and returns to neutral on interruption. Existing authored atlases can use the same handoff.

## Native engines

Run the converter during asset preparation. Use the engine-specific source under `unity/`, `unreal/` or `godot/` with a reviewed instance mapping.

```bash
python3 resources/model-to-performance/engines/export-native-curves.py \
  --package PATH_TO_VERIFIED_PACKAGE --package-sha256 EXACT_DIGEST \
  --output NEW_FACE_CURVES.json
```

The converter reads the actual GLB animation samplers and retains glTF node and primitive identities, ordered seconds, weights, and local XYZW quaternions. It rejects animated unowned targets, missing split primitives, changed package bytes and extra files. The converted output needs its own exact verified engine receiving evidence. The host supplies the selected engine's rest-space conversion, audio instance and scene lifecycle.

## Combined cinematic take

Use this receiving option on the exact verified performance package that already contains a named body action and `PerformanceFace`. Supply an independently reviewed marker inventory for that body action. Take the clip name and action fingerprint from `bindings.json`, and match the package clock rate. Copy the approved marker IDs, names and positions from the action handoff into the example below. Express marker positions as ordered decimal master ticks measured from playback time zero. An explicit empty array records a reviewed action with no markers. glTF does not define action marker events, so the cinematic descriptor retains this inventory for the host.

```json
{
  "schemaVersion": "bubo-performance-cinematic-markers/v1",
  "bodyClip": "ForgeIdle",
  "bodyClipSha256": "BODY_CLIP_SHA256_FROM_BINDINGS",
  "rate": 24000,
  "markers": [{"id": "hold-hammer", "name": "Hold Hammer", "tick": "48048"}]
}
```

```bash
python3 resources/model-to-performance/engines/export-native-curves.py \
  --package VERIFIED_PACKAGE --package-sha256 PACKAGE_SHA256 \
  --cinematic-policy hold-shorter \
  --body-markers REVIEWED_MARKERS.json --body-markers-sha256 MARKER_SHA256 \
  --output NEW_CINEMATIC_STAGING_DIRECTORY
```

`hold-shorter` preserves both original clip timings and ends at the longer clip's endpoint. glTF holds each channel's final value after its last key. `same-duration` requires the clip endpoints to agree at glTF timestamp precision. Both use one time origin and keep all decoded audio within its original separately approved playable interval. A body tail can outlast the dialogue. The converter keeps an integer master tick when it is the sole tick that encodes to the stored body endpoint. When the encoding interval falls between ticks, the duration rounds up and the final permissible body marker is the preceding tick. Some long clips or fine master clocks encode adjacent ticks as the same glTF timestamp. The converter rejects those ambiguous endpoints because the sealed package records the scene frame rate and body keys at glTF's float32 precision. There is no stretching, trimming, clip offset or automatic neutral release in this conversion. [glTF 2.0 animation samplers](https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html#animations)

The new directory contains `cinematic.glb` and `cinematic.json`. The combined `PerformanceCinematic` clip references the existing owned samplers after checking for conflicting target writes. The original clips and binary payload remain intact in the derived GLB. The tool checks the descriptor's 1 MiB UTF-8 limit before creating the directory and prints the SHA-256 of the exact serialized bytes. Repeat the same invocation with `--verify-cinematic-sha256 DESCRIPTOR_SHA256` to verify the existing output against the approved inputs, exact inventory and derived channel assignment. The exact cinematic candidate needs fresh runtime review and its own delivery authorization.

For a Blender editorial copy, import `cinematic.glb` into a new Blender 4.5 LTS scene, select the `PerformanceCinematic` action by its distinct name, and use its imported armature and shape-key action slots together. Mute the separate face and body tracks while previewing the combined action. Use the descriptor's clock to place timeline markers and the approved dialogue. To preserve exact marker ticks at fractional edit frames, keep the descriptor as the timing source and use frame-aligned Blender timeline markers for editing. Save to a fresh `.blend`. Keep the original performance `.blend` as the source for rig, curves and other editable authoring data. The cinematic re-import fixture checks the combined hand, jaw and morph curves in fresh Blender.

## Local performance review

`threejs-performance-review.mjs` opens one sealed performance in a host-owned, local review scene. Give it the verified package SHA-256, exact file inventory and bounded byte reader, independently identified Three.js build, the host's installed `GLTFLoader`, and three distinct camera objects. Supply the active gameplay camera for the `gameplay` view. The preview checks and loads the actual package bytes into an isolated actor. Its loader admits embedded resources and the host owns rendering and imported GPU resource disposal. [Three.js GLTFLoader](https://threejs.org/docs/pages/GLTFLoader.html)

For a voiced take, supply `localAudio: { approval, bytes }` from the independently authorized local audio handoff. The approval names `assetId`, `sha256`, decimal `playableStart` and `playableEnd`, `sampleRate` and total `decodedFrames`. The preview validates and copies those fields and bytes before loading the package, and keeps the WAV separate from the runtime package. It hashes the copy and verifies its native rate and frame count before Web Audio can resample it, then checks the decoded clock and channels. Use a mono or stereo RIFF/WAVE take with simple PCM16, PCM24, PCM32 or IEEE float32 audio. Float WAV requires a matching `fact` count and accepts the compact 16-byte format declaration emitted by the VOICE writer or an 18-byte declaration with a zero-length extension. Create the review AudioContext at the approved sample rate and resume it from the reviewer's play gesture. [libsndfile WAV writer](https://github.com/libsndfile/libsndfile/blob/1.2.2/src/wav.c#L744-L754), [Web Audio decoding](https://developer.mozilla.org/en-US/docs/Web/API/BaseAudioContext/decodeAudioData)

```js
import {openThreePerformanceReview} from './threejs-performance-review.mjs';

const preview = await openThreePerformanceReview({
  THREE, GLTFLoader, audioContext, localAudio,
  runtime: {engine: 'THREEJS', buildSha256, packageSha256, inventory, read},
  cameras: {'close-up': closeCamera, 'three-quarter': angleCamera, gameplay: gameplayCamera},
  render({camera, frame}) {
    renderer.render(reviewScene, camera);
    updateReviewControls(frame);
  },
  releaseActor: releaseImportedReviewResources
});
reviewScene.add(preview.actor);
// The review view calls preview.present() from its existing render loop.
// The reviewer's play button resumes audioContext and awaits preview.play().
```

Use `pause()`, `setSpeed(0.5)` or `setSpeed(1)`, and `seek(sample)` on the exact decoded sample clock. `step(1)` and `step(-1)` pause and navigate the authored output frame grid. `selectView(name)` selects one of the supplied cameras. `selectPass('muted-motion')` keeps timing while silencing the review audio. `selectPass('audio-only')` hides the review actor. `selectPass('picture-and-audio')` resumes the combined presentation. Reading `inspect()` reports the current sample, runtime identity and the independently bound audio identity. On teardown, await `dispose()` and release the host renderer and AudioContext according to their existing ownership.

The preview opens paused at tick zero with the first facial and body poses already sampled. A supplied `AbortSignal` cancels opening and releases any acquired actor immediately. The preview discards a late decode result and releases a late imported actor when the loader returns it. Once opening succeeds, call `dispose()` when the reviewer closes the preview.

Optional `diagnostics: {packageSha256, notes}` binds review annotations to the candidate in memory. Each note has a `kind` of `cue`, `tracking-loss`, `retime-anchor`, `lip-closure` or `worst-frame`, an absolute sample `tick`, optional `endTick`, and a short `label`. The host can request those notes through `diagnostics()` and render only the overlays authorized for that review. Disposal clears the preview's notes and audio reference. The preview creates no acceptance decision or production qualification.

For a permitted comparison, also supply `localSource: {approval, assertCurrent, read}`. The `bubo-performance-source-preview/v1` approval uses purpose `local-performance-review` and binds the exact candidate with `packageSha256`, the source `sha256`, the private approval's `grantSha256`, the byte count, MIME type (`video/mp4` or `video/webm`), source `clock`, anchors and `expiresAt`. The clock uses an integer `rate` and decimal string `length`. Each anchor is a pair of decimal strings `[masterTick, sourceTick]`. Cover the candidate from tick zero through its endpoint with strictly increasing master ticks and non-decreasing source ticks. Use the verified capture and retime metadata to author the map.

`assertCurrent(approval)` is a synchronous host port that verifies this complete binding against the exact live private source grant. Return `true` only while this reviewer and presentation purpose remain authorized. `read(approval, signal)` reads only the admitted project-local video as a `Uint8Array`. The preview checks the grant before opening, hashes the immutable bytes before decoding, and uses a muted local blob without source audio. `render` receives an optional `sourceView` with the requested `sourceTick`, `sourceRate`, `presentedTick`, `pending`, and an `image` canvas when a decoded frame is available. Draw only the provided image and visually clear the overlay when the port supplies none. During moving playback a recently decoded frame may trail the requested position by up to one 24 Hz frame. A paused seek or frame step hides the overlay until the requested source position is available. The audio-only pass omits the source overlay. A revoked grant, an abort or disposal retires the decoder, clears the image and revokes its blob. Keep the bytes, source identity and grant in private review storage. They are excluded from `inspect()` and the portable package.

Run `node tests/test-performance-review-preview.mjs` with the repository's locked fixture dependencies installed, or pass `THREE_NODE_MODULES` explicitly. The standalone CI restores the development lock and requires the actual GLTFLoader and controlled audio-clock fixture. For a local browser run, pass existing Three.js and Playwright Core module folders, an Edge executable and a fresh evidence directory to `node tests/test-performance-review-edge.mjs THREE_NODE_MODULES PLAYWRIGHT_NODE_MODULES EDGE_EXECUTABLE NEW_EVIDENCE_DIRECTORY`. That fixture uses synthetic dialogue silence to exercise actual browser audio decoding and its sample-position API. It samples the authored facial and body pose at the end and again on the following render.

## Qualification

Use `tests/test-performance-engine.mjs THREE_NODE_MODULES [BLENDER_GLB BINDINGS]` for GLTFLoader and the playback ports. Use `tests/test-performance-web-adapters.mjs [BABYLON_NODE_MODULES]` for the Babylon NullEngine import and Phaser sprite port. Use `tests/test-performance-native-curves.py` for sealed byte and curve ownership checks. Renderer, target build/device, acoustic timing and visual acceptance belong to the exact game candidate. A fixture can exercise the mechanism without granting production acceptance.

## Optional live session foundation

`PerformanceLiveSession` holds one local line behind exact session and actor generation IDs. It bounds input blocks, audio and face buffers, absolute sample positions, look-ahead, underrun behavior and the monotonic time limit. Independent solver and device readers keep a chunk reserved until both have read it. A backpressured producer retries the same sequence and start. Face presentation uses the actual played position, and a retired generation accepts no callbacks. Cancel or drain and close the ports before releasing their workers.

The .NET CPU tests exercise the session protocol. End-to-end live availability also requires an admitted running provider, controlled IPC, audio-device timing and a measured test on the target. Baked playback is available independently of this foundation.
