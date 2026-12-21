# Model to performance

This API 2 workflow makes a timed facial clip on an existing actor. Blender 4.5 LTS authors morph weights and local facial bone rotations, keeps a named existing body clip, and saves an editable source. A second Blender process checks the actual exported GLB. The portable directory contains the GLB, the measured target binding table, and the exact package descriptor. Keep approved audio in the game’s audio asset library and bind its playable sample range by asset ID.

## Run from a host

```bash
bubo capabilities --api-version 2
bubo model-to-performance --help
bubo model-to-performance OP --api-version 2 --root PROJECT \
  --host-context PROJECT_CONTEXT_JSON --request PROJECT_REQUEST_JSON
```

The host registers the request and each source identity in an art context with the current style and engine selection. Production stages use paths relative to the project and files with exact SHA-256 identities. Only the registered Blender executable uses an absolute path. The canonical JSON shapes are in [contracts.schema.json](schemas/contracts.schema.json). The CLI also enforces semantic checks such as ordered keys, calibrated target ranges, current rights, and byte identity.

| Operation | Input and result |
| --- | --- |
| `doctor`, `setup` | Report available operations and prerequisites. Both are read-only. |
| `init` | Register a recipe at a fresh task, asset, and version. A revision can retain its previous manifest. |
| `inspect`, `status` | Show declared channel coverage and current stage identities. |
| `prepare-rig` | Inspect the exact registered editable source with Blender. The report supplies the `rig/<inspection SHA-256>` review subject. |
| `compose` | Resolve ownership and compose the protected normalized tracks to exact target curves. |
| `speech` | Optionally produce a normalized speech track before initializing the recipe. This requires an independently verified local Audio2Face installation and exact take authorization. |
| `poses`, `capture` | Optionally produce a normalized GNM authored or capture track before initialization. These routes require a registered Windows x64 Python/model closure, current terms, explicit source authority and the shared native owner. |
| `bake` | Bind the exact prepared rig and independent model decision, save Blender and GLB, and verify with another Blender process. |
| `export`, `verify-package` | Reread the completed package, inventory, exact source and bake receipts and bindings without changing the candidate or launching Blender. |
| `validate` | Validate the exact current recipe, composition, or baked package at its available stage. |

Run calibration and keep the selected rig map tied to the actual Blender inspection fingerprint. A named shape key has an exact object, target, range and neutral weight. A bone mapping names one object, bone and unit local rotation axis and uses radians. Conflicting owners, changed targets or inconsistent neutral values stop authoring. The fixed Blender script closure is covered by the compiled Bubo resource catalogue. The script never runs embedded Blender code or installs anything.

The native Blender profile accepts a maximum of 600 seconds and 100,000 composed curve keys. The portable binding table allows 512 entries across all primitives and bones. CPU-only composition has separate limits. `capabilities` reports the native authoring and delivery limits.

Keep the exact `bakeReceipt` returned by the first verified bake in the host's protected state. Register it as an input and include its original identity in a repeat bake, export, package verification, or status and validation of a completed bake. The receipt identifies both private authored artifacts and the separately verified portable copy.

Consecutive signed facial bone angles must differ by less than 180 degrees so the portable quaternion clip follows the authored direction. Insert intermediate angular keys for wider motion. Verification samples the delivered quaternions and the midpoint of each interpolation span.

Use a self-contained, uncompressed, little-endian 64-bit `.blend` working copy in the Blender 2.80 through 4.5 file format. In Blender 4.5 LTS, save a separate copy with **Compress** cleared, make required linked data local, and pack eligible file-backed resources before registering the copy. Leave the approved original intact. Bubo checks the block inventory for library links before it opens the working copy, then checks the loaded scene for unpacked dependencies. Compressed, linked-library and unsupported-format inputs stop during the preflight.

The master clock rate and exact tick length are explicit. Keys and audio intervals use decimal strings. Imported speech stays on its approved audio clock. In generated and hybrid modes speech owns articulation. Hybrid replaces capture articulation while eligible captured expression can be retimed with explicit anchors. Directed mode needs only authored keys. Captured mode takes an authorized normalized capture track. The `speech-animation`, `capture-retarget`, and `rig-authoring` grants bind the exact applicable input, task, purpose and expiry. The portable package carries only asset IDs, clock, target bindings and portable files. The work files and grant records remain outside it.

The producer and its deterministic fixtures accept existing normalized inputs. `doctor` reports native GNM, Audio2Face, and live availability separately from what the CPU workflow supports. The prepared rig decision uses Bubo's shared independent model review envelope. The host retains full-line creative and actual target-engine review before authorized publication. See the optional [Audio2Face worker](audio2face/README.md) and the [GNM track adapters](providers/gnm/README.md) for dependency-specific setup and qualification.

## Verify a synthetic fixture

```bash
dotnet build src/Bubo.Cli/Bubo.Cli.csproj -c Debug
dotnet run --project src/runtime/model-to-performance/Tests/Performance.Tests.csproj
python tests/test-performance-cli.py --cli src/Bubo.Cli/bin/Debug/net10.0/bubo.dll
python tests/test-performance-cli.py --cli src/Bubo.Cli/bin/Debug/net10.0/bubo.dll --blender ABSOLUTE_BLENDER_4_5
python tests/test-performance-blender.py --blender ABSOLUTE_BLENDER_4_5 --require-blender
```

The native fixture creates a redistributable asymmetric character with a multi-primitive face, a jaw, independent left and right facial targets, and a body clip holding a prop. The protected CLI test uses synthetic review metadata and disables promotion. The direct Blender fixture retains its native evidence under `.bubo/performance-blender-evidence/`.
