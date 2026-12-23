# Bubo

![Bubo robotic owl](logo.png)

Bubo is a standalone .NET 10 model and asset-production runtime. It executes proof-to-model reconstruction/finishing, model-to-animation, model-to-action, read-only native Blender scene inspection, and offline image/SFX/music/voice generation through a versioned CLI. Host applications supply selected policy, permitted roots, rights/consent evidence, budgets and reviews as explicit JSON.

## Model quality decisions

Hosts can submit an independent model decision with `human: false` and an embedded `modelReview`. The report uses `schemaVersion: "hephaera-model-review/v1"`, an exact subject, worker invocation profiles (`id`, `model`, `effort`), a distinct reviewer invocation profile with `mode`, a summary, verdict and findings. The host dispatches the reviewer and attests its metadata. Use a dedicated adversarial reviewer or a strictly higher reasoning effort than every worker. A pass has no outstanding findings. A revision lists the changes the worker must make.

The subject is the review kind followed by `/` and the current approval fingerprint. Whole-building and whole-assembly decisions use the design fingerprint, portable independent model reviews use the views digest, and source-motion review uses the motion package digest. The final proof, animation and action decision kind is `final-model`. For a final animation/action model decision or action v2 independent model review, save the exact runtime object as task-local JSON, include its path as `reviewedRuntimePath`, and append `/<SHA-256 of those file bytes>` to the subject. The embedded runtime object must match that snapshot. A revision identifying missing runtime evidence may omit both. For guided rigging or animation with a submitted derivative, append the derivative GLB and editable source SHA-256 values to the subject, each separated by a slash. A model revision revokes dependent current approvals and retains the findings for the worker. Existing personal decisions retain their original identities. Domain evidence for the actual complete outputs, applicable runtime captures, rights and budgets still applies.

## Build and run

Prerequisites are an existing .NET 10 SDK and Python for source/resource verification. Git records source identity. Native production additionally requires explicitly selected pinned inference/model files and Blender 4.5 LTS. Ordinary execution performs no installation or download.

```powershell
./scripts/build.ps1 -Configuration Release
./artifacts/bubo/bubo.exe capabilities --api-version 2
./scripts/test.ps1 -Configuration Release
```

```bash
bash scripts/build.sh Release
./artifacts/bubo/bubo capabilities --api-version 2
bash scripts/test.sh Release
```

The published framework-dependent CLI, audited resources, capability identities and build receipt are under `artifacts/bubo/`. Production invokes that built artifact; it does not run `dotnet run`. Build from a recorded commit and inspect `build-info.json` for source revision, dirty-state disclosure, assembly hashes and resource-catalog identity. CI publishes Windows/Linux build artifacts. Keep Windows paths short enough for the selected native tools; path-limit failures require an explicit shorter project path.

Each downloaded CI artifact contains a complete `.tar.gz` runtime archive. Extract that archive before execution so audited hidden resources and Linux executable modes are retained. Packages include the MIT notice, extraction provenance, retained vendor notices and usage/contributor documentation; Windows/Linux CI verifies the archive before upload.

## Execution boundary

```text
bubo <workflow> <operation> --api-version 2 --root PROJECT_ROOT \
  --host-context PROJECT_CONTEXT_JSON --manifest PROJECT_MANIFEST [operation options]
```

`vfx-assets validate|inspect --package PATH` checks versioned effect descriptors and their complete hash-bound dependency inventory. `prepare --request PATH --output STAGING_DIRECTORY` builds lossless PNG atlases from owned/licensed sheets, exact image sequences or typed mathematical masks, and `verify-preparation --manifest PATH` independently reproduces their pixels and metadata. Inputs, attempts and portable package/v2 outputs remain immutable. STYLE/engine and rights policy stay with the host. Video, rendering, installation, generation and asset acceptance remain separate unavailable operations here. See [VFX contracts and preparation](docs/VFX_ASSETS.md).

Explicit [model-to-action v2](resources/model-to-action/README.md) binds actual composite motion to complete native effect packages, typed Three.js profiles, resource correspondences and separate current source/runtime review. `model-to-action inspect-effects --recipe JSON` calculates a read-only pending review subject without an action manifest or Blender. Private preparation/rights/review/media ancestry stays local; portable export and the existing native promotion owner carry only the complete runtime closure and hash ancestry. The actual v2 scene scheduler/renderer and target evidence remain a separate host delivery; the v1 player and receipts retain their original scope.

Optional [model-to-performance](resources/model-to-performance/README.md) composes facial controls against an exact rig and timeline, bakes editable source with Blender 4.5 LTS, and independently verifies the exported GLB. Baked playback uses separate game audio and requires only the selected engine. Check the live performance capability for installed provider options.

Use the [opt-in Unity qualification fixture](tests/performance-unity/README.md) to exercise an explicitly selected offline GLB importer, face driver and synthetic package in the Editor or a separately launched Windows standalone player.

The [opt-in Unreal qualification fixture](tests/performance-unreal/README.md) checks the imported skeletal mesh, split morphs, jaw, and body animation against the sealed Blender package and Bubo receiver. A separate Win64 cooked-player run exercises the receiver against Unreal's reported playback position for a synthetic SoundWave.

### Opt-in native speech qualification

Use a disposable project with a current authorized recording, the exact compatible local x64 Audio2Face SDK and model closure, and an independently verified clean Bubo build. A live run also needs the streaming-capable regression worker, a calibrated rig, a current live decision, and a fresh registered stream request, context and endpoint. The harnesses consume those existing inputs and preserve their native usage accounting.

```bash
python3 tests/test-performance-native-integration.py --case speech --disposable-fixture \
  --root "$PROJECT" --bubo "$BUBO" --revision "$REVISION" --catalogue "$CATALOGUE" \
  --build-receipt-sha256 "$BUILD_RECEIPT_SHA256" \
  --request "$SPEECH_REQUEST" --context "$SPEECH_CONTEXT" --expectations "$SPEECH_EXPECTATIONS"

python3 tests/test-performance-live-qualification.py --disposable-fixture \
  --root "$PROJECT" --bubo "$BUBO" --revision "$REVISION" --catalogue "$CATALOGUE" \
  --build-receipt-sha256 "$BUILD_RECEIPT_SHA256" \
  --request "$STREAM_REQUEST" --context "$STREAM_CONTEXT" --expectations "$LIVE_EXPECTATIONS"
```

Request, context and expectations paths are relative to the disposable project. The live expectation document is `bubo-performance-live-qualification-expectations/v1` with the exact `request` reference and an `events` array. Each event has an `id`, articulation `channel`, decimal sample `earliestTick` and `latestTick`, and signed normalized `minimumValue` and `maximumValue` in `[-1, 1]`. Use independently marked windows broad enough for a 120 Hz controlled cursor to sample them. The live driver observes nonneutral poses from the authorized audio ranges over the protected pipe. A complete run checks the calibrated neutral pose at the final sample, the actual apphost result, the worker completion packet, the exact claim and the associated guardian retirement. Use `--terminal cancel` with a separate fresh registered request, a worker built from the cooperative-stop source and early expected events. Select a take that still has native inference in flight when the controlled cursor reaches the cancellation point. The test requires the accepted ticket, the exact charged attempt, the matching guardian's cooperative cancellation result and an incomplete callback stream. A forced retirement or older generic failure record reports `inconclusive` with exit 77.

Keep reports in private fixture storage. The protected timeout bounds pipe framing and apphost result collection. After a failure the observer closes the pipe and checks the exact guardian retirement within a separate bounded cleanup window, including when the apphost has already exited. The report distinguishes an unallocated guardian, confirmed retirement and unconfirmed cleanup. Unconfirmed retirement requires inspection before another run. Missing local prerequisites return exit 77 with `not-run`. Ordinary CPU tests use `--self-test`.

The default live observer advances a controlled cursor. On Windows, add `--device-index INDEX` to play the authorized recording on the selected WinMM output. The observer prefeeds a bounded queue of mono PCM16 at the admitted sample rate, presents poses at positions reported by the device stream, and resets that stream on exit. A cancellation must have PCM pending immediately before the reset as well as incomplete native inference. Use verification windows suitable for the device's reported sample-position granularity and a long enough take to exercise that cancellation. Elapsed observations measure the protected pipe and reported device cursor. Acoustic latency, game-device load, visual evaluation and asset acceptance remain separate. [Test the same device path with a prepared synthetic line](docs/BUFFERED_FACE_PLAYBACK.md#verify-locally).

The [prepared live browser fixture](docs/BUFFERED_FACE_PLAYBACK.md#verify-a-browser-actor-driven-by-live-pcm) drives a rendered Three.js actor through the protected pipe using a muted Web Audio render graph. It checks a deliberately starved queue, same-session resume, complete drain and active interruption.

The Babylon.js and Phaser browser fixture uses a two-second, 24 kHz unvoiced Blender export with split-primitive morphs, a local jaw rotation and a separate `ForgeIdle` body clip. The reference producer is Hephaera `c25b2bcfbb9ea5b1b170b560e90d00c3d6d27083` with its Bubo #64 pin `6f57154fc3638838e7c469ca442045879865f4d4` and Blender 4.5.18 LTS. In a disposable Hephaera source checkout at that revision, build the pinned runtime and generate both installed fixtures.

```bash
git submodule update --init --checkout runtime/bubo
bash commands/build-bubo-runtime.sh Release
python3 tests/test-performance-installed.py --evidence .local/browser-fixture \
  --blender /absolute/path/to/blender
node -p 'require("./.local/browser-fixture/summary.json").results.clone.blender.package'
```

The report's `results.clone.blender.package.path` is relative to the generated clone project at `.local/browser-fixture/run-*/c/`. Its parent directory is `PORTABLE`. It contains `package.json`, `bindings.json` and `performance.glb`. Pass `results.clone.blender.package.sha256` as `PACKAGE_SHA256`. It comes from the verified producer receipt, which also retains it as `package.sha256` in the fixture version's `bake-receipt.json`. The reference run's package SHA-256 is `7c2235303f2b1e5437af29184e1c9503bb10884f9fe388d0befed5d969c40b69`. For a fresh run use that run's verified receipt.

From Bubo, run the fixture using existing local Babylon.js core and glTF loader 9.40.0, Phaser 3.90.0, Playwright Core and a Chromium-based browser.

```bash
node tests/test-performance-web-browser.mjs \
  PORTABLE PACKAGE_SHA256 BABYLON_NODE_MODULES PHASER_PACKAGE \
  PLAYWRIGHT_NODE_MODULES BROWSER_EXECUTABLE NEW_EVIDENCE_DIRECTORY both
```

The last argument also accepts `babylon` or `phaser`. Both paths check the trusted unvoiced manifest before opening its bounded dependencies. Babylon.js renders two independent actors and measures split morphs, local jaw rotation and the body-owned hammer. Phaser presents a separate test atlas in Canvas and must restore neutral when interrupted during a visible wink. For each engine the report records decoded-audio source offsets and stops, advancing samples, retained pose against the actual audio clock at pause, seek and interruption, renderer and source identities. The evidence directory retains the three source package files, exact fixture and receiver modules, diagnostic audio and rendered captures. Run the focused byte-limit and shutdown tests with `node --test tests/test-performance-web-browser-input.mjs tests/test-performance-web-browser-lifecycle.mjs`. Speech articulation requires an independently qualified spoken fixture.

### Opt-in Phaser atlas baking qualification

Generate the same unvoiced Blender `PORTABLE` fixture. With the local Three.js 0.182.0, Phaser 3.90.0 and Playwright Core packages, run:

```bash
node tests/test-performance-phaser-atlas-browser.mjs \
  PORTABLE PACKAGE_SHA256 THREE_NODE_MODULES PHASER_PACKAGE \
  PLAYWRIGHT_NODE_MODULES BROWSER_EXECUTABLE NEW_EVIDENCE_DIRECTORY
```

The fixture loads the sealed GLB, renders an actual face atlas on WebGL2, and loads the generated frame data in Phaser Canvas. It keeps the atlas PNG, handoff, frame JSON and separate playback captures. It tests a controlled clock, asymmetric split morphs, two independent sprites, pause, terminal seek and interruption.

### Opt-in Godot playback qualification

Use the same `PORTABLE` fixture and digest with the selected Godot 4 editor. Add `--pack` to exercise an exported PCK in the editor executable. On Windows ARM64, the following also exports and launches a standalone release player with its own PCK from a clean working directory. Supply the exact release template and its SHA-256 from the same Godot build. The runner uses the selected local executable and template files.

```bash
python tests/test-performance-godot.py --godot GODOT_EDITOR --package PORTABLE \
  --package-sha256 PACKAGE_SHA256 --evidence NEW_EVIDENCE_DIRECTORY \
  --audio-driver WASAPI --require-hardware-audio --expect-architecture arm64 --pack \
  --windows-arm64-release-template WINDOWS_RELEASE_ARM64_EXE --template-sha256 TEMPLATE_SHA256 \
  --check-seek-rejections
```

The `qualification.json` report binds the playable package, export mode, executable, decoded audio and rendered evidence. The fixture tests two independent actors, split morphs, the body-owned hammer, pause, seek, interruption and reinstantiation. The release player must also refuse a deliberately incorrect diagnostic audio identity to prove its fixture checks run in release mode. The optional seek controls require both the editor and standalone player to reject deliberately incorrect audio offsets. To qualify a debug export, select `--windows-arm64-debug-template` and its corresponding digest. Production assets need project-specific acceptance on the intended device.

Workflows are `proof-to-model`, `model-to-animation`, `model-to-action`, `blender-inspection`, `media`, dimension-driven `floor-plan-to-model` design/construction/export and `schematic-to-model` design, independent parts, mechanical assembly, sampled readiness and portable export. `capabilities --api-version 2` advertises the supported API/backends and exact build/resource identities without a host project. API v2 results are JSON on stdout; logs are on stderr and bounded task-local files. The result's `data` contains workflow status data; exported motion/action package formats use their new Hephaera identities. API 1 is rejected; existing historical packages and approvals are not silently relabeled.

The host-context contract is implemented in `src/Bubo.Host/` and exercised by its executable tests. Its `bubo-host-context/v1` object contains the absolute project root and task, declared state/staging/tool/input/output roots, selected pipeline/engine and policy fingerprints, hash-bound rights/consent/review/input references, explicit existing native executable hashes, finite process budgets, and provisioning/promotion permissions. Permissions default false. References and input-only roots remain read-only; paths cannot escape or traverse Git metadata, aliases or reparse points. These cooperative checks and native process ownership are not an OS sandbox.

Motion/action producers require the existing engine `definitionSha256` and `registrySha256` identities, plus `contractSha256` for a non-default selection, so their exported packages remain compatible with presentation adapters. The host supplies these actual identities and corresponding evidence; Bubo does not invent definitions or select an engine.

Example host context for an owned fixture (replace hashes and paths with actual current evidence):

```json
{
  "schemaVersion": "bubo-host-context/v1",
  "projectRoot": "ABSOLUTE_PROJECT_ROOT",
  "task": "example",
  "roots": {
    "state": ".hephaera/.cache/tasks/example", "staging": ".art-staging",
    "tools": [".local/tools"], "inputs": ["inputs"], "outputs": ["assets/models"]
  },
  "policy": {
    "pipeline": "PROOF_TO_MODEL", "styleSha256": "ACTUAL_POLICY_SHA256",
    "engine": {"effectiveEngine": "THREEJS"}, "libraries": []
  },
  "references": [
    {"path": "inputs/rights.json", "sha256": "ACTUAL_RIGHTS_SHA256", "kind": "rights"}
  ],
  "tools": [],
  "budgets": {"timeoutSeconds": 1800, "maxLogBytes": 16777216},
  "permissions": {"provisioning": false, "promotion": false}
}
```

Current host examples use `.hephaera/.cache/` state keys and `hephaera-*` package identifiers. A Hephaera checkout or bootstrap is not required. The deliberate rename is exposed as execution API 2; preserve older receipts and packages byte-for-byte and use explicitly reviewed new versions when crossing this boundary. Host policy documents are interpreted by the host adapter. Bubo validates supplied data and referenced hashes; it never loads instruction documents, invokes an engine selector, discovers a host installation, or executes recipe callbacks.

## Workflows and review

- **Local image-to-splat:** strict Gaussian inspection plus separately authorized pinned setup, direct offline TripoSplat generation, one latent with separate density variants, immutable source-bound attempt records and independently reloaded packages. A measured Windows x64/RTX 5080 Laptop pilot exercised both density profiles with independent verification and human backend QA accepting documented hidden-surface/detail limitations. Each host still requires its own readiness checks; RGB segmentation, other native hosts, rendering and game acceptance remain separate. Read [the request, licence and readiness boundaries](docs/IMAGE_TO_SPLAT.md). Existing mesh pipelines and selected engines are unchanged.

- **Proof-to-model:** `init`, `doctor`, dry-run `setup`, `classify`, `prepare-proofs`, `reuse`, `preprocess`, `reconstruct`, `finish`, `review`, `record`, `validate`, `status`, `promote`. Source-only classification, six-view ancestry, explicit generation authorization, attempt limits, immutable working copies and independently reviewed runtime acceptance remain distinct gates.
- **Model-to-animation:** `init`, `doctor`, `inspect`, `prepare`, `rig`, `author`, `retarget`, `bake`, `export`, `review`, `record`, `validate`, `status`, `promote`. Preserve declared profiles, actual clip/rig hashes, owned/licensed retargeting, complete motion ranges and separate acceptance.
- **Model-to-action:** `init`, `doctor`, `inspect`, `compose`, `export`, `review`, `record`, `validate`, `status`, `promote`. Compose explicit reviewed in-place clips with bounded trims/repeats/blends/cues; gameplay authority remains outside presentation.
- **Model-to-performance:** bind an exact rig and authored or authorized facial tracks, compose on a sample clock, and produce an editable Blender take plus independently verified portable playback. The chosen Hephaera host owns review dispatch and promotion. See [facial performance API and setup](resources/model-to-performance/README.md).
- **Prepared buffered facial playback:** the opt-in .NET and current-user-only local pipe ports play one exact completed PCM and prepared face take against the game audio cursor. See [buffered local facial playback](docs/BUFFERED_FACE_PLAYBACK.md).
- **Blender inspection:** `inspect --blender ABSOLUTE_EXE`; its registered `--manifest` job contains `schemaVersion: 1`, local `scene`, `profile` and a new declared writable `output`. Profiles are `static-asset`, `rigged-actor`, `procedural-scene`, `render-scene`, and `simulation`. The existing source is opened with factory startup, disabled auto-execution and offline mode.
- **Local media:** explicit dry-run `setup`, `inspect` (optional zero-sample `--load true`), and bounded `generate`. FLUX.1-schnell Q8 images use the fixed native worker; Stable Audio Open1.0 SFX and ACE-Step1.5Turbo music use separate pinned Python environments. Music supports instrumentals and supplied lyrics with its optional planning LM disabled. Qwen3-TTS12Hz1.7B CustomVoice provides declared preset speech; Base requires exact local-reference/transcript/rights/consent for cloning, using a dedicated pinned voice environment. Shared GPU ownership covers reconstruction and media. Read [the media API and setup contract](docs/MEDIA.md) before provisioning or generation. Human output review and runtime promotion remain separate.

Read-only inspection may use `policy: {"purpose":"read-only-blender-inspection","receipt":{"path":"inspection-policy.json","sha256":"<exact hash>"}}` instead of art/engine selections. The receipt must be a registered `policy` reference. This context cannot assert pipeline, style, engine, library or media selections, enable provisioning/promotion, or execute an asset workflow. It needs no STYLE.md or ENGINE.md. Ordinary production contexts retain all existing requirements. Single-view proof diagnostics require `--mode single-view-diagnostic` explicitly on each applicable operation; this does not enable six-view production or approval reuse.

Initial assets bind canonical host selection and exact runtime build fingerprints. Changed selections, builds and legacy pre-extraction manifests require fresh affected evidence and a new asset version with retained ancestry; historical approvals are never rewritten. Native setup is dry-run unless explicit host permission and per-file licenses/rights permit provisioning. Generation cannot accept licenses, select providers or promote assets. A receipt records an assertion; it does not authenticate a human or establish visual, motion, audio or gameplay quality.

## Schematic design and mechanical readiness

`schematic-to-model` supports `init --design JSON`, `doctor`, `preview`, `validate`, `record`, `build-parts`, `assemble`, `prove-motion`, `export --author NAME`, `review` and `status`. Native steps take `--blender ABSOLUTE_EXE`. It validates a versioned mechanical assembly specification and creates six dimensioned orthographic schematics, declared internal sections, individual part sheets, an exploded assembly, connection diagrams and a hierarchical BOM. Explicit v2 adds complete assembly/rig policy sheets before approval. Reusable definitions remain distinct from independently addressable physical occurrences. Read [the schematic design contract](resources/schematic-to-model/README.md) for coordinates and examples.

Approve the exact complete package with `record --kind whole-assembly-design --reviewer HUMAN_ID --evidence REVIEW_JSON`. Design approval is separate from technical checks and model acceptance. Explicit part construction creates one editable Blender prototype and measured binary geometry per definition, then reopens every saved source in a clean process for independent verification. The native reader checks dimensions, topology, materials, instances and physical-quantity weighted budgets. See [the part construction contract](resources/schematic-to-model/PARTS.md) for supported curved geometry and enforced limits.

An approved `bubo-assembly-design/v2` can assemble those current parts, preserve every physical object and prove fixed/hinge/rotary/slider/screw movement, coupled gears/racks/pulleys/linkages and owned wire/hose/spring/belt skins. Real retained actions and independently evaluated geometry support sampled clearance, attachment and deformation evidence. Read [the assembly contract](resources/schematic-to-model/ASSEMBLY.md) for explicit pitch fits, contact zones, finite limits and diagnostic coverage. V1 remains design/parts only. Preview and capability discovery install no Blender, select no host pipeline and change no default.

Portable export preserves an editable assembly, animation-free GLB, complete component metadata/BOM and approved drawings, with diagnostic motion in a separate package. Fresh GLB imports and native triangle/skin/pose checks precede complete exterior, internal, exploded and diagnostic review views. Independent review and human model acceptance remain separate. Read [export and handoff](resources/schematic-to-model/EXPORT.md) for the preserve-only mixed `mechanical-assembly` animation profile and `init --handoff JSON`. Opt-in actual public CLI coverage is `python tests/test-schematic-export-cli.py --cli src/Bubo.Cli/bin/Release/net10.0/bubo.dll --blender ABSOLUTE_BLENDER`; test decisions are synthetic and grant no production asset acceptance.

Opt-in native QA uses `python tests/test-schematic-parts-cli.py --cli src/Bubo.Cli/bin/Release/net10.0/bubo.dll --blender ABSOLUTE_BLENDER --repeat` after an explicit build. It exercises the vehicle, opening device and curved-hull vessel through the public CLI, current design approval, bounded owned jobs, independent source reopening, reproducibility and freshness fault injection. `tests/test-schematic-parts-blender.py --blender ABSOLUTE_BLENDER` adds detailed feature and hardware fixtures. These tests label their protocol approvals synthetic and grant no actual human model/runtime acceptance or promotion.

## Verification and provenance

`provenance/hephaera-extraction.json` records the exact source repository/revision, source paths, Git blobs and working-byte SHA-256 identities for the 16 imported .NET projects, 14 fixed Blender scripts and supporting execution resources. MIT notices and the original Bubo adaptation receipts are preserved. The extraction ledger retains original attribution and import hashes; current namespaces/contracts use Hephaera under API 2.

The compiled runtime catalog checks all shipped resources before execution. Normal builds only validate it; resource changes require explicit source review and a deliberate catalog/code identity update. Blender production uses only its fixed audited bundles, immutable attempts and exact executable/script hashes.

The BCL executable suites cover actual persistence/hash/path/lock/process mechanics and label simulated inference/approval producers. The native Python fixtures exercise actual Blender finishing, motion, composition, export/re-import and review using owned engineering geometry. Their synthetic human assertions and simulated inference do not certify production model quality or license acceptance.

Actual Three.js/browser checks use the pinned development-only packages in `package-lock.json` and an existing Edge/Chrome installation. Restore those declared test dependencies with `npm ci --ignore-scripts`; `playwright-core` downloads no browser. Configure the native fixture driver with those repository-local dependencies. An unavailable real-browser check remains blocked, even when protocol simulations pass. Windows CUDA/native checks and Windows/Linux fixture coverage must be reported separately; macOS native ownership is unsupported.

The extraction preserves existing reconstruction model selections. `mediaBackends` advertises implemented direct image, SFX and music profiles. Voice is a subsequent delivery task.

## Floor-plan architecture

`floor-plan-to-model` validates dimension-driven building plans, produces complete architectural SVG packages and builds detailed empty-room architecture in Blender 4.5 LTS. Operations are `init`, `doctor`, `preview`, `validate`, `record`, `build`, `export`, `review` and `status`. Construction requires an explicitly authored v2 plan/profile and human approval of every floor, roof, elevation, section and construction-detail sheet together. Legacy v1 plans remain design-only; their approvals are never upgraded. Export seals the editable source, separate visual/collision GLBs, dimensional semantics and approved drawings. Technical verification, independent model review and human model acceptance remain separate gates.

Read [the v1 design contract](resources/floor-plan-to-model/README.md) and [v2 construction contract](resources/floor-plan-to-model/CONSTRUCTION.md) for units, floor/wall/room conventions, roofs, stairs, clearances, finite budgets and four native examples. The [portable export contract](resources/floor-plan-to-model/EXPORT.md) defines sealed payloads, independent re-import verification and complete model reviews. Every drawing in one complete candidate is reviewed together. Changes to the source, style, runtime or drawings require refreshed design evidence. Recorded reviews retain immutable snapshots of their exact original bytes.

Caller integration uses the same explicit API2 host context, registered input hashes and permitted state/staging roots as existing workflows, with pipeline `FLOOR_PLAN_TO_MODEL`. The plan's `styleSha256` must match that selected host identity. Bubo never reads host instruction files or chooses an engine. Current Hephaera integration remains separate until its accepted dependency pin is updated.

```text
bubo floor-plan-to-model init --api-version 2 --root PROJECT --host-context CONTEXT --task TASK --asset BUILDING --version VERSION --plan INPUT_PLAN
bubo floor-plan-to-model preview --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST
bubo floor-plan-to-model doctor --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST
bubo floor-plan-to-model validate --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST
bubo floor-plan-to-model record --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --kind whole-building-design --reviewer HUMAN_ID --evidence REVIEW_JSON
bubo floor-plan-to-model build --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --blender ABSOLUTE_REGISTERED_BLENDER
bubo floor-plan-to-model export --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --blender ABSOLUTE_REGISTERED_BLENDER --author MODEL_AUTHOR
bubo floor-plan-to-model review --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --blender ABSOLUTE_REGISTERED_BLENDER
bubo floor-plan-to-model record --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --kind independent-model --reviewer REVIEWER_ID --evidence REVIEW_JSON
bubo floor-plan-to-model record --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST --kind human-model --reviewer HUMAN_ID --evidence REVIEW_JSON
bubo floor-plan-to-model status --api-version 2 --root PROJECT --host-context CONTEXT --manifest DESIGN_MANIFEST
```

`CONTEXT` is the caller's actual registered context, not a generated approval. `init` preserves the plan as an immutable source; a revision of the same asset requires a new version and explicit `--parent-manifest`. `doctor` currently requires an initialized manifest. `record` consumes explicit review evidence bound to the complete package fingerprint and exact drawing hashes; per-floor or technical-only assertions cannot approve the building. Builds preserve editable `building.blend`, separate visual/static-dynamic collision objects, semantic floor/door hierarchy and measured receipts in immutable attempt staging. Construction does not copy assets into a game or confer model/runtime acceptance. A failed/cancelled/interrupted attempt remains evidence; it never silently falls back or selects an older build.

`doctor --blender ABSOLUTE_REGISTERED_BLENDER` checks the explicit tool/resource prerequisites without constructing a model. Native construction, export and model-view rendering require a finite host committed-memory ceiling and a runner capable of enforcing it. Current native enforcement uses 64-bit Windows owned jobs; unsupported hosts report unavailable before launch. Algorithm/preview support or a declared capability is not executable readiness. Software installation, asset promotion and game-engine traversal remain separate.

Developer tests include the native executable suite and `tests/test-floor-plan-authoring.py` pure admission guards. `--construction-domain-tests` selects the native geometry/contracts lane; `--write-construction-examples resources/floor-plan-to-model/examples-v2` regenerates the v2 engineering examples only after native validation/strict roundtrip. Source geometry proof counts are construction-stage work; prerequisite validation and freshness stages each enforce their own finite source cap and share the outer cancellation/deadline. Actual Blender source/render evidence is additional to synthetic protocol fixtures.

Portable export runs a producer and separate clean Blender imports for each GLB. Bounded raw parsing and imported world triangles, materials, semantic hierarchy and door frames must agree with approved source tolerances. Review renders the delivered visual GLB: every floor, four elevations, roof, principal section and every stair section. Section views use actual triangle clipping; open cut edges are declared. Camera metadata alone permits float32 serialization error of `2^-20` relative to camera scale; geometry and pivot tolerances remain exactly those approved in the plan. Copied clearance evidence is explicitly `construction-source`, supported by exported geometry preservation rather than a new navigation or engine test.

The worker preserves the editable source bytes and prepares transient copies with explicit float-vector corner normals. Delivered GLBs also carry every declared material IOR, including opaque materials that the bundled exporter otherwise omits. Clean imports use the pinned SDK for geometry and a fixed supported import hook for the exact delivered `NORMAL` fields. The hook verifies the SDK's positions, indices and material mapping before storing those vectors in float-vector corner attributes. It derives no replacement normals from the design. Raw and imported measurements still reject unsupported precision against the approved tolerances; the installed SDK remains unchanged.

Each export/review operation shares one cumulative output/log/work allowance and deadline across its native children. The exact Blender executable and bundled glTF module inventory are verified around execution; the workflow downloads nothing. Package/view/source changes and the latest failed or interrupted attempt invalidate current downstream evidence. Independent review must name a reviewer distinct from the sealed model author; a human decision binds the exact current independent approval and complete artifact set. Status never grants runtime acceptance or copies files into a game.

Opt-in engineering QA uses `python tests/test-floor-plan-export.py --blender ABSOLUTE_BLENDER` after an explicit build. It runs the single-storey, connected multi-storey and angled-courtyard examples through actual construction, export, clean imports and complete views. `tests/test-floor-plan-export-lifecycle.py --summary SUCCESSFUL_EXPORT_SUMMARY` then injects and restores faults only inside those owned synthetic fixtures. Its human/independent decision assertions exercise the protocol; they grant no real building or model acceptance. Both commands preserve their receipts under `.bubo/` and require no asset promotion.

The export harness selects a finite four-million-check allowance in each fresh engineering plan before initialization and synthetic approval; the five-million hard plan cap is unchanged. `tests/test-floor-plan-export-guards.py --summary SUCCESSFUL_EXPORT_SUMMARY` runs actual Windows deadline, committed-memory and log-limit checks afterward. It preserves new failed attempts, so their latest state correctly blocks older success. Ordinary CI runs pure/native protocol checks without launching Blender.
