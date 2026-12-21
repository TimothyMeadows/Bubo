# Optional Audio2Face regression worker

The worker accepts the 16-bit/24-bit/32-bit integer or 32-bit float local WAV format through Bubo's speech operation. Bubo checks the real decoded interval, downmixes stereo if applicable, and resamples to the selected executor's configured rate. The centered Hann-windowed sinc path preserves absolute phase and has zero net filter delay. The SDK queries its actual input rate and frame fraction before inferring. It uses neutral conditioning and names skin and tongue controls from their solvers. Bubo reads callbacks independently, checks signed sample times and finite valid weights, then maps solver names to the canonical speech track.

The SDK source reference is NVIDIA Audio2Face-3D-SDK `1ca0f02535ed774f5dbcd724a31cd486368dc783`. Build its `audio2x` target separately using the pinned source and ABI. The SDK documents CUDA 12.8–12.9 and TensorRT 10.13–10.x. Select a compatible compiler, CUDA arch, reviewed regression model, runtime engine, and solver data for the exact target. Register the model only after accepting its applicable terms separately from the SDK. The SDK setup and GPU drivers are managed outside Bubo.

```bash
cmake -S resources/model-to-performance/audio2face -B .bubo/audio2face-build \
  -DBUBO_AUDIO2FACE_SDK_ROOT=ABSOLUTE_SDK_BUILD_OUTPUT/audio2x-sdk
cmake --build .bubo/audio2face-build --config Release
```

The SDK output directory must contain `include` and the exact `lib/audio2x` link library. For multi-configuration SDK builds, set `AUDIO2X_LIBRARY` explicitly to the selected Release link library during configuration. Install the worker, SDK and dependency libraries together in a dedicated project tool closure. Keep the target registry limited to `win-x64` or `linux-x64` with compatible CUDA hardware. This CMake source stays outside ordinary CPU builds. Sources and interface documentation are available in the [pinned SDK](https://github.com/NVIDIA/Audio2Face-3D-SDK/tree/1ca0f02535ed774f5dbcd724a31cd486368dc783) and the [model terms and component matrix](https://github.com/NVIDIA/Audio2Face-3D).

## Protected speech operation

Under a full-art LOCAL host selection with an explicit hash-bound media policy and shared media-state root, register the exact reviewed WAV as `input`, its `speech-analysis` grant as `rights`, the mapping and installation as `input`, and the installation terms as `rights`. Register the exact worker executable as a host tool. Use the built Bubo apphost for GPU operations so the existing GPU guardian can own execution and verify exact hashes after queueing. A bounded attempt claim is reserved on the shared project ledger immediately before launch. A failed, interrupted or cancelled attempt keeps its claim and private evidence. A changed task ID does not reset the source's allowance.

- `bubo-audio2face-installation/v1` identifies `sdkRevision`, `target`, `profile: "regression"`, `modelId`, project-relative `toolRoot`, `worker` and `model` file identities, exact `files` inventory and `samplingRate`. Include the full local license/notice and dependency evidence. Relative model configuration resource paths must point to files in this inventory.
- `bubo-audio2face-terms/v1` identifies `task`, `purpose: "local-audio2face-inference"`, the exact `installation`, `modelId`, `expiresAt`, `authorized: true`, and `maximumAttempts` from 1 through 16. Model authorization is separate from the speaker's permitted downstream use.
- `bubo-audio2face-map/v1` lists `bindings` with solver `group` (`skin` or `tongue`), exact `name`, canonical `channel`, `neutral` and optional `gain`. Model-specific mapping is independent of GLB ordering.

Use a `speech` request with `wav`, `authorization`, `installation`, `terms` and `map` file identities, a final decoded `clock`, and the decimal-string `playableStart` and `playableEnd` in the original WAV. The result returns a private canonical speech track and run evidence. Before composition, bind the resulting track to a scoped `speech-animation` grant. The associated approved audio remains a separate game asset.

The worker implements the buffered local regression profile and host-solver callbacks. Live streaming, device-solver callbacks, diffusion, and Audio2Emotion require separate implementation and qualification. The GPU worker has no native run evidence in the current ARM64 fixture environment. Execute the exact worker on a compatible x64 host with a permitted WAV and inventoried SDK/model installation, then measure marked visible contacts and every required runtime preview before accepting a performance.

The 60 Hz regression profile preserves signed preroll up to 30 seconds. Admission reserves enough of the canonical track's key budget for the retained preroll, any partial playable frame, and a terminal key before claiming an inference attempt.
