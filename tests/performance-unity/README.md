# Unity Editor facial performance qualification

The test uses the existing Unity receiver, Bubo's sealed-package converter, and the same unvoiced two-second Blender fixture described in the [Godot fixture producer instructions](../performance-godot/README.md). It generates a separate synthetic PCM test tone. The first 1,200 samples and the last 1,300 samples lie outside the 48,000-sample playable interval.

Use an existing, activated Unity 6.0 Editor matching the seed's exact `ProjectSettings/ProjectVersion.txt`. Supply a disposable synthetic seed whose reviewed, self-contained GLB `ScriptedImporter` and its dependencies are already under `Assets`. The importer must produce a GameObject asset, readable skinned meshes with usable morph frames, and a `ForgeIdle` animation subasset at the original unit scale. The seed's package manifest may contain Unity built-in modules. The runner stages a new copy of its project sources, bypasses the package manager and never opens the seed as an Editor project. Configure the seed and Editor for offline use ahead of time. [Unity Editor command-line arguments](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/command-line-arguments/editor)

Inspect the real importer first. The optional native test needs an explicitly selected Editor. The CPU staging tests can run independently.

```powershell
python -B tests/test-performance-unity-staging.py

python -B tests/test-performance-unity.py --unity $unity --seed-project $seed `
  --package $portable --package-sha256 $packageSha256 `
  --inspect-import --evidence .bubo/unity-import
```

Inspect `qualification.json` for the importer type, actual transform paths and local rest rotations, meshes, submeshes, blend shapes and imported clip names. Verify which imported submesh represents each source primitive and calibrate the expected signed jaw axis against the importer. Use the same Editor, seed and sealed package for playback.

Save a local `bubo-unity-performance-routes/v1` JSON with these fields. The importer type and paths depend on the actual selected importer. Use exact names reported by the inspection with no leading slash. Use separate paths and submesh zero for split renderers, or use the verified submesh per primitive if the importer merges them into one renderer.

| Field | Value |
|---|---|
| `schemaVersion` | `bubo-unity-performance-routes/v1` |
| `importer` | Exact fully qualified type from the import report |
| `bodyRoot`, `hand`, `hammer` | Imported rig root, `HandR` and its `Hammer` child, relative to the instantiated actor |
| `jawAxis` | Independently calibrated signed unit XYZ axis in the imported jaw's local-rest space |
| `channels` | Five exact route objects as described below |

Each route includes `id`, `node`, `sourceNodeName`, `sourceTargetName` and the imported transform `path`. Supply routes in the order returned by the exact `project/Assets/BuboPerformanceQualification/curves.json` conversion. For the original fixture, the source identities are:

| Semantic ID | Source node/name | Source primitive | glTF target |
|---|---|---|---|
| `blink.left` | `10` / `SmithFace` | `0`, `1` in separate routes | index `0`, `BlinkLeft` |
| `blink.right` | `10` / `SmithFace` | `0`, `1` in separate routes | index `1`, `BlinkRight` |
| `jaw.open` | `2` / `Jaw` | bone | `Jaw` |

Each morph route adds `primitive`, `sourceTargetIndex`, `submesh`, `morphName` and the actual positive `morphScale` from the importer. Bone routes add `importedBoneRest` and `axialBasis` as XYZW quaternions. Follow the published [Unity rest and axis mapping](../../resources/model-to-performance/engines/unity/README.md).

```powershell
$routesDigest = (Get-FileHash -Algorithm SHA256 $routes).Hash.ToLowerInvariant()
python -B tests/test-performance-unity.py --unity $unity --seed-project $seed `
  --package $portable --package-sha256 $packageSha256 `
  --routes $routes --routes-sha256 $routesDigest --evidence .bubo/unity-playback
```

Playback creates a disposable scene with two independently bound instances of the real imported asset. It reads native blend-shape deltas for both primitives, checks left/right peak weights and signed jaw rotation, samples the imported body action before applying the face, and compares the root, hand and hammer transforms. The scene samples an actual `AudioSource.timeSamples` position, then pauses, resumes and seeks. It interrupts the first actor, checks that audio stopped and the stale binding rejects a sample, and binds a new neutral instance while the second actor stays unchanged. The Editor report identifies the exact import, staging bytes and measured decoded positions. It covers Unity Editor play mode. Packaged player, rendered appearance, hardware output latency and target-device checks remain separate. [Unity AudioSource sample position](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AudioSource-timeSamples.html)
