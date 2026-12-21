# Audited Blender motion batches

`motion.py` is the fixed Blender 4.5 LTS entrypoint for MODEL_TO_ANIMATION. The runtime copies only the modules listed in `scripts.json`, verifies their exact hashes and launches Blender with factory startup, background mode and auto-execution disabled. This working-copy authoring contract applies to this workflow; it does not authorize arbitrary scripts or change standalone BLENDER policy.

Inputs are an authorized project-local GLB or this asset version's previous native working `.blend`. Raw external `.blend` files are not executable authoring inputs. The GLB must contain its own dependencies. Native stages preserve their source bytes and write a new attempt; they never overwrite a master or install addons/models/providers. Adobe authoring/provider integrations are excluded.

## Operations

| Operation | Actual work |
| --- | --- |
| inspect | Load and measure real mesh, hierarchy, materials, skin and coordinate bounds; record semantic readiness as a human review concern |
| prepare | Preserve the model in a working scene; create a stable motion root, declared part hierarchy, geometry-preserving pivots and real attachment/effect empties |
| rig | Preserve a real skin rig or construct declared bones and explicit skin weights; validate mechanical hierarchy without creating fake bones |
| author | Author bounded transform keys as actual Blender actions/slots; a targeted revision replaces only the selected action |
| retarget | Transfer mapped FK pose deltas from an actual owned/licensed source GLB, with explicit rest-axis correction and translation scaling |
| bake | Sample the selected native transform/pose actions across their full frame ranges and write independent exportable actions |
| export | Save editable source, export actual GLB actions/skins/nodes, inspect the exported clip inventory and write a hashed pending-review package |
| review | Independently import the runtime GLB; sample every complete clip and applicable transition, render local proofs and emit a scrub/playback page plus frame hashes |

Inspect/inventory checks do not establish semantic animatability. Rig points and weights are declared inputs. Automatic heat weighting has no distance-weight or provider fallback. Fused parts, missing required nodes, unweighted vertices, bad clip bindings, static named actions, invalid loops/contacts/root policy and exceeded budgets fail the affected operation.

## Declared authoring data

Recipe clips use `id`, `role`, `loop`, `rootMotion`, `startFrame`, `endFrame`, `channels` and `markers`. A channel has exactly one target (`{"node":"Hull"}` or `{"bone":"spine"}`), a property (`location`, `rotation_quaternion` or `scale`) and `[frame, value]` keyframes. Both clip endpoints are explicit. Numeric vectors are finite; scales stay positive.

All JSON quaternions, including channel values and retarget `rotationOffset`, use **[x,y,z,w]**. The script converts them to Blender's internal [w,x,y,z] order. Object vectors and declared skeleton/pivot positions use Blender metres, Z up, subject front -Y. GLB export maps (x,y,z) to (x,z,-y), yielding runtime Y up and subject front +Z. The package records both conventions; no proof-to-model raw-export rotation is reapplied.

Each declared bone has a unique name, head, tail, optional parent/deform flag and optional `maxAngle`. A skinning method is selected explicitly:

- `automatic-heat`: Blender's native heat-weight operation, followed by bounded influence normalization and real skin validation.
- `declared-groups`: exact `groups` entries with node, deform-bone name and `[vertexIndex, weight]` assignments. Every deforming vertex must receive a valid normalized result.

Rigid/articulated profiles use `rig.mode: preserve` and a declared motion root. Their bone/influence budgets can be zero. Parts specify real nodes, parents and optional world-space pivots. Anchors create actual `anchor.<id>` empty nodes; exported package anchors reference those empties, retaining the parent and local position. Runtime adapters must not apply the position twice.

The versioned `mechanical-assembly` profile admits a separately reviewed schematic export with rigid parts and zero or multiple owned flexible rigs. Initialization requires `--handoff` naming a `bubo-mechanical-assembly-handoff/v1` sidecar. Its exact package, model, design, metadata, provenance and separate technical/independent review files are hash-bound; reviews identify the actual package and model. The required `sourceState` fence binds the current design manifest and sibling parts, assembly and exports state files. Any later source-state write invalidates the old descriptor instead of adopting historical approval. The sidecar copies actual GLB `nodes` and `skins` into `bindings` and declares every physical component and its own rig. Initialization retains immutable handoff/source JSON copies and continues checking the sealed payload's source hashes.

Mechanical recipes require `rig: {"mode":"preserve","rootNode":"<existing root>"}`, empty `parts`/`anchors`, and in-place clips. Preparation preserves the approved nodes, parents and pivots. Each flexible mesh must keep exactly one owned armature and valid per-owner weights; bone names from unrelated rigs cannot satisfy its weights. Bone channels explicitly name both owners, for example `{"target":{"rig":"bubo.rig.000001","bone":"bubo.bone.000001.000002"},"property":"location","keyframes":[...]}`. Mechanical rig construction and FK retargeting are unavailable. Rigid/articulated still reject armatures, and skinned still requires one armature.

Mixed identity includes immutable component geometry, rest hierarchy, each armature's bone rest matrices, weight assignments and owners. Actual portable export and independent re-import retain stable component/joint names and rest transforms. Export preserves the source handoff and complete mechanical metadata beside the authored clip bindings. Source diagnostic clips establish readiness only: they are not imported as approved production clips, and source design/model acceptance grants no motion or runtime acceptance.

Mechanical checks use the exact approved design `numerics`, which must also match metadata and the sealed package. Local and world corner distances, rest translations and bind-space corner distances use the absolute linear tolerance; object origins never enlarge it. Rotation uses the declared angular tolerance with normalized unit quaternions. Scale has a separate dimensionless 1e-6 guard for float32 representation, while actual world and bind-space corner checks independently limit its geometric effect to the approved linear tolerance. Weights and material values must be preserved exactly. Bounded triangle correspondence preserves oriented winding while allowing cyclic index rotations and within-tolerance coordinate reordering. A round trip that cannot retain the approved precision fails explicitly; the workflow never widens geometric tolerances to fit Blender or GLB precision.

The pinned exporter world-bakes skinned mesh coordinates. Mechanical export retains `asset.raw.glb` as intermediate evidence and uses exact actual vertex correspondence to restore measured component-local vertices, rest frames and inverse binds in the canonical `asset.glb`. It then compares the result against the immutable source. This normalizer uses measured working geometry, never approved-plan coordinates as replacement geometry. Mechanical animation size optimization is disabled so small authored motions retain their channels; missing requested bindings and motion flattened to static channels fail verification/review. Existing profile exporter settings remain unchanged.

Mechanical execution requires the source package's exact Blender executable and complete bundled glTF SDK inventory. Native admission checks every expected file and rejects additions, missing files, byte/hash changes and links within finite 4096-file/128 MiB limits before and after execution. The fixed worker repeats the guard before importing SDK code and after work, and checks loaded module origins. A fixed SDK hook creates all clips without applying the first animation key as the canonical bind rest; playback starts only through explicit clip selection. Changed SDK bytes invalidate the current handoff instead of refreshing expected hashes automatically.

## Retargeting and targeted revisions

Mapping JSON uses schemaVersion1, provider `owned` or `licensed-library`, explicit authorized rights/license, positive rootTranslationScale, `bones` pairs and complete `clips` mapping. A bone pair has source/target names, optional normalized xyzw `rotationOffset` and optional non-root translationScale. A clip mapping has target id and exact sourceClip name. Target deform bones and root must be covered. This is explicit FK transfer, with no automatic foot IK, semantic skeleton fitting or implicit vendor preset.

The source clip is resampled to the declared target range. Foot/hand contacts, proportions, equipment and source likeness still require review. Supplied input rights do not follow from model or code licenses.

An author job's optional `revisionClip` loads the previous actual motion working copy and replaces only that action. Unaffected imported/retargeted actions and keyframes remain intact. The runtime supplies a merged recipe and preserves ancestry/approvals. `motionSha256` hashes canonical sampled actual local node/bone poses plus timing/root/event semantics, rather than merely hashing clip names or declared recipe text.

## Checks and evidence limits

Loop seams compare endpoint transforms, including quaternion orientation. In-place clips may not move the authoritative root. Clip samples measure declared joint limits. Optional contacts have target, start/end seconds, maxTravel and optional groundZ/maxPenetration/referenceVelocity; reference velocity permits explicit in-place contact compensation. A contact marker alone is not a foot-lock verdict.

The exported rig declares the actual rootBone/rootNode selector. Extracted displacement is reported in runtime coordinates; an engine adapter must reject unsupported competing animated ancestors or root rotations instead of applying movement twice. Extraction does not authorize a visual controller to decide collision or travel outcomes.

Review contains every sampled start/end and intermediate time across the entire declared duration and applicable transition blends. One shared camera fit covers the motion set. Transition previews interpolate declared local poses; actual engine transition/interruption/collision acceptance remains separate. Workbench previews assess geometry/deformation and do not certify final PBR rendering. Human, independent and runtime acceptance remain pending.

Compact ordinal frame folders keep clip and transition namespaces disjoint, including a valid clip named `transition-0`, and reduce Windows path length. Report packet keys retain explicit clip/transition identity and camera labels. Rendering refuses an existing image rather than overwriting evidence; every retained image path/hash is unique.

The native fixture helper under `tests/fixtures/model-animation/create_assets.py` creates original controlled humanoid, articulated-car and rigid-ship geometry plus fitted recipes. `tests/test-model-animation-blender.py` executes actual Blender production/retarget/revision/reimport/render paths and adverse cases. These engineering fixtures are not production art or authenticated human review.

Baking preserves quaternion hemisphere continuity independently for each object and pose bone within each clip. Matrix decomposition may return antipodal quaternion representations of the same keyed pose; matching each new sample to the preceding quaternion prevents LINEAR component curves from taking an unintended subframe rotation. This changes no sampled transforms, root policy, recipe, frame count or review tolerance.

## Mixed morph and transform recipes

Use [motion recipe v2](../recipe-v2.schema.json) with a preserved rigid, articulated or skinned rig. The recipe selects an existing mesh object, its Blender `Key` datablock, a relative shape target and its calibrated weight range. A channel can appear in a face-only clip or alongside object and bone transforms.

```json
{
  "target": {"node": "Face", "key": "FaceKeys", "shapeKey": "WinkLeft"},
  "property": "shapeKeyWeight",
  "neutral": 0.125,
  "minimum": 0,
  "maximum": 1,
  "interpolation": "LINEAR",
  "keyframes": [[0, 0.125], [6, 0.8], [12, 0.125]]
}
```

Use exact Blender datablock names from the prepared source. A GLB import can assign a Blender `Key` name. Revisions preserve other clips. The author and baker keep Key and Object action slots distinct, and the exporter preserves the editable authored frame range while starting each portable clip at zero. [Motion package v2](../motion-package-v2.schema.json) binds the exact GLB mesh, primitives and shape index. The weight check covers every delivered key and excludes animation of unowned targets. A fresh Blender import measures keyed weights and intermediate samples on the resolved mesh and uses those weights in complete playback and transition previews.

The v2 profile uses relative keys that refer to the mesh basis, linear scalar curves and integer authored frames. It requires an unshared `Key` datablock, a self-contained GLB within the 128 MiB shared reader budget and authored channels. FK retarget and mechanical assembly remain on their existing profiles. The legacy action composer accepts transform-only v1 packages. Version 1 transform fingerprints retain their existing format.

Run `python tests/test-motion-morph.py` for CPU contract checks. Pass `--blender ABSOLUTE_BLENDER_4_5` for native authoring, revision, bake, GLB and fresh import. Add `--cli PATH_TO_BUBO_DLL` to repeat production through the protected CLI with fixture-only rig approval.
