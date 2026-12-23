# Unity facial performance qualification

The test uses the existing Unity receiver, Bubo's sealed-package converter, and the same unvoiced two-second Blender fixture described in the [Godot fixture producer instructions](../performance-godot/README.md). It generates a separate synthetic PCM test tone. The first 1,200 samples and the last 1,300 samples lie outside the 48,000-sample playable interval.

Use an existing, activated Unity 6.0 Editor matching the seed's exact `ProjectSettings/ProjectVersion.txt`. Supply a disposable synthetic seed whose reviewed, self-contained GLB `ScriptedImporter` and its dependencies are already under `Assets`. The importer must produce a GameObject asset, readable skinned meshes with usable morph frames, and a `ForgeIdle` animation subasset at the original unit scale. The seed's package manifest may contain Unity built-in modules. The runner stages a new copy of its project sources, bypasses the package manager and never opens the seed as an Editor project. Configure the seed and Editor for offline use ahead of time. [Unity Editor command-line arguments](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/command-line-arguments/editor)

Inspect the real importer first. The optional native test needs an explicitly selected Editor. The CPU staging tests can run independently.

```powershell
python -B tests/test-performance-unity-staging.py

python -B tests/test-performance-unity.py --unity $unity --seed-project $seed `
  --package $portable --package-sha256 $packageSha256 `
  --inspect-import --evidence .bubo/unity-import
```

Inspect `qualification.json` for the actual transform paths and local rest rotations, meshes, submeshes, blend shapes and imported clip names. Reconcile the submesh routes against the source primitive ownership and calibrate the expected signed jaw axis against this importer. Review the route map together with the exact import receipt and keep the inspection directory intact. Its GLB `.meta` records the original import settings and is copied into the separate playback project. Use the same physical Editor, seed contents and sealed package for playback.

Save a local `bubo-unity-performance-routes/v3` JSON with these fields. Use exact names reported by the inspection with no leading slash. Use separate paths and submesh zero for split renderers, or use the distinct verified submesh per primitive if the importer merges them into one renderer.

| Field | Value |
|---|---|
| `schemaVersion` | `bubo-unity-performance-routes/v3` |
| `bindingBasis` | Exact `observations.bindingBasis` object from the reviewed import report. It binds the Editor executable and version, physical seed, sealed package and GLB, curves, importer implementation asset, native dependency and metadata digests, and the reconciled imported output fingerprint. |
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
$inspection = '.bubo/unity-import/qualification.json'
$inspectionDigest = (Get-FileHash -Algorithm SHA256 $inspection).Hash.ToLowerInvariant()
python -B tests/test-performance-unity.py --unity $unity --seed-project $seed `
  --package $portable --package-sha256 $packageSha256 `
  --routes $routes --routes-sha256 $routesDigest `
  --inspection $inspection --inspection-sha256 $inspectionDigest --evidence .bubo/unity-playback
```

Inspection records `observations.importedOutput` from the actual imported prefab and `ForgeIdle` AnimationClip. Its fingerprint covers hierarchy, local transforms and activation, each renderer's mesh and submeshes, vertex data, indices, skin bind poses and all per-vertex influences, morph deltas and frames, and the imported body's curve bindings and keys. Playback recomputes those observations before entering Play Mode and again before binding the actors. A repeat import with unchanged settings and different output fails the reviewed comparison. [Unity mesh bone weights](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Mesh.GetAllBoneWeights.html) · [Unity imported animation curves](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AnimationUtility.GetEditorCurve.html)

Playback creates a disposable scene with two independently bound instances of the imported asset. It verifies the driver's morph scale against the actual full-deformation frame and measures baked neutral and peak vertex movement for each lid route on both source primitives. It samples imported `ForgeIdle` for hand and hammer motion. The fixture separately creates `SyntheticBodyJawCompetition` to write a measured negative local jaw angle before the positive facial overlay. It checks the root, hand and hammer transforms across those facial writes.

The scene samples the actual `AudioSource.timeSamples` position, then pauses, resumes and seeks. It interrupts the first actor, checks that audio stopped and the stale binding rejects a sample, and binds a new neutral instance while the second actor stays unchanged. The Editor report identifies the exact import, staging bytes, measured deformation and decoded positions. [Unity AudioSource sample position](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/AudioSource-timeSamples.html)

## Windows standalone player

Use the same reviewed import and routes with a Windows Unity Editor installation that already supports the Windows 64-bit standalone build target. Run on the Windows device intended for the qualification. Use a fresh evidence directory alongside the preceding Editor runs.

```powershell
python -B tests/test-performance-unity.py --unity $unity --seed-project $seed `
  --package $portable --package-sha256 $packageSha256 `
  --routes $routes --routes-sha256 $routesDigest `
  --inspection $inspection --inspection-sha256 $inspectionDigest `
  --standalone-player --evidence .bubo/unity-player --timeout-seconds 1200
```

The Editor verifies the import, serializes the reviewed assets into the disposable scene and builds the standalone executable. The runner inventories that build and launches its executable as a separate process. The Player exercises the baked morph, body playback, audio position, interruption and replacement assertions with the packed assets. It records the build GUID, executable identity and run nonce. The evidence retains separate Editor build and Player reports, logs and the exact build inventory. If the packed geometry check finds stripped vertex data, review the seed’s Optimize Mesh Data setting and repeat the import inspection against the revised seed. [Unity custom player builds](https://docs.unity3d.com/6000.0/Documentation/Manual/build-script-build.html) · [Unity Windows Player settings](https://docs.unity.com/en-us/engine/6000.0/manual/platform-specific/windows/playersettings)

The Player lane measures decoded audio position and the receiver's deformed geometry on the selected machine. Rendered appearance, acoustic latency and performance under game load require separate evidence.
