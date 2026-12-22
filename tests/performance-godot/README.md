# Godot synthetic facial performance qualification

Run this fixture with an existing Godot 4 editor executable and the unvoiced, two-second Blender test package. The reference producer is Hephaera `c25b2bcfbb9ea5b1b170b560e90d00c3d6d27083`, its Bubo pin `6f57154fc3638838e7c469ca442045879865f4d4`, and Blender 4.5.18 LTS. Generate the fixture from that disposable Hephaera checkout.

```bash
git submodule update --init --checkout runtime/bubo
bash commands/build-bubo-runtime.sh Release
python3 tests/test-performance-installed.py --evidence .local/godot-source --blender /absolute/path/to/blender
node -p 'require("./.local/godot-source/summary.json").results.clone.blender.package'
```

Read `results.clone.blender.package.path` relative to the generated clone project at `.local/godot-source/run-*/c/`. Pass the parent `portable` directory and the receipt's `results.clone.blender.package.sha256`. The reference digest is `7c2235303f2b1e5437af29184e1c9503bb10884f9fe388d0befed5d969c40b69`. Use the verified digest from your exact fixture.

Run from Bubo with a fresh evidence path. The following options select the Windows hardware-audio fixture and also exercise an exported data pack.

```powershell
python tests/test-performance-godot.py --godot $godot --package $portable `
  --package-sha256 $packageSha256 --evidence .bubo/godot-qualification `
  --audio-driver WASAPI --require-hardware-audio --expect-architecture arm64 `
  --pack --check-seek-rejections
```

Use `--headless-display` to inspect engine state without rendering screenshots. Select the audio driver independently. The optional Windows ARM64 check exports a data-only PCK, then launches it with the same Godot executable from an empty directory. Audio evidence measures the engine's playback clock.

The report records the launcher digest separately from the actual Godot executable path, digest and binary architecture observed inside each run. The staged package manifest is authenticated before parsing, and each dependency is checked against that exact manifest. Run `python tests/test-performance-godot-staging.py` to exercise changed manifests and dependency custody.

The played interval starts at WAV sample 1200. Godot's `AudioStreamPlayer` and mix latency supply the face clock. A paused seek holds the requested face pose and starts a new decoded stream at the selected offset on resume. The fixture estimates the decoded origin after each seek from measured playback and elapsed time and applies a 480-sample tolerance. The optional failure controls shift the selected offset by a full 1,200 samples and require each path to reject it. The fixture stops the actor's audio on tree exit and verifies that the old face binding cannot be applied after removal. [Godot audio synchronization](https://docs.godotengine.org/en/stable/tutorials/audio/sync_with_audio.html), [Godot binary architecture](https://docs.godotengine.org/en/4.6/classes/class_engine.html#class-engine-method-get-architecture-name)

The imported `SmithFace` retains both primitive surfaces as one Godot mesh with asymmetric blink deformation. The fixture checks both independent actors' named morphs and signed local jaw, the original ForgeIdle hand and hammer hierarchy, and preserved equipment transforms after applying the face. `project-playback` and `pack-playback` retain the logs and, when a display is selected, the two-actor image and independent paused and held captures. This is synthetic playback evidence for the recorded Godot build, renderer and audio driver.
