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

Babylon.js accepts the exact face animation group from a right-handed scene imported with animation auto-start disabled. Supply the glTF primitive association for each instance. The receiver writes only the admitted morph and quaternion tracks. Leave the face group stopped and let the receiver sample it after body motion.

Phaser requires a reviewed `hephaera-performance-atlas/v1` conversion with source package digest, `engine: "PHASERJS"`, texture key, neutral frame, sample clock, optional exact audio interval and ordered `{at, frame}` entries. Atlas names must exist in the loaded face-layer sprite texture. It drives discrete frames and releases to neutral on interruption. It requires explicitly authored or baked atlas frames.

## Native engines

Run the converter during asset preparation. Use the engine-specific source under `unity/`, `unreal/` or `godot/` with a reviewed instance mapping.

```bash
python3 resources/model-to-performance/engines/export-native-curves.py \
  --package PATH_TO_VERIFIED_PACKAGE --package-sha256 EXACT_DIGEST \
  --output NEW_FACE_CURVES.json
```

The converter reads the actual GLB animation samplers and retains glTF node and primitive identities, ordered seconds, weights, and local XYZW quaternions. It rejects animated unowned targets, missing split primitives, changed package bytes and extra files. The converted output needs its own exact verified engine receiving evidence. The host supplies the selected engine's rest-space conversion, audio instance and scene lifecycle.

## Qualification

Use `tests/test-performance-engine.mjs THREE_NODE_MODULES [BLENDER_GLB BINDINGS]` for GLTFLoader and the playback ports. Use `tests/test-performance-web-adapters.mjs [BABYLON_NODE_MODULES]` for the Babylon NullEngine import and Phaser sprite port. Use `tests/test-performance-native-curves.py` for sealed byte and curve ownership checks. Renderer, target build/device, acoustic timing and visual acceptance belong to the exact game candidate. A fixture can exercise the mechanism without granting production acceptance.

## Optional live session foundation

`PerformanceLiveSession` holds one local line behind exact session and actor generation IDs. It bounds input blocks, audio and face buffers, absolute sample positions, look-ahead, underrun behavior and the monotonic time limit. Independent solver and device readers keep a chunk reserved until both have read it. A backpressured producer retries the same sequence and start. Face presentation uses the actual played position, and a retired generation accepts no callbacks. Cancel or drain and close the ports before releasing their workers.

The .NET CPU tests exercise the session protocol. End-to-end live availability also requires an admitted running provider, controlled IPC, audio-device timing and a measured test on the target. Baked playback is available independently of this foundation.
