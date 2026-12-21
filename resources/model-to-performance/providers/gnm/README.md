# GNM performance sources

These adapters use the Google GNM source at `c665e65c75c016c48e118fa160d2d3db5fcf3de4`. The decoder, full Head basis, OpenXR mapper, GLR and GMR are separately installed artifacts. A source pin does not identify their bytes or establish permission to run or distribute them. [Pinned GNM source](https://github.com/google/GNM/tree/c665e65c75c016c48e118fa160d2d3db5fcf3de4)

## Fixture coverage

From the Bubo source root, run `python tests/test-performance-gnm.py`. The CPU fixtures exercise the named OpenXR boundary, anatomical mirroring, pose envelopes, rational presentation timestamps, short-gap interpolation, loss and cut masks. They require no package installations, recordings or model weights.

`native.py` contains the local provider adapter and `worker.py` exposes its bounded JSON process interface. Bubo's protected `poses` and `capture` routes select the exact installation, source grant and immutable attempt under the shared GPU owner. Capabilities report both routes with installed, verified, smoke-tested and qualified flags false. Model and runtime qualification require the exact inputs below.

| Local artifact | Role |
|---|---|
| Python 3.12 or later and an isolated, verified GNM environment | NumPy, pinned GNM and compatible JAX/LiteRT runtime for the selected platform and acceleration profile |
| Full GNM v4.0 Head `.npz` | Defines the 383-entry expression basis and named joints. The mapper metadata must agree with the order |
| Head OpenXR `.tflite` and adjacent `metadata.json` | Maps the pinned basis to 68 named controls with eye rotation handled separately |
| Compatible full Head semantic decoder `.npz` | Local sampler for the pinned labels and explicit integer seed. The installed decoder must have its own verified digest and basis evidence |
| GLR directory with weights and `metadata.json` | The installed `edge_xxs` or `vit_large` checkpoint must supply the 729-landmark layout |
| GMR directory with weights and `metadata.json` | The separate `vit_large` regression model with the `inference_with_camera_to_image` signature |
| Authorized prepared capture | One reviewed performer selection with a source-pixel ROI or explicit loss for every decoded RGB frame, presentation timestamps, orientation and shot boundaries |

The host verifies the exact source, model files, dependency closure, notices, selection and scopes before invoking native code. Use only custom-file or custom-directory constructors from that installation. The upstream `GNM.from_local()` method resolves remote artifacts. The adapter calls `GNM.from_custom_file()` directly. [Pinned Head loading API](https://github.com/google/GNM/blob/c665e65c75c016c48e118fa160d2d3db5fcf3de4/gnm/shape/gnm_base.py), [OpenXR model card](https://github.com/google/GNM/blob/c665e65c75c016c48e118fa160d2d3db5fcf3de4/gnm/shape/conversion/models/cards/v4/openxr_expression_mapper.md)

## Local qualification

The exact installed Python process must resolve the pinned `gnm` package and these audited Bubo Python modules. A source checkout and model files alone do not qualify the installation.

1. Call `native.sample_pose` with the installed Head basis, mapper and decoder file. Use `label="WINK_LEFT"`, `seed=19`, bindings for `eyes_closed_l` and `eyes_closed_r`, and `cue=[(0, 0), (100, 1), (200, 0)]` on a 1,000 Hz clock of length 200. Use the same model files and cue twice. Compare finite coefficients and semantic curves across repeats. Compare the two sides at the held peak, verify the target rig separately and record the decoder and mapper hashes.
2. Call `native.fit_capture` with the verified installation and prepared take. Supply an `N × H × W × 3` uint8 RGB array and `CaptureFrame(pts, shot, roi)` entries. Supply the original `Fraction` time base, stream origin and synchronization offset in master-clock ticks. Select the installed GLR profile and acceleration explicitly. Verify a visibly asymmetric motion, timestamps, loss masks and any authorized gaze in the target playback. Keep raw and identifying evidence private.
3. Feed the returned normalized `bubo-face-track/v1` to composition only after binding the source authorization and rig mapping. The accompanying private evidence is an observation report. It cannot authorize reuse, distribution or promotion.

Prepared frames are assumed rotation-corrected by the upstream decoder. A mirrored capture unmirrors the image and source-pixel box before fitting. The initial native fitter estimates intrinsics from the source dimensions, handles each declared shot independently, accepts one selected ROI per frame, limits each shot to 240 frames and caps the prepared RGB buffer at 512 MiB. It does not decode video, select a performer, move the actor's head, or attach audio. Long overlapping windows, native benchmarks and fitted-weight quality remain unqualified. [Pinned video fitter example](https://github.com/google/GNM/blob/c665e65c75c016c48e118fa160d2d3db5fcf3de4/gnm/prediction/examples/fit_gnm_to_video.py)

## Protected worker interface

The runner invokes its exact Python executable with `-I -B -S` and the audited `bootstrap.py`. The bootstrap checks the registered interpreter version, adds just the admitted package directory and denies network and child execution through Python audit hooks. The fixed GNM calls use local model constructors. Native modules remain subject to the process owner, and Python audit hooks do not provide operating-system egress containment.

The runner supplies three exact absolute paths to `worker.py REQUEST TRACK EVIDENCE`. The two outputs must be fresh files in one reserved attempt directory. The `bubo-gnm-worker-request/v1` packet sets `operation` to `poses` or `capture` and provides `clock`, `bindings` and exact local `models`. Model paths use `headBasis` and `mapper` with `decoder` for poses or `glr` and `gmr` for capture. Each binding supplies `providerName`, `semanticId` and `neutral`. The `pose` object provides `label`, decimal `seed` and `cue` entries with `tick` and `value`. The `capture` object supplies the local `rgb` and `timeline`, `accelerator`, `preset`, `minimumLandmarks`, `captureEyes` and `maximumGapMs`.

The worker copies the installed `metadata.json` and `model.tflite` into its reserved private attempt, checking the official immutable checkpoint digests as it copies. Model loading uses those verified snapshots. The capture attempt needs room for the two selected checkpoints until fitting ends. GLR `edge_xxs` resolves to `glr_head_small` and `vit_large` to `glr_head_large`. The fitter runs with the requested JAX device selected explicitly. [GLR release](https://huggingface.co/google/glr-v4/tree/e7139c988ea7c1c6f0fc481fc0a5d7198f0f217a) · [GMR release](https://huggingface.co/google/gmr-v4/tree/d035e2875e132e7b82924862c5e05974b041364c)

The prepared capture is a uint8 NPY RGB array with no embedded audio. Its separate `bubo-gnm-prepared-timeline/v1` packet records rational `timebase`, decimal `origin` and `offset`, boolean `mirrored` and `frames`. Each frame contains a decimal `pts`, a bounded `shot` ID, and `roi` with source-pixel coordinates or `null` for explicit loss. The runner has to verify the authorized original capture, prepared inputs and installed closure before starting this worker. CPU fixtures exercise the protocol and output ownership with controlled provider calls.

## Host dispatch

Use `bubo model-to-performance poses|capture --api-version 2 --root PROJECT --host-context CONTEXT --request REQUEST`. A `bubo-performance-request/v1` document supplies `requestId`, `operation` and `gnm`. The `gnm` object includes the selected `backend` (`gnm-head` for `poses`, `gnm-prediction` for `capture`) and exact file references `installation`, `terms`, `source` and `authorization`. Each reference supplies a canonical project-relative `path` and a `sha256` digest. The protected full-art `LOCAL` context names `.hephaera/.cache/local-media/shared-state` and the task's `.hephaera/.cache/tasks/<task>/performance-inference` state, alongside finite process, memory and log budgets. The launch registers the exact Python executable as a host tool and the installed directory as a declared tool root.

| Document | Required identity and scope |
| --- | --- |
| `bubo-gnm-installation/v1` | `sourceRevision`, `target: win-x64`, `backend`, `modelId`, exact `pythonVersion`, `toolRoot`, `python`, `sitePackages`, `notices`, `models`, and the complete hash-bound `files` inventory. Prediction also supplies `glrPreset`. Models use the same Head/mapper/decoder or distinct local GLR/GMR directory roles as the worker. Each checkpoint has one TFLite file and `metadata.json`. The mapper has adjacent `metadata.json`. |
| `bubo-gnm-terms/v1` | `task`, `purpose: local-gnm-inference`, `backend`, `modelId`, exact `installation`, `sharedState`, `expiresAt`, `authorized`, and `maximumAttempts` of 1–16. The host registers terms as `rights`. |
| `bubo-gnm-source/v1` | Exact `clock` and named `bindings`, with either a `pose` or `capture` object. The pose shape matches the worker. Capture names exact original video, prepared RGB and timeline references as `original`, `rgb`, and `timeline`, plus `performer`, `accelerator`, `preset`, `minimumLandmarks`, `captureEyes` and `maximumGapMs`. The host registers these files separately as `input`. Only prepared RGB and timeline reach the worker. |
| `bubo-gnm-source-authorization/v1` | `task`, `purpose: model-to-performance`, scope `gnm-pose` or `gnm-capture`, exact `source`, `expiresAt`, `authorized` and, for capture, matching `original` and `performer`. The host registers this file as `rights` for poses or `consent` for capture. |

The native runner verifies the complete closed installation before launch and after exit. Preparation and registration are explicit, with no download on either GNM operation. A ledger reservation occurs under the shared owner before worker start. For capture the original-video digest governs the allowance across edits and tasks. For poses the exact pose-source digest governs it. Failures and interruptions consume their reserved slot and retain their attempt files. Bubo independently validates the worker's clock, mapped channels, observation identities and bounded numbers before writing the private canonical track and receipt. The resulting `inferred-track` response carries `track`, `evidence` and `qualified: false`.

Actual qualification still requires an explicitly authorized closed Windows x64 Python installation with the selected local GNM weights and notices, the intended hardware profile, measured pose repeatability, and a consented shot with exact decoded RGB and presentation provenance. Run targeted GNM fixtures with `python -B tests/test-performance-gnm.py` and protected dispatch fixtures with the Performance.Tests project and `tests/test-performance-cli.py`.
