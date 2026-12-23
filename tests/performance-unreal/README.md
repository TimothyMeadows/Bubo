# Unreal facial performance qualification fixture

This opt-in lane uses the same unvoiced two-second, split-face Blender package as the [Godot producer instructions](../performance-godot/README.md). Use a locally installed Unreal Engine 5.6 patch and matching Win64 Unreal Build Tool and C++ toolchain already configured for offline builds. The fixture creates a disposable project and builds the actual Bubo receiver source into its module.

## Prepare imported Content

In a disposable Unreal Editor project on the same patch, import the exact sealed `performance.glb` under `/Game` using a reviewed local Interchange configuration. Keep `performance.glb` as the source filename. Import the skeletal mesh, morph targets, skeleton and actual `ForgeIdle` animation sequence on the same skeleton. Preserve the two facial sections and nonzero target deltas. For the hammer attachment, preserve its imported bone below the reviewed hand or provide a reviewed socket on the hand or one of its descendants. Retain the importer-recorded source metadata on both the mesh and animation. An importer that drops the facial sections, the reviewed body sequence or the source digest cannot qualify this fixture. [Epic Interchange import reference](https://dev.epicgames.com/documentation/en-us/unreal-engine/interchange-import-reference-in-unreal-engine) and [Epic skeletal mesh import settings](https://dev.epicgames.com/documentation/en-us/unreal-engine/python-api/class/InterchangeGenericCommonSkeletalMeshesAndAnimationsProperties?application_version=5.6)

Provide only the synthetic saved `Content` directory, with its required mesh, skeleton, animation and transitive asset files. The runner admits Unreal asset files and bulk data. It copies no project configuration, plugins, executable code or caches from the import project. List the exact file inventory and its digest before approving it.

```powershell
python -B tests/test-performance-unreal.py --inspect-content --content $importedContent
python -B resources/model-to-performance/engines/export-native-curves.py --package $portable `
  --package-sha256 $packageSha256 --output .bubo/unreal-reviewed-curves.json
```

Write a local route receipt whose top-level fields are:

| Field | Expected value |
|---|---|
| `schemaVersion` | `bubo-unreal-routes/v1` |
| `engineVersion` | Exact patch, for example `5.6.1` |
| `packageSha256`, `glbSha256`, `contentSha256` | Exact reviewed manifest, GLB and Content inventory digests |
| `mesh`, `body` | Exact `/Game` object paths, for example `/Game/Forge/Smith.Smith` and `/Game/Forge/ForgeIdle.ForgeIdle` |
| `root`, `hand`, `prop` | Actual imported root bone, hand bone and prop bone or socket |
| `routes` | One row for each of the five exact channels in `unreal-reviewed-curves.json`, in the same order |

Each row contains `id`, `node`, `nodeName`, `name` from the converter and `importedTarget` from the native asset. Each morph row also contains the exact source `primitive`, `targetIndex` and reviewed imported LOD 0 `section`. The left and right controls need separate morphs, and one morph can bind across both sections. The first primitive deliberately has zero left-blink position deltas. The second primitive must deform under the left blink, and both must deform under the right blink. The jaw row supplies `importedBoneRest` and `axialBasis` as XYZW quaternions and a separately calibrated signed unit `jawAxis` XYZ in imported local-rest space. Use the authored-jaw direction measured on the imported actor when approving that axis. [Bubo Unreal receiving contract](../../resources/model-to-performance/engines/unreal/README.md)

## Run the fixture

```powershell
$routesSha256 = (Get-FileHash -Algorithm SHA256 $routes).Hash.ToLowerInvariant()
python -B tests/test-performance-unreal-staging.py
python -B tests/test-performance-unreal.py --engine $engineDirectory --content $importedContent `
  --content-sha256 $contentSha256 --package $portable --package-sha256 $packageSha256 `
  --routes $routes --routes-sha256 $routesSha256 --output .bubo/unreal-qualification
```

`$engineDirectory` is the existing installation's `Engine` directory. Supply a fresh output path. Use `--prepare-only` in place of `--engine` to stage the fixture without launching Unreal. Set `BUBO_UNREAL_CPU_FIXTURE_PACKAGE` to a generated Blender portable directory to include the real sealed package in the CPU staging suite.

On successful native execution, `qualification.json` binds the exact Unreal patch, Editor/UBT executables, fixture source and shared converter, imported Content, sealed package, GLB, routes and converted curves. The runner requires one clean success in Unreal's named automation result and a fresh nonce-bound observation. The test reads importer metadata, checks the asymmetric section deltas, binds two actors to the receiver, checks weights, interpolation and signed jaw output, and measures hand and prop motion. It verifies root, hand and prop transforms across facial updates and teardown. [Epic automation command-line options](https://dev.epicgames.com/documentation/en-us/unreal-engine/run-automation-tests-in-unreal-engine)

The Editor lane runs with NullRHI. CPU staging produces no qualification report.

## Windows cooked player

Install or select the matching Win64 engine, MSVC and Windows SDK for a local Development cook. Select a Windows audio output that reports playback position through Unreal. Generate the synthetic source into an existing scratch directory and import it at `/Game/BuboFixtureTone.BuboFixtureTone` as mono, non-looping audio. Preserve the original WAV, use PCM compression, keep the SoundWave at 24 kHz and leave waveform processing off. [Unreal packaging documentation](https://dev.epicgames.com/documentation/en-us/unreal-engine/packaging-your-project) · [Unreal audio playback position](https://dev.epicgames.com/documentation/en-us/unreal-engine/python-api/class/AudioComponent?application_version=5.6) · [Sound asset compression types](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Engine/Sound/ESoundAssetCompressionType?application_version=5.5)

```powershell
python -B tests/test-performance-unreal-player.py --write-audio .bubo/BuboFixtureTone.wav
```

After saving the SoundWave, refresh `$contentSha256`, update the routes receipt with that digest, and rehash the receipt. The runner checks the original importer metadata and compares the imported 16-bit PCM with the staged 50,500-frame WAV. Playable source samples `[1200, 49200)` match the length of the portable clip.

```powershell
python -B tests/test-performance-unreal-player-staging.py
python -B tests/test-performance-unreal-player.py --engine $engineDirectory --content $importedContent `
  --content-sha256 $contentSha256 --package $portable --package-sha256 $packageSha256 `
  --routes $routes --routes-sha256 $routesSha256 --output .bubo/unreal-player-qualification
```

Use `--prepare-only` for CPU staging. A native run first requires the verified Editor import, then builds and launches a separate packaged game. The report ties the player observations to the exact inner executable, cooked file inventory, face curves and Editor import receipt. The game checks the cooked SoundWave format and duration, then drives the facial curves from reported playback position and checks playback, pause, resume, seek, interruption and per-actor cleanup. Cooked sample-by-sample comparison, project AnimBlueprint integration, rendered deformation, acoustic latency and performance under game load require separate evidence.
