# Buffered local facial playback

`Bubo.Performance.Application.BufferedPerformanceTransport` is a callable .NET port for one completed, authorized mono WAV and an already prepared, synchronized face take. It loads an exact playable interval, keeps audio and poses in bounded memory, and uses the device's presented audio sample position. The port supports selected games or local tools that opt into a buffered NPC path. The game or a qualification fixture owns the output device.

## Admit the prepared line

The host supplies the normal full-art API 2 execution context. Register the request, exact WAV and prepared track as `input`. Register the receiving decision as `rights` after verifying the applicable existing audio and facial use permissions. That record binds the two file identities, task, expiry and playable interval. It is specific to local playback of this already prepared pair and carries no publication permission.

| Document | Fields |
| --- | --- |
| `bubo-buffered-live-open/v1` | `optIn: true`, `ticket` with session UUID and positive generation, `wav`, `face`, `admission` exact file identities, `playableStart` and `playableEnd`, `limits` |
| `bubo-buffered-live-admission/v1` | `task`, `purpose: "model-to-performance-buffered-live"`, `authorized: true`, `expiresAt`, exact `wav`, `face`, `playableStart` and `playableEnd` |
| `bubo-buffered-face-take/v1` | Exact `rigFingerprint`, sample `clock` with rate and length, ordered canonical `channels`, same-width normalized `neutral` vector, and ordered `frames` of `at` and normalized `values` |

All sample positions are decimal strings. The WAV is an original approved mono PCM or float32 recording. The port preserves its rate and exact selected interval. The face clock starts at zero, ends at the playable frame count, and ends on its declared neutral pose. The recipient binds the negotiated channel order and rig to the actual actor before presenting values. A typical 24 kHz, 60 Hz face take uses a minimum face interval of 400 samples.

`limits` uses the fields of `LivePerformanceLimits`. Supply the PCM sample rate in `rate`, one `audioChannels`, PCM `capacity` and `maximumBlock` in audio samples, `facialCapacity` in queued poses, and the `minimumFaceInterval`, `lookAhead`, `hold`, `release`, and `maximumFrames` limits in audio samples. Supply an invariant .NET time span in `lifetime`. The effective lifetime ends at the admission expiry if it is earlier. The underrun values are 0 for hold then release and 1 for pause. The port checks that the prepared face schedule can reach the startup watermark with both negotiated buffers. It supports audio from 8 to 96 kHz up to 100 seconds per authorized recording. The session releases its private PCM storage on close, cancel, expiry detected by a call, or disposal.

If the host supplies `maxPrivateBytes`, the port checks a per-session allocation budget before decoding audio or allocating playback queues. It reserves 512 KiB of framing and fixed overhead, sixteen times each registered JSON file's byte length, four bytes per sample in the selected PCM interval, ring and scratch block, and storage for each queued face vector. The source WAV is validated and decoded from a bounded stream. This accounting covers the port's owned buffers. A process-wide working-set limit and device memory measurements remain separate.

## Use the managed port

```csharp
using var line = BufferedPerformanceTransport.Open(workspace, requestRef);
var ticket = line.Info.Ticket;
var ack = line.PushAudio(ticket, sequence: 0, start: new Tick(0), count: 1024);
var writtenToDevice = line.ReadForPlayback(ticket, pcmOutput);
var state = line.Present(ticket, new Tick(actualDevicePlayedSamples), faceOutput);
```

Use `ack.NextSequence`, `ack.NextStart`, and `ack.AvailableFrames` to feed only admitted samples. Retry the same sequence and position after backpressure. A direct caller passes buffer spans no larger than the negotiated block. Playback starts when both audio and prepared facial results cover the startup watermark. Give `Present` the monotone number of samples the device actually played within this line. The game owns playback, buffering, subtitles, and the face bindings. Handle a `Pause` underrun through the selected audio-device policy.

After submitting all audio, call `Flush`, drain it through the device, and wait for `Present` to return `Ended` at the exact playable endpoint before `Close`. On interruption or actor reuse, call `Cancel` or dispose the old port and discard callbacks carrying that generation. The host can cancel when authorization is revoked. This code launches no provider and records no new audio.

## Use the local pipe

Call `BufferedPerformancePipe.CreateEndpoint()` and run `BufferedPerformancePipe.ServeOnce(workspace, endpoint, cancellation: token)` on the authorized host. Connect using a local .NET `NamedPipeClientStream` in byte mode. The server creates a single-connection, current-user-only endpoint and applies the context's timeout and session lifetime. Windows rejects remote named-pipe clients at creation. Linux uses the runtime's Unix socket under the process's temporary directory. Set an owned repository-local `TMPDIR` short enough for its socket path. Pass the endpoint only to the intended game-side audio port. A disconnect, timeout, or cancellation retires the session.

Send newline-delimited UTF-8 JSON objects using `schemaVersion: "bubo-buffered-live-command/v1"`. The server replies with one JSON object per line using `bubo-buffered-live-response/v1` and `operation`, `status`, and optional `data` or `error`.

| Command | Command-specific fields |
| --- | --- |
| `open` | `request` exact registered request file identity |
| `push-audio` | `ticket`, zero-based `sequence`, absolute decimal `position`, and requested `frames` |
| `read-audio` | `ticket` and requested `frames`; the reply contains the actual count and mono float samples |
| `present` | `ticket` and decimal `position` giving the device's played sample count; the reply contains the presentation state and pose vector |
| `flush` | `ticket`; the reply contains the exact playable endpoint |
| `cancel`, `close` | `ticket`; a successful command ends this pipe connection |

The negotiated wire block is at most 4,096 frames. Commands cannot exceed 8 KiB. Omit inapplicable fields. Explicit JSON nulls, other malformed packets and oversized packets close the connection. The pipe rejects unexpected fields and returns `backpressure` without spending a sequence. Commands for another session or generation return `stale`. A `close` on an expired or canceled ticket also returns `stale`. A valid command with invalid state returns `rejected` and the host may send a corrected command.

## Launch with Bubo

```bash
bubo model-to-performance stream --api-version 2 --root PROJECT \
  --host-context PROJECT_CONTEXT_JSON --request PROJECT_LAUNCH_JSON
```

The host registers the launch request as an input and supplies `operation: "stream"` in the existing `bubo-performance-request/v1` envelope. Its `stream` object contains `optIn: true`, the exact registered `open` request identity and a fresh `bubo-face-` endpoint from `BufferedPerformancePipe.CreateEndpoint()`. The host starts Bubo and connects the audio port while the command is running. The first pipe command must select that exact open request. The CLI returns its ordinary machine-readable execution result after the session terminates. The private attempt receipt records queued samples, samples from fully transmitted `read-audio` responses, the last position reported by playback, and the terminal status. PCM, transcripts and face arrays remain outside the receipt.

Capability discovery reports this as `bufferedPlayback` with a local pipe and prepared mono PCM. Use the optional device fixture below to observe the selected output.

## Use an incremental Audio2Face take

The same pipe protocol can select an authorized completed mono WAV and the streaming-capable regression worker using `stream.profile: "audio2face-3d-regression"`. The host explicitly selects the registered `bubo-audio2face-live-open/v1` request and its live admission in a full-art LOCAL context. The opening request identifies the exact voice bytes and playable interval, the registered installation and model terms, the speech mapping, the admitted rig, and the actor-generation ticket. Use an articulation-only map for the rig and size the audio ring for a full PCM block beyond the first usable provider face frame. The 60 Hz regression admission rejects startup bounds that could fill the ring before that frame.

The game sends ranges of the admitted recording rather than arbitrary new PCM. As the owned worker returns named facial values, `read-audio` exposes the corresponding playable samples. The final sample requires complete verified facial coverage. The pipe retires on authorization withdrawal, its common deadline, cancellation, or a provider failure. A closed session proves that the game reported playback through the complete admitted interval. It does not establish inference quality or audio-device latency. Only the selected `audio2FaceLive` profile loads the native worker. [Worker and setup details](../resources/model-to-performance/audio2face/README.md)

## Verify locally

```bash
dotnet run --project src/runtime/model-to-performance/Tests/Performance.Tests.csproj
dotnet build src/Bubo.Cli/Bubo.Cli.csproj -c Debug
dotnet run --project src/runtime/model-to-performance/Tests/Performance.Tests.csproj -- \
  --stream-cli src/Bubo.Cli/bin/Debug/net10.0/bubo.dll
```

The default synthetic fixture drives exact decoded WAV samples and prepared face poses through the managed port and an actual local named pipe. It exercises an unapproved request, mismatched intervals, startup buffering, exact sequences and acknowledgments, byte bounds, backpressure, a stale actor generation, expiry, and current cancellation with a simulated device sample cursor.

On Windows, this opt-in command plays a quiet synthetic chirp through the selected output and exercises full drain and active cancellation in two fresh protected sessions. Supply the exact published local apphost, its clean revision, catalogue digest and `build-info.json` digest. `DEVICE_INDEX` selects a WinMM output explicitly.

```bash
python -B tests/test-performance-live-device.py \
  --bubo "$BUBO" --revision "$REVISION" --catalogue "$CATALOGUE" \
  --build-receipt-sha256 "$BUILD_RECEIPT_SHA256" --device-index "$DEVICE_INDEX" \
  --retain-evidence
```

The fixture checks that the protected pipe delivers the original synthetic PCM, observes a matching authored jaw pose at device-reported positions, and binds both terminal receipts to their exact sessions. In the cancel case it pauses the device and confirms unread PCM and a driver-owned header immediately before reset. The optional evidence flag retains two disposable fixture projects under `.bubo/live-device-fixture/`. Ordinary tests use `--self-test` and leave the audio output idle. This fixture qualifies the prepared path through the selected device stream. Acoustic latency, native inference and gameplay acceptance need their own runs.

## Verify a browser actor driven by live PCM

The Windows browser fixture launches the verified Bubo apphost with two fresh protected sessions and renders the sealed synthetic Blender actor in Three.js. The local test page connects to the named pipe through its browser controller. The browser uses a 24 kHz AudioWorklet whose sample count advances when it writes prepared PCM to the audio graph. The fixture mutes the final output. It records the consumed PCM digest, actor pose, body and prop movement, and the second actor's separate jaw state. The normal session deliberately drains its worklet queue, checks the held audio position and pose, resumes at the next sample and closes after complete playback. The interruption session checks pending audio, resets the worklet, and rejects a callback from the retired generation.

Use the silent two-second portable package from the [Godot fixture producer](../tests/performance-godot/README.md), the matching clean local Bubo build receipt, and existing local Three.js r180 and Playwright Core modules. Supply the browser executable and a fresh evidence directory. The output retains private synthetic fixture inputs, browser observations, the held and neutral renders from the same camera, and exact start and terminal receipts.

```powershell
python -B tests/test-performance-live-browser.py --self-test
python -B tests/test-performance-live-browser.py --bubo $bubo --revision $revision `
  --catalogue $catalogue --build-receipt-sha256 $receiptSha256 --node $node `
  --browser $edge --playwright $playwrightEntry --three $threePackage `
  --package $portable --package-sha256 $packageSha256 --evidence .bubo/live-browser-qualification
```

This run measures prepared PCM rendered by the browser audio graph and the matching Three.js scene. Pose lag describes the difference between the latest worklet sample reported to the page and the sample used to render the pose. The separate WinMM fixture measures the selected device stream. Native inference, acoustic latency and game-device acceptance require their own runs.
