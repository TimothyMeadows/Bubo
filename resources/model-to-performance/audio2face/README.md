# Optional Audio2Face worker

The worker accepts the 16-bit/24-bit/32-bit integer or 32-bit float local WAV format through Bubo's speech operation. Bubo checks the real decoded interval, downmixes stereo if applicable, and resamples to the selected executor's configured rate. The centered Hann-windowed sinc path preserves absolute phase and has zero net filter delay. The SDK queries its actual input rate and frame fraction before inferring. It uses neutral conditioning by default and names skin and tongue controls from their solvers. Bubo reads callbacks independently, checks signed sample times and finite valid weights, then maps solver names to the canonical speech track.

The SDK source reference is NVIDIA Audio2Face-3D-SDK `1ca0f02535ed774f5dbcd724a31cd486368dc783`. Build its `audio2x` target separately using the pinned source and ABI. The SDK documents CUDA 12.8–12.9 and TensorRT 10.13–10.x. Select a compatible compiler, CUDA arch, reviewed regression model, runtime engine, and solver data for the exact target. Register the model only after accepting its applicable terms separately from the SDK. The SDK setup and GPU drivers are managed outside Bubo.

```bash
cmake -S resources/model-to-performance/audio2face -B .bubo/audio2face-build \
  -DBUBO_AUDIO2FACE_SDK_ROOT=ABSOLUTE_SDK_BUILD_OUTPUT/audio2x-sdk
cmake --build .bubo/audio2face-build --config Release
```

The SDK output directory must contain `include` and the exact `lib/audio2x` link library. For multi-configuration SDK builds, set `AUDIO2X_LIBRARY` explicitly to the selected Release link library during configuration. Install the worker, SDK and dependency libraries together in a dedicated project tool closure. Keep the target registry limited to `win-x64` or `linux-x64` with compatible CUDA hardware. This CMake source stays outside ordinary CPU builds. Sources and interface documentation are available in the [pinned SDK](https://github.com/NVIDIA/Audio2Face-3D-SDK/tree/1ca0f02535ed774f5dbcd724a31cd486368dc783) and the [model terms and component matrix](https://github.com/NVIDIA/Audio2Face-3D).

### PCM digest dependency

Windows uses the system CNG `bcrypt.dll`. Linux requires OpenSSL 3 headers and shared `libcrypto` for this worker build. Include the approved real `libcrypto.so.3` file beside the Linux worker and record its digest in the installation inventory. Inspect that exact binary's `NEEDED` entries and include any redistributable additional runtime libraries required by the selected OpenSSL build in the verified closure. Distribution builds may depend on zlib and zstd as well as the target's compatible system loader and C runtime. Keep their notices with the installation. Bubo checks the companion's inventory and the worker's ELF guard marker before preparation opens the WAV. For worker launch it verifies the digest against a single-link physical descriptor and holds the descriptor through worker retirement. The guardian supplies the admitted file's device, inode, byte count and change time. The worker checks the local companion and its mapped OpenSSL functions against that identity before opening PCM or the solver. Rebuild OpenSSL-linked workers with the version 2 mapping guard. Legacy buffered Linux workers built without OpenSSL remain compatible.

## Protected speech operation

Under a full-art LOCAL host selection with an explicit hash-bound media policy and shared media-state root, register the exact reviewed WAV as `input`, its `speech-analysis` grant as `rights`, the mapping and installation as `input`, and the installation terms as `rights`. Register the exact worker executable as a host tool. Use the built Bubo apphost for GPU operations so the existing GPU guardian can own execution and verify exact hashes after queueing. A bounded attempt claim is reserved on the shared project ledger immediately before launch. A failed, interrupted or cancelled attempt keeps its claim and private evidence. A changed task ID does not reset the source's allowance.

- `bubo-audio2face-installation/v1` identifies `sdkRevision`, `target`, `profile: "regression"`, `modelId`, project-relative `toolRoot`, `worker` and `model` file identities, exact `files` inventory and `samplingRate`. Include the full local license/notice and dependency evidence. Relative model configuration resource paths must point to files in this inventory.
- `bubo-audio2face-terms/v1` identifies `task`, `purpose: "local-audio2face-inference"`, the exact `installation`, `modelId`, `expiresAt`, `authorized: true`, and `maximumAttempts` from 1 through 16. Model authorization is separate from the speaker's permitted downstream use.
- `bubo-audio2face-map/v1` lists `bindings` with solver `group` (`skin` or `tongue`), exact `name`, canonical `channel`, `neutral` and optional `gain`. Model-specific mapping is independent of GLB ordering.

Use a `speech` request with `wav`, `authorization`, `installation`, `terms` and `map` file identities, a final decoded `clock`, and the decimal-string `playableStart` and `playableEnd` in the original WAV. The result returns a private canonical speech track and run evidence. Before composition, bind the resulting track to a scoped `speech-animation` grant. The associated approved audio remains a separate game asset.

The production buffered regression invocation remains `bubo-audio2face MODEL_JSON PCM_PACKET RESULT_PACKET`. Bubo supplies the exact prepared PCM digest in the owned worker environment. Rebuilt workers verify it before inference and historical workers still accept the same positional arguments. The direct optional `--pcm-sha256` flag must agree with the environment when both are supplied.

Select `speech.backend: "audio2face-3d-diffusion"` explicitly for offline diffusion. The exact installation must use `profile: "diffusion"`, include the selected `identityIndex` from 0 to 2 and declare the executor's measured `cadence` as a `numerator` and `denominator`. Inventory the matching rebuilt worker, model and solver files separately. Register the exact profile terms and pass the checked installation to `provision` and `speech`. The worker selects the SDK's diffusion executor with host skin and tongue callbacks, neutral conditioning and constant-noise selection. It checks the declared cadence against the loaded executor before inference, and Bubo checks it again when reading the packet. A matching cadence alone never establishes equivalent visual output or determinism. Regression keeps its original 60 Hz and live contracts. [NVIDIA diffusion model card](https://huggingface.co/nvidia/Audio2Face-3D-v3.0)

## Optional offline Audio2Emotion conditioning

An offline `speech` request may explicitly add `conditioning` with the exact `profile` value `audio2emotion-v2.2` and hash-bound `installation` and `terms` references. Leave this field absent for neutral conditioning. Both offline Audio2Face profiles can use the option with a rebuilt worker. The local live route uses the existing neutral regression profile.

Register `bubo-audio2emotion-installation/v1` as an input and `bubo-audio2emotion-terms/v1` as rights. The installation uses the same target and SDK as Audio2Face. Keep its model and license in a separate closed tool root with exactly `LICENSE`, `model.json`, `model_config.json`, `network_info.json`, `network.onnx`, and the locally prepared `network.trt`. Pin release `ce1358310179ed7f6b6ea63fe4fa9de5694c1b87` and source network SHA-256 `92eab06c234b78ee3d5efe4762d0ac198cf39e085f942fe8e1065120e3d411b7`. The local model descriptor references `network_info.json`, `network.trt`, and `model_config.json` by those relative names. Build and record the plan from the selected ONNX for the actual GPU and pinned TensorRT compatibility profile before admission. Bubo verifies the explicitly supplied closure and does not retrieve or build the model. [NVIDIA restricted model and access terms](https://huggingface.co/nvidia/Audio2Emotion-v2.2)

The current terms carry purpose `offline-audio2face-internal-conditioning` and bind the named task, both installations, release revision, model, source network, license notice, authorized WAV, exact playable start and end, and expiry. They record separate authorization for this use under the NVIDIA agreement. Bubo uses the same approved WAV and same shared attempt allowance for the selected Audio2Face path.

The worker drains the classifier into Audio2Face on the shared CUDA stream and exports the same named skin and tongue weights as the neutral path. The private receipt records which installation and terms were used. Model-free tests cover admission and source binding, and provider qualification requires the exact licensed installation and successful linked inference on the intended target. [Pinned NVIDIA SDK offline benchmark](https://github.com/NVIDIA/Audio2Face-3D-SDK/blob/1ca0f02535ed774f5dbcd724a31cd486368dc783/audio2face-sdk/source/benchmarks/executor_blendshape.cpp)

These profiles use the SDK's host blendshape callbacks. The GPU worker has no native run evidence on the current ARM64 fixture environment. Execute the exact worker on a compatible x64 host with a permitted WAV and inventoried SDK/model installation, then measure marked visible contacts and every required runtime preview before accepting a performance.

The 60 Hz regression profile preserves signed preroll up to 30 seconds. Admission reserves enough of the canonical track's key budget for the retained preroll, any partial playable frame, and a terminal key before claiming an inference attempt.

## Opt-in native streaming producer

The `stream` operation accepts the explicit `audio2face-3d-regression` profile. Register the speech request's exact WAV, installation, map, and rights as for the offline operation. Also register `bubo-audio2face-live-open/v1` as an input and `bubo-audio2face-live-admission/v1` as rights. The admission must bind the same speech selection and exact rig for the current task. Use a mono WAV and a calibrated map limited to the rig's articulation channels. Select the worker built from the streaming-capable source above. Omitting the stream profile selects the existing prepared take with a prepared face track and no provider launch.

The pipe opens only the selected request and starts one owned native worker. The game submits ranges of the approved take in order and reads playable PCM as inference covers its face timeline. Sample facial presentation at the audio device's actual position. The last playable sample waits for complete facial coverage. An interruption, deadline, or closed connection retires the worker and leaves private attempt evidence. This profile starts from a completed WAV and does not perform streaming speech synthesis. Neither the provider path nor device latency is natively qualified in the current ARM64 fixture environment.

The private worker invocation `bubo-audio2face --stream MODEL_JSON PCM_PACKET NEW_RESULT_DIRECTORY --pcm-sha256 SHA256` takes the digest of the exact prepared `BUBOPCM1` packet. The worker loads a bounded owned copy and verifies its header and PCM bytes before opening the GPU solver. The owner supplies an attempt directory and leaves the result subdirectory absent for the worker to create. Unix attempts and their PCM files use owner-only permissions. On Windows they inherit access from the selected state location, which must already be restricted to authorized users. The worker feeds the verified samples in 512-sample blocks to one persistent host-solver regression executor. It dispatches the SDK's available inference windows during intake, so a sufficiently long input can produce callbacks before EOF. Short takes may produce their first frame during the final drain.

Result files publish individually by renaming a closed pending file within the owned directory. The private little-endian format is:

| File | Magic | Body |
| --- | --- | --- |
| `open.bin` | `BUBOAFS1` | `u32` sampling rate, frame rate numerator and denominator, total input samples, weight count, then each solver name as `u8` group, `u8` UTF-8 byte length and name bytes |
| `frames-########.bin` | `BUBOAFB1` | `u32` sequence starting at zero, cumulative accepted input samples, and frame count from 1 to 256, then each frame as signed `i64` current and next sample timestamps and the ordered `float32` weights |
| `complete.bin` | `BUBOAFC1` | `u32` batch count, total frame count and input sample count |

The accumulator closes once when the complete source has been consumed. The worker publishes completion only after the final drain matches the SDK's exact frame count and the solver retires. An interrupted attempt may retain earlier packets. For an accepted cancellation of a charged live ticket, the guardian can send one stop command and a fresh challenge over the owned worker's input pipe. The rebuilt streaming worker checks the command between input and callback operations. It acknowledges the guardian job and challenge and exits with the reserved stop code after the final callback wait, CUDA synchronization and solver destruction. It leaves the callback stream incomplete. The guardian checks the matching acknowledgement and exit and confirms the entire owned job has retired. If the worker misses the two-second stop window, the guardian forces retirement. Authority deadlines and other hard cancellation remain active throughout. Older workers can use forced retirement, which leaves no cooperative stop proof.

Use host ownership, admission and completion evidence before treating the stream as a successful operation. The private packet format is separate from the buffered result format and requires a matching host consumer and independent native qualification.

The standalone C++ test below exercises the CPU packet writer and stop control when no model or SDK is installed. It checks the exact bytes, signed timestamps, partial intake, batch boundaries, full completion, fail-closed session limits and inherited pipe commands.

```bash
mkdir -p .bubo
c++ -std=c++20 tests/test-audio2face-stream-packets.cpp -o .bubo/audio2face-stream-packets-test
.bubo/audio2face-stream-packets-test .bubo/audio2face-stream-test-result
```

Run the standalone PCM custody test with an installed OpenSSL 3 development package on Linux. On Windows, use the Windows SDK and link `bcrypt.lib` (`-lbcrypt` with MinGW).

```bash
c++ -std=c++20 tests/test-audio2face-pcm.cpp -lcrypto -o .bubo/audio2face-pcm-test
.bubo/audio2face-pcm-test
python3 tests/test-audio2face-pcm-custody.py .bubo/audio2face-pcm-test
```

On Linux, run `bash tests/test-audio2face-linux-crypto-loader.sh` with a C++20 compiler and Python 3 to check actual loader fallback, a post-admission file replacement, and a same-inode change using a harmless fixture library. The test requires neither OpenSSL nor the NVIDIA SDK.
