# Model to performance

This API 2 workflow makes a timed facial clip on an existing actor. Blender 4.5 LTS authors morph weights and local facial bone rotations, keeps a named existing body clip, and saves an editable source. A second Blender process checks the actual exported GLB. The portable directory contains the GLB, the measured target binding table, and the exact package descriptor. Keep approved audio in the game’s audio asset library and bind its playable sample range by asset ID.

## Run from a host

```bash
bubo capabilities --api-version 2
bubo model-to-performance --help
bubo model-to-performance OP --api-version 2 --root PROJECT \
  --host-context PROJECT_CONTEXT_JSON --request PROJECT_REQUEST_JSON
```

The host registers the request and each source identity in an art context with the current style and engine selection. Production stages use paths relative to the project and files with exact SHA-256 identities. Native tools such as Blender and FFmpeg use protected, exact absolute executable references. The canonical JSON shapes are in [contracts.schema.json](schemas/contracts.schema.json). The CLI also enforces semantic checks such as ordered keys, calibrated target ranges, current rights, and byte identity.

| Operation | Input and result |
| --- | --- |
| `doctor`, `setup` | Report available operations and prerequisites. `setup` with a provider selection checks an existing local inventory. Both operations are read-only. |
| `provision` | Plan or materialize an authorized, versioned local provider bundle, or verify and record an existing installation. Execute requires protected provisioning authority. See [provider registration](../../docs/PERFORMANCE_PROVIDER_REGISTRATION.md). |
| `move-directory` | Host-internal atomic no-replacement move for a performance publication or its recovery. Requires exact physical directory identity, scoped write permission, and explicit promotion authority. |
| `init` | Register a recipe at a fresh task, asset, and version. A revision can retain its previous manifest. |
| `inspect`, `status` | Show declared channel coverage and current stage identities. |
| `prepare-rig` | Inspect the exact registered editable source with Blender. The report supplies the `rig/<inspection SHA-256>` review subject. |
| `prepare-rig-copy` | Before `init`, apply one reviewed rigid facial binding to a separate editable copy and verify it in a fresh Blender process. |
| `calibrate` | Verify a private diagnostic of neutral, isolated control peaks and explicitly declared pairs on the inspected rig. |
| `compose` | Resolve ownership and compose the protected normalized tracks to exact target curves. |
| `speech` | Optionally produce a normalized speech track before initializing the recipe. This requires an independently verified local Audio2Face installation and exact take authorization. |
| `poses`, `capture` | Optionally produce a normalized GNM authored or capture track before initialization. These routes require a registered Windows x64 Python/model closure, current terms, explicit source authority and the shared native owner. |
| `prepare-capture` | Decode one consented, explicitly selected video stream into the private RGB and exact PTS files used by GNM. Register the exact local FFmpeg executable with its absolute path and SHA-256, and supply a complete performer ROI/cut selection. |
| `bake` | Bind the exact prepared rig and independent model decision, save Blender and GLB, and verify with another Blender process. |
| `export`, `verify-package` | Reread the completed package, inventory, exact source and bake receipts and bindings without changing the candidate or launching Blender. |
| `contact-qa` | Measure calibrated contact and deformation probes against the verified portable clip in fresh Blender. |
| `contact-timing` | Compare retained lip-contact measurements with separate visual event annotations on the same verified package and clock. |
| `validate` | Validate the exact current recipe, composition, or baked package at its available stage. |

Capture preparation gives FFmpeg the exact verified bytes from storage held by the Bubo process. Linux verifies the sealed media and executable snapshots before using their held `/proc` descriptors. The Linux host must allow executable sealed anonymous files and child access to the parent's descriptors. Windows feeds a new unshared, delete-on-close snapshot over standard input. It requires the decoder image on a fixed local NTFS drive and holds the physical image and its reparse-free ancestors against filesystem replacement through launch. The Windows image lease covers its on-disk path and does not isolate the process's OS drive namespace. Select a streamable file for the Windows path, such as a fast-start MOV or MP4. A file that needs a seekable demuxer input requires a separate approved conversion. The worker checks current consent, context and registered decoder identity at process launch.

The decoder emits at most the admitted 6,000 full-size RGB frames, capped at 512 MiB. A separate 1-pixel filter branch reports whether more frames exist without producing another full-size frame. FFmpeg can still probe the container and buffer decoded input for codec reordering within the owned process and deadline limits. The operation emits no audio files.

Run calibration and keep the selected rig map tied to the actual Blender inspection fingerprint. A named shape key has an exact object, target, range and neutral weight. A bone mapping names one object, bone and unit local rotation axis and uses radians. Conflicting owners, changed targets or inconsistent neutral values stop authoring. The fixed Blender script closure is covered by the compiled Bubo resource catalogue. The script never runs embedded Blender code or installs anything.

The native Blender profile accepts a maximum of 600 seconds and 100,000 keys, including shape curves expanded to their mesh's shared time grid. The portable binding table allows 512 entries across all primitives and bones. CPU-only composition has separate limits. `capabilities` reports the native authoring and delivery limits.

Keep the exact `bakeReceipt` returned by the first verified bake in the host's protected state. Register it as an input and include its original identity in a repeat bake, export, package verification, or status and validation of a completed bake. The receipt identifies both private authored artifacts and the separately verified portable copy.

When `performance.schemaVersions.morphGeometry` is available, Blender checks base positions, triangle correspondence and morph deltas against the editable actor before accepting a shape clip. Split vertices are traced to source points across UV seams and material primitives. The checked scene preserves mesh ownership, attachments, material assignments and skin routes. This profile covers visible constant opacity and standard linear skinning with up to four joint influences per vertex. Graph-dependent opacity and Preserve Volume require a separately qualified geometry path.

Fresh verification reopens the authorized source and exact GLB, confirms each encoded weight at its authored keys, and evaluates combined facial motion at selected intervals from the keys and interpolation midpoints. The face plays with body controls at their verified rest. The check compares selected Blender world-space points within 2 micrometers and records their combined displacement. Use calibrated contact probes to measure lip and tooth contact. The private geometry evidence is bound by the bake receipt and kept outside the portable inventory.

Consecutive signed facial bone angles must differ by less than 180 degrees so the portable quaternion clip follows the authored direction. Insert intermediate angular keys for wider motion. Verification samples the delivered quaternions and the midpoint of each interpolation span.

Use a self-contained, uncompressed, little-endian 64-bit `.blend` working copy in the Blender 2.80 through 4.5 file format. In Blender 4.5 LTS, save a separate copy with **Compress** cleared, make required linked data local, and pack eligible file-backed resources before registering the copy. Leave the approved original intact. Bubo checks the block inventory for library links before it opens the working copy, then checks the loaded scene for unpacked dependencies. Compressed, linked-library and unsupported-format inputs stop during the preflight.

The master clock rate and exact tick length are explicit. Keys and audio intervals use decimal strings. Imported speech stays on its approved audio clock. In generated and hybrid modes speech owns articulation. Hybrid replaces capture articulation while eligible captured expression can be retimed with explicit anchors. Directed mode needs only authored keys. Captured mode takes an authorized normalized capture track. The `speech-animation`, `capture-retarget`, and `rig-authoring` grants bind the exact applicable input, task, purpose and expiry. The portable package carries only asset IDs, clock, target bindings and portable files. The work files and grant records remain outside it.

### Author speech with timed visemes

Select authored timed visemes when you already have exact sample cues and a reviewed semantic control table for the rig. Use the sample rate and playable length of the final decoded dialogue interval. Keep the cue sheet and the table with the private review evidence for the exact recording.

```json
{
  "schemaVersion": "bubo-performance-timed-visemes/v1",
  "clock": { "rate": 24000, "length": "96000" },
  "neutral": { "jaw-open": 0, "lip-seal": 0.05 },
  "visemes": { "rest": {}, "closed": { "lip-seal": 0.96 }, "open": { "jaw-open": 0.42 } },
  "cues": [
    { "sample": "12800", "viseme": "rest" },
    { "sample": "13200", "viseme": "closed" },
    { "sample": "13700", "viseme": "closed" },
    { "sample": "14400", "viseme": "open" },
    { "sample": "19200", "viseme": "rest" }
  ]
}
```

Pass the reviewed JSON on standard input to the audited authoring tool. Run the example from the Bubo root with a fresh output filename.

```bash
(set -o noclobber; python3 -I -B resources/model-to-performance/authoring/timed_visemes.py \
  < timed-visemes.json > authored-speech.track.json)
```

Each cue specifies a complete pose at its exact sample. Controls omitted by that pose take the supplied neutral. Add matching consecutive poses to hold an expression and explicit neutral samples to delimit attack and release. The track has linear interpolation and neutral endpoints at sample zero and the playable end unless a cue explicitly sets either endpoint. All positions are relative to the playable interval. Use deliberately selected onset samples, including anticipatory closures where appropriate.

Register the output as an imported `speech` track with `speech-animation` authorization. In Hephaera, bind its SHA-256 and the approved recording and playable interval in the imported-speech ancestry record, with independent evidence for the table, cues and listening checks. The compiler reads only the cue sheet. It performs no inference or audio alignment and grants no input, review or distribution authority. Use the usual package contact and timing checks on the exported result.

The CPU composition fixture uses a synthetic scope for its own test data. To qualify your recording, use the [host walkthrough for authored timed visemes](https://github.com/TimothyMeadows/Hephaera/blob/main/docs/MODEL_TO_PERFORMANCE.md#author-speech-with-timed-visemes) with the existing current dialogue-use grant, track-use grant and independent imported-speech review for the exact selected files.

### Calibrated expression over replacement speech

When your host supports Bubo's `performance.schemaVersions.recipeExpressionResidual` capability, select `bubo-performance-recipe/v2` for a generated or hybrid clip and add `expressionResidual` to the recipe. Existing v1 recipes and portable packages keep their original wire contracts.

```json
{
  "schemaVersion": "bubo-performance-expression-residual/v1",
  "rules": [{
    "channel": "smile-left",
    "closureChannel": "lip-seal",
    "expressionSource": "authored",
    "maximumResidual": 0.5,
    "closureThreshold": 0.75
  }]
}
```

Each rule names a distinct rig expression shape and an independent articulation shape that measures closure on the replacement speech track. Use calibrated unsigned shape weights from zero to one, positive rig gain, and a closure threshold at least 0.001 above mapped neutral. This span keeps weight rounding from turning into an abrupt change in the residual mask. Speech uses the exact master clock. Select `authored` for either mode or explicitly select a calibrated `capture` expression channel for a hybrid recipe. For hybrid v2, captured expression from unlisted channels stays out of the mix. Original capture jaw, lip and tongue articulation stays out of both the base and residual.

The mapped speech value owns the base of the selected shape. A missing speech value uses rig neutral, while a measured zero uses the declared source neutral and calibrated map. The mixer multiplies the available headroom by the positive expression delta, the rule's maximum residual and the closure mask. The mask reads the delivered calibrated closure curve and reaches zero at the selected threshold. A missing closure sample suppresses the residual. Output retains closure availability changes, calibration limits, expression onset and saturation, and retimed threshold crossings. A rounded source event retains its exact value, with neighboring master samples preserving the surrounding continuous retime. Between those events, the mixer adds samples when the linear shape curve differs from the combined calculation by more than 0.00025 in normalized weight. Crossing insertion and adaptive sampling both have finite budgets.

Blender authoring aligns the selected morph curves on each mesh's common key times and preserves each exact FCurve position. If the stock Blender importer cannot resolve nearby keys or their interpolation midpoints at its default rate, the fresh verification scene tests other supported frame rates while reading the same GLB seconds. It budgets midpoint rounding against the actual delivered weight or angular change in each interval. Verification reports when no tested frame grid preserves keys and moving midpoints within its frame limits or when the bounded search exhausts its interval budget.

The rig inspection identifies the morph targets that Blender exports. Native bake budgets at most two million packed morph values across the face clip, using the full exported width of each animated mesh. This includes unbound targets. Blender checks that bound before export, and the GLB verifier checks declared accessor counts again before decoding values.

These weights are numerical controls. Use the independently verified Blender clip and calibrated contact probes to measure physical lip contact, then check the complete take against the selected recording and gameplay view.

For an optional combined body-and-face take, use the [cinematic receiving guide](engines/README.md#combined-cinematic-take) with a verified package that includes the selected body action.

The producer and its deterministic fixtures accept existing normalized inputs. `doctor` reports native GNM, Audio2Face, and live availability separately from what the CPU workflow supports. The prepared rig decision uses Bubo's shared independent model review envelope. The host retains full-line creative and actual target-engine review before authorized publication. See the optional [Audio2Face worker](audio2face/README.md) and the [GNM track adapters](providers/gnm/README.md) for dependency-specific setup and qualification.

`move-directory` accepts a `directoryMove` with `action`, canonical `source`, canonical `destination`, and the exact source `identity` as decimal strings for `device`, `inode`, and `birthtimeUnixNanoseconds`. Both endpoints require explicit host output roots inside `assets/models` and protected promotion authority. `publish` moves a `.performance-<uuid>` sibling to the chosen asset directory. `withdraw` moves the asset directory into a `.performance-recovery-<uuid>/output` path in the same parent. `restore` reverses the latter move when the runtime destination is available. The primitive returns `moved` or `destination-exists` and echoes the request. Windows opens children relative to verified physical directory handles without reparse traversal and renames by handle.

Linux x64 and arm64 require filesystem support for physical directory identity and `renameat2(RENAME_NOREPLACE)`. The kernel checks that the source entry is a directory during the rename. Bubo reopens both parents without following links and compares them to the held parent handles before the move and before confirming it. If a parent moved, Bubo attempts restoration through the original handles only when the destination still identifies the exact approved directory. Restoration requires a vacant source name and a verified original identity after the move.

Linux renames by name. It cannot atomically compare an inode and rename it, so the capability reports `atomicSourceIdentity: false` on Linux. Bubo leaves a detected replacement entry in place and reports verification failure. A directory swapped in after an identity check can still reach a different pathname during the syscall, including the restoration syscall. If verification detects an unexpected entry, the operator must inspect both paths and any relocated parents before recovery. Only the host can confirm a publication and record its receipt after verification.

## Verify a synthetic fixture

```bash
dotnet build src/Bubo.Cli/Bubo.Cli.csproj -c Debug
dotnet run --project src/runtime/model-to-performance/Tests/Performance.Tests.csproj
python tests/test-performance-cli.py --cli src/Bubo.Cli/bin/Debug/net10.0/bubo.dll
python tests/test-performance-cli.py --cli src/Bubo.Cli/bin/Debug/net10.0/bubo.dll --blender ABSOLUTE_BLENDER_4_5
python tests/test-performance-blender.py --blender ABSOLUTE_BLENDER_4_5 --require-blender
```

The native fixture creates a redistributable asymmetric character with a multi-primitive face, a jaw, independent left and right facial targets, and a body clip holding a prop. The protected CLI test uses synthetic review metadata and disables promotion. The direct Blender fixture retains its native evidence under `.bubo/performance-blender-evidence/`.

## Prepare a rigid facial insert

Use `prepare-rig-copy` when an approved editable file already has a dedicated unweighted facial mesh, its authored full-strength mask and a compatible existing skeleton. For example, bind a lower-teeth insert to an existing single-segment jaw bone. The current profile keeps the mesh and armature transforms, rig bind pose, vertex positions, topology and existing deformation weights. It adds one full-strength vertex group to the declared insert. Profile inputs with shared mesh data, existing deform weights, bone parenting, attachments parented to insert vertices, a segmented target bone, constraints on the armature, selected bone or its ancestors, or additional insert modifiers need separate editable rig work. The verifier handles slotted object and shape-key actions and ordinary object and shape-key NLA clips. Mesh and armature datablock animation or drivers require separate preparation.

The protected request supplies `source`, absolute `blender`, `authorization` for the original with `rig-authoring` scope, `rigPreparation` registered as `input`, and `rigReview` registered as `review`. It runs before a performance manifest exists. Use `bubo-performance-rig-preparation/v1` with the same `source`, its established `rigFingerprint`, exact case-sensitive `mesh`, `armature`, `modifier`, `bone`, `mask`, and `vertexCount` between 3 and 16,384. The authored mask must already cover every vertex of the rigid piece at weight 1. The named enabled armature modifier must use vertex groups, and the target must be an existing deform bone. Bind the independent `rig-preparation/<recipe SHA-256>` review to this recipe using the existing model review envelope.

The result reports `candidate` (an uncompressed `.blend`), the new `rigFingerprint`, `inspection`, `verification` and a private completion `evidence` reference. The fresh inspection reads the exact candidate and original. It verifies rig geometry including loose edges, action keys and playback bindings, markers, exact weight membership, evaluated rest positions and a measured local rotation from an evaluated zero-angle pose. Playback bindings include exact action slot handles and owners, NLA strip direction, action group mute, object and bone rotation modes, shape-key pinning, mute and vertex masks, and armature modifier settings for the actor and equipment. The candidate and all evidence stay in the owned staging attempt. Retain the source, reviewed plan, and result receipts for provenance. Register any selected copy and its new map through the ordinary manifest, authoring correspondence, `prepare-rig`, rig review and calibration flow before baking. This preparation checks a single rigid binding. Facial fitting, weights for flexible tissue and production acceptance use their separate workflows.

## Rig control calibration

After `prepare-rig`, register its exact `rigReceipt`, `inspection` and a `bubo-performance-calibration-plan/v1` as host inputs. Send the version's `manifest` and the plan file as `calibration` in a protected `calibrate` request. Keep the original rig-authoring grant, input and verified Blender selection current. The plan names one to sixteen `peaks` using `{ "channel": "blink.left", "value": 0.7 }`, and up to sixteen `pairs` using `{ "id": "blink-and-jaw", "channels": ["blink.left", "jaw.open"] }`. Both channels in a pair must have explicit, in-range isolated peaks. Use `pairs: []` to run the isolated checks alone.

The diagnostic starts at the inspected neutral, ramps to each isolated peak or explicit pair, holds, and returns to neutral. The result carries the editable scene, measured GLB bindings, diagnostic GLB, exact curves, verification and a private `bubo-performance-calibration-receipt/v1`. The report records the pose windows in master sample ticks and labels each mapped control as `neutral-and-peak-verified` or `inspection-only`. The diagnostic exercises channel values in fresh Blender. Geometry contact, creative rig acceptance, a gameplay animation package and publication each use their own evidence flows.

## Geometry contact evidence

Use `contact-qa` after the package is baked and verified. The `bubo-performance-request/v1` operation takes the exact `manifest`, the original host-retained `bakeReceipt` and a `contactProbes` file reference registered as `input`. Use the same verified Blender and rig, source, review and policy references needed by `verify-package`. This optional diagnostic leaves the candidate and package unchanged and puts its `bubo-performance-contact-qa/v1` evidence under the private manifest directory. The dispatch can succeed with `passed: false` when a measurement violates a threshold.

| Probe specification field | Required value |
| --- | --- |
| `schemaVersion`, `glb`, `clip`, `clock`, `units` | `bubo-performance-contact-probes/v1`, the exact delivered GLB path and SHA-256, `PerformanceFace`, the master clock with decimal ticks, and `meters`. |
| `probes` | Unique IDs and probe kinds. A `lip-contact` pair has `first`, `second` and `maximumGap`. A `lip-tooth-contact` probe has `first`, `teeth`, `minimumClearance` and `maximumGap`. A `deformation` pair has `first`, `second`, `minimumDistance` and `maximumDistance`. A `tooth-clearance` probe has `first`, `teeth` and `minimumClearance`. |
| Surface point | A `mesh` reference containing the exact glTF `node` index and `name`, the triangulated `triangle` index in the fresh Blender import, its three ordered `vertices`, and three barycentric `weights` summing to one. The tooth target uses the same mesh reference without a triangle. |
| `windows` | Unique IDs, ordered `startTick` and `endTick`, positive `stepTicks` and selected probe IDs. Windows sample both endpoints and reject work that exceeds the geometric or time-sample budgets. |

The verifier activates the independent facial action and evaluates Blender geometry at absolute sample times, including subframes. A lip pair must resolve to two distinct calibrated points. Signed tooth distance is negative inside a calibrated connected, closed, consistently wound tooth surface. Use a measurement mesh with at most 1,024 triangles, nonzero volume and no intersecting faces. A probe measures its exact location and recorded window. Global mouth collision, acoustic event accuracy, creative acceptance and in-engine sync require separate evidence. A changed GLB, probe specification or timing selection requires new evidence.

For F/V contact, calibrate `first` on the lower lip and `teeth` on a separate upper front tooth surface. `lip-tooth-contact` passes within the inclusive signed range from `minimumClearance` to `maximumGap`. Select a minimum between −0.01 and zero meters and a nonnegative maximum within the ten-meter probe bound. Calibrate both tolerances to the rig. A sample below the minimum is penetration. One above the maximum is a gap. Confirm support through `performance.contactProbeKinds`. [Labiodental articulation](https://sheffield.ac.uk/linguistics/home/all-about-linguistics/about-website/branches-linguistics/phonetics/what-do-phoneticians-study/articulatory)

Run `python tests/test-performance-contact-qa.py --blender ABSOLUTE_BLENDER_4_5 --require-blender` for the synthetic fixtures. Fresh GLB imports verify a short lip seal, lower-lip contact at the upper tooth surface, gap and penetration failures, and rest deformation distance. Other negative cases reject flattened, crossing and coplanar-overlap tooth surfaces. CPU parser tests run without Blender. For diagnostic integration, the audited `performance.py --job` entry point also accepts `operation: contact-qa` with exact `input` GLB, `authored` bindings, `curves`, `probes` and a fresh private output directory. Use the documented factory-started, offline Blender process flags.

## Visual contact timing evidence

Create independently annotated visual event windows on the package's master sample clock. Use the package's exact audio selection for a voiced take. Annotate the visual onset or release expected in playback. An acoustic timestamp alone does not establish a visual event. Choose a `lip-contact` or `lip-tooth-contact` probe and a search window covering the expected transition before and after its annotated bounds. Relate one declared `close` or `open` transition per event to the inclusive `earliestTick` and `latestTick` as decimal strings.

Run `contact-qa` with the exact search windows to obtain the private raw contact report. The broad search windows intentionally include samples outside contact. Keep any narrower geometry acceptance measurements as a separate contact report. Then run `contact-timing` with its original `manifest` and `bakeReceipt` and a `contactTiming` object carrying protected `report`, `probes` and `annotations` input identities. The `bubo-performance-contact-timing-annotations/v1` document contains the exact `package`, `probes`, `clip` and `clock` plus `events`, each with `id`, `window`, `probe`, `transition`, `earliestTick` and `latestTick`. Register all three timing inputs as `input`. This CPU operation rechecks the existing bake and its registered tools and sources. It does not launch Blender.

The evaluator requires every sample in the selected probe schedule, including a terminal sample at the exact window end. Search windows for the same physical point pair or lip point and tooth surface cannot overlap for the same transition, even when probe IDs or thresholds differ. Fresh reports compare world-space endpoint trajectories on a common schedule with the face action applied at the verified body rest. Signed lip-tooth probes pair the lip with the nearest point on the evaluated tooth surface. Duplicate geometry across primitives or scene nodes produces one contact identity. Surfaces at distinct positions can have the same scalar gap and still produce distinct endpoint trajectories. When an older report lacks the relevant sampled endpoints, overlapping searches for the same transition may need a fresh measurement.

Sampled penetration in a selected lip-tooth window prevents timing qualification for that run. An onset is bracketed between the last sampled noncontact and the first sampled contact. Release uses the inverse transition. An event with no observed crossing is missed. Multiple crossings are ambiguous. A bracket that straddles an expected edge is uncertain. The report keeps the measured bracket and bounds its signed error relative to the annotated interval.

The private `bubo-performance-contact-timing/v1` `completed.json` evidence identifies the immutable source measurements and annotations and includes all event outcomes, the early/late bias range and conservative absolute-error bounds. Publication uses the protected Windows or Linux receipt mechanism. A median is reported with at least five measured events and p95 with at least twenty. A technical pass requires no missed or ambiguous events and upper bounds of at most 40 ms median and 80 ms p95. This measures the selected lip contacts against the visual annotations. Full-line creative review, acoustic fidelity and target playback remain separate.
