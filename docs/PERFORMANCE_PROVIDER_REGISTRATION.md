# Register an existing performance provider

Use registration to verify the declared file inventory for Audio2Face regression, GNM Head or GNM Prediction. Bubo hashes the files in a declared local tool store and verifies the registered executable and model entries. The receipt identifies the selected target. Running that target requires compatible hardware and a separately authorized source and operation. Downloads, installation, GPU smoke tests and production qualification are separate work.

Run `python tests/test-performance-native-integration.py --help` for the opt-in verification of one registered speech, poses or capture case in a disposable project. Supply the exact published apphost and build receipt, its expected revision and catalogue, the matching API 2 request and protected context, and the fixture's independent expectations. The harness reads the actual native track and attempt receipt. A later invocation can bind the retained result to the exact baked package, independent visible observations and measured speech timing. Its CPU-only `--self-test` validates the evidence checks. Native execution and exact package evidence each have their own status. Model quality and game-asset approval still use the project's separate review.

`doctor` and a `setup` request without a selection report prerequisites. A `setup` request with a `registration` field or a `provision` request without `--execute` checks the existing files and authorization without writing a receipt. `provision --execute` also requires `permissions.provisioning: true` in the protected host context. Only the host supplies this context.

```bash
bubo model-to-performance setup --api-version 2 --root "$project" \
  --host-context "$context" --request "$setup_request"
bubo model-to-performance provision --api-version 2 --root "$project" \
  --host-context "$context" --request "$registration_request" --execute
```

The protected `bubo-performance-request/v1` packet has `requestId`, the selected `operation` and `registration`. Supply `registration.backend`, `registration.installation` and `registration.terms`. The two references carry exact project-relative `path` and SHA-256 and must be bound as `input` and `rights` in the full-art LOCAL context with explicit shared media state. The host separately registers the executable under a declared tool root. The terms must match the active task, selected installation, model, purpose and unexpired acceptance. GNM also binds the canonical shared media root and the exact backend. See the [Audio2Face installation contract](../resources/model-to-performance/audio2face/README.md) and [GNM installation contract](../resources/model-to-performance/providers/gnm/README.md).

For `audio2face-3d-regression`, supply `registration.notices` with the exact inventoried `<toolRoot>/notices/sdk-license.txt` and `<toolRoot>/notices/model-license.txt` in either order. Store the SDK and selected model license text as UTF-8 and leave other dependency notices in the installation inventory. The accepted terms bind the installation identity, including both notices and the selected model and SDK revision. The `gnm-head` and `gnm-prediction` inventories carry their own notices, so omit `registration.notices` for GNM. Keep the tool store disjoint from the task state, staging and media roots. Running an admitted provider rechecks the current inventory and its own source-specific authorization.

An executed registration writes `provider-registrations/<backend>/<request-sha256>/receipt.json` beneath the protected task state. Its `bubo-performance-provider-registration/v1` fields bind the request, runtime and host context, exact installation and terms, notice inventory, target and model. An existing receipt is immutable. `closedBytesVerified: true` records what the check established. `smokeTested` and `qualified` remain `false`. A historical receipt grants no permission to launch a worker, accept a license or promote an asset.
