"""Exercise protected CPU dispatch and optional native Blender using synthetic fixtures."""

import argparse
from contextlib import nullcontext
from datetime import datetime, timedelta, timezone
from functools import partial
import hashlib
import json
import os
from pathlib import Path
import runpy
import struct
import subprocess
import sys
import tempfile
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--cli", type=Path, default=ROOT / "artifacts/bubo/bubo.dll")
    parser.add_argument("--blender", type=Path, help="Run the protected synthetic fixture on an exact Blender 4.5 LTS executable.")
    parser.add_argument("--contact-handoff-only", action="store_true", help="Run the real Blender contact timing qualification fixture alone.")
    parser.add_argument("--retain-contact-evidence", action="store_true", help="Retain the private synthetic handoff artifacts under .bubo/performance-cli.")
    parser.add_argument("--validate-schema", action="store_true", help="Validate residual recipes with installed jsonschema.")
    options = parser.parse_args()
    if options.contact_handoff_only and not options.blender:
        parser.error("--contact-handoff-only requires --blender.")
    if options.retain_contact_evidence and not options.contact_handoff_only:
        parser.error("--retain-contact-evidence requires --contact-handoff-only.")
    validator = None
    if options.validate_schema:
        from jsonschema import Draft202012Validator

        schema = json.loads((ROOT / "resources/model-to-performance/schemas/contracts.schema.json").read_bytes())
        Draft202012Validator.check_schema(schema)
        validator = Draft202012Validator(schema)
    cli = options.cli.resolve()
    command = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    assert cli.is_file(), "Build the CLI explicitly first."

    def run(*args, expected=None, environment=None):
        proc = subprocess.run([*command, *args], cwd=ROOT, capture_output=True, text=True,
                              encoding="utf-8", timeout=150, env=environment)
        value = json.loads(proc.stdout)
        if expected:
            assert proc.returncode != 0 and value["status"] == "failed" and expected in value["error"], value
        else:
            assert proc.returncode == 0, proc.stderr
        return value

    help_result = subprocess.run([*command, "model-to-performance", "--help"], cwd=ROOT,
                                 capture_output=True, text=True, encoding="utf-8", timeout=45)
    assert help_result.returncode == 0 and "compose" in help_result.stdout
    capability = run("capabilities", "--api-version", "2")
    assert "model-to-performance" in capability["workflows"]
    assert capability["apiVersions"] == [2] and "media" in capability["workflows"]
    assert {backend["id"] for backend in capability["performance"]["backends"]} == {
        "audio2face-3d-regression", "audio2face-3d-diffusion", "gnm-head", "gnm-prediction"}
    assert not any(backend[key] for backend in capability["performance"]["backends"] for key in ("qualified", "installed", "verified", "smokeTested"))
    assert {"compose", "speech", "poses", "capture", "contact-timing", "prepare-rig-copy"} <= set(capability["performance"]["operations"])
    versions = capability["performance"]["schemaVersions"]
    assert versions["contactTiming"] == "bubo-performance-contact-timing/v1"
    assert set(capability["performance"]["contactProbeKinds"]) == {"lip-contact", "lip-tooth-contact", "tooth-clearance", "deformation"}
    assert versions["rigPreparation"] == "bubo-performance-rig-preparation/v1"
    assert versions["recipe"] == "bubo-performance-recipe/v1"
    assert versions["recipeExpressionResidual"] == "bubo-performance-recipe/v2"
    assert versions["expressionResidual"] == "bubo-performance-expression-residual/v1"
    assert run("capabilities", "--api-version", "1", expected="Explicit --api-version 2")["apiVersion"] == 2

    parent = ROOT / ".bubo/performance-cli"
    parent.mkdir(exist_ok=True, parents=True)
    directory = (nullcontext(tempfile.mkdtemp(dir=parent, prefix="retained-contact-")) if options.retain_contact_evidence
                 else tempfile.TemporaryDirectory(dir=parent, prefix="cpu-"))
    with directory as temp:
        project = Path(temp).resolve()
        if options.retain_contact_evidence:
            print(f"Private synthetic contact evidence {project}", flush=True)
        version = ".hephaera/.cache/tasks/fixture/model-to-performance/actor/take"
        references = {}

        def save(path, value):
            file = project / path
            file.parent.mkdir(exist_ok=True, parents=True)
            file.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            return ref(path)

        def ref(path):
            return {"path": path, "sha256": hashlib.sha256((project / path).read_bytes()).hexdigest()}

        def admit(identity, kind="input"):
            references[identity["path"]] = dict(identity, kind=kind)
            return identity

        clock = {"rate": 24000, "length": "24000"}
        rig = admit(save("inputs/rig.json", {
            "schemaVersion": "bubo-face-rig/v1", "rigFingerprint": "c" * 64,
            "channels": [{"id": "lid-left", "region": "upper-face", "neutral": 0.15, "minimum": 0, "maximum": 1,
                          "target": {"kind": "shapeKeyWeight", "object": "Face", "name": "Wink_L"}}]}))
        track = admit(save("inputs/track.json", {
            "schemaVersion": "bubo-face-track/v1", "kind": "authored", "clock": clock,
            "channels": [{"id": "lid-left", "neutral": 0, "keys": [
                {"tick": "6000", "value": 0}, {"tick": "6001", "value": 0.65}, {"tick": "10000", "value": 0}]}]}))
        recipe_value = {"schemaVersion": "bubo-performance-recipe/v1", "mode": "directed",
                        "clock": clock, "frameRate": {"numerator": 60, "denominator": 1},
                        "rig": rig, "sources": [{"track": track}]}
        recipe = admit(save("inputs/recipe.json", recipe_value))
        policy = admit(save("inputs/style.json", {"fixture": True}), "policy")
        context = {
            "schemaVersion": "bubo-host-context/v1", "projectRoot": str(project), "task": "fixture",
            "roots": {"state": version, "staging": "stage", "tools": [], "inputs": ["inputs"], "outputs": []},
            "policy": {"pipeline": "BLENDER", "styleSha256": policy["sha256"],
                       "engine": {"effectiveEngine": "THREEJS", "selectionSource": "default",
                                  "contractSha256": None, "definitionSha256": "a" * 64, "registrySha256": "b" * 64},
                       "libraries": []},
            "tools": [], "budgets": {"timeoutSeconds": 30, "maxLogBytes": 1048576},
            "permissions": {"promotion": False, "provisioning": False},
        }

        def invoke(operation, *, expected=None, extra=(), raw=None, private_media=(), native_exclusions=(),
                   return_dispatch=False, **kwargs):
            identity = save("inputs/request.json", dict(schemaVersion="bubo-performance-request/v1",
                                                        operation=operation, requestId="fixture-" + operation, **kwargs))
            if raw is not None:
                (project / identity["path"]).write_text(raw, encoding="utf-8")
                identity = ref(identity["path"])
            admit(identity)
            host = save("context.json", dict(context, references=list(references.values())))
            dispatch = guard = None
            if private_media or native_exclusions:
                qualifier = runpy.run_path(str(ROOT / "tests/test-performance-native-integration.py"))
                guard = qualifier["private_media_guard"](project, private_media or native_exclusions)
                if private_media:
                    dispatch = qualifier["prepare_secondary_dispatch"](project, operation, identity["path"], host["path"], guard)
            result = run("model-to-performance", operation, "--api-version", "2", "--root", str(project),
                         "--host-context", host["path"], "--request", identity["path"], *extra, expected=expected,
                         environment=guard.child_environment() if guard is not None else None)
            if not expected:
                assert result["operation"] == operation and result["workflow"] == "model-to-performance"
                assert result["hostContextSha256"] == host["sha256"] and result["requestSha256"] == identity["sha256"]
                assert result["requestId"] == "fixture-" + operation
                if return_dispatch:
                    assert dispatch is not None, "A qualification handoff must bind the protected dispatch."
                    return result["data"], dispatch, guard
                return result["data"]
            return result

        if options.contact_handoff_only:
            qualified_contact_handoff(project, context, references, "contact-inputs", version + "-contact",
                                      options.blender.resolve(), ref, admit, save, invoke)
            return
        assert invoke("setup")["provisioning"] is False
        assert capability["performance"]["providerRegistration"]["mode"] == "verify-existing-local"
        bundle_capability = capability["performance"]["providerBundleProvision"]
        assert versions["providerBundle"] == "bubo-performance-provider-bundle/v1"
        assert bundle_capability["mode"] == "materialize-local-bundle" and bundle_capability["operation"] == "provision"
        assert not bundle_capability["canDownload"] and not bundle_capability["permitsInference"]
        if bundle_capability["canInstall"]:
            provider_bundle_fixture(project, context, references, policy, admit, save, ref, invoke, validator)
        invoke("provision", expected="operation-inapplicable fields")
        invoke("provision", extra=("--execute",), expected="operation-inapplicable fields")
        invoke("setup", extra=("--execute",), expected="Unknown or inapplicable option")
        invoke("setup", extra=("--blender", "unregistered"), expected="Unknown or inapplicable option")
        invoke("setup", raw='{"schemaVersion":"bubo-performance-request/v1","operation":"setup","operation":"setup","requestId":"fixture-setup"}',
               expected="Duplicate performance JSON property")
        no_local = {"wav": track, "authorization": track, "installation": track, "terms": track,
                    "map": track, "clock": clock, "playableStart": "0", "playableEnd": "24000"}
        invoke("speech", speech=no_local, expected="explicit full-art LOCAL media policy")
        invoke("stream", stream={"optIn": True, "profile": "audio2face-3d-regression", "open": track,
                                 "endpoint": "bubo-performance-policy-first"}, expected="explicit full-art LOCAL media policy")
        invoke("setup", speech=no_local, expected="operation-inapplicable fields")
        gnm = {"backend": "gnm-head", "source": track, "installation": track, "authorization": track, "terms": track}
        invoke("poses", gnm=gnm, expected="full-art LOCAL media policy")
        invoke("capture", gnm=gnm, expected="full-art LOCAL media policy")
        invoke("poses", expected="operation-inapplicable fields")
        invoke("poses", gnm=gnm, speech=no_local, expected="operation-inapplicable fields")
        invoke("setup", gnm=gnm, expected="operation-inapplicable fields")
        invoke("setup", gnm=None, expected="no explicitly null fields")
        invoke("prepare-rig-copy", expected="operation-inapplicable fields")
        invoke("setup", rigPreparation=recipe, expected="operation-inapplicable fields")
        invoke("setup", stream=None, expected="no explicitly null fields")
        invoke("capture", gnm=gnm, extra=("--execute",), expected="Unknown or inapplicable option")
        gnm_producer_admission(project, context, policy, clock, admit, save, invoke)
        invoke("init", recipe=recipe, output=version.replace("/fixture/", "/another/"), expected="actual task")
        assert not (project / version).exists()
        init = invoke("init", recipe=recipe, output=version)
        manifest = admit(init["manifest"])
        invoke("init", recipe=recipe, output=version, expected="immutable performance version already exists")
        assert invoke("status", manifest=manifest)["stage"] == "initialized"
        assert invoke("validate", manifest=manifest)["valid"]
        assert invoke("inspect", manifest=manifest)["declaredCoverage"] == {"upper-face": ["lid-left"]}
        composed = invoke("compose", manifest=manifest)
        assert invoke("compose", manifest=manifest) == composed
        assert ref(manifest["path"]) == manifest and ref(composed["curves"]["path"]) == composed["curves"]
        # Exact directed curve identities measured on Bubo 896dcaf using each serializer line ending.
        v1_digest = {"\r\n": "5b9405592a91d2aee324f60b6da831b07c027111ef990fbd277778e8d93b5fc4",
                     "\n": "2fa9555a7930fcbc55e9734d3aea07c83c20bd6b9deef085656836ba9fa3cf29"}
        assert composed["curves"]["sha256"] == v1_digest[os.linesep]
        curves_file = project / composed["curves"]["path"]
        curves = json.loads(curves_file.read_bytes())
        assert curves["schemaVersion"] == "bubo-performance-curves/v1"
        assert any(key["tick"] == "6001" and key["value"] == 0.8 for key in curves["channels"][0]["keys"])
        assert curves["channels"][0]["keys"][-1] == {"tick": "24000", "value": 0.15}
        assert invoke("validate", manifest=manifest) == composed
        probes = admit(save("inputs/contact-probes.json", {}))
        invoke("calibrate", manifest=manifest, expected="missing or operation-inapplicable fields")
        invoke("status", manifest=manifest, calibration=probes, expected="operation-inapplicable fields")
        invoke("contact-qa", manifest=manifest, expected="missing or operation-inapplicable fields")
        invoke("contact-qa", manifest=manifest, contactProbes=probes, expected="missing or operation-inapplicable fields")
        invoke("contact-qa", manifest=manifest, contactProbes=probes, bakeReceipt=probes, expected="exact original bake receipt")
        invoke("status", manifest=manifest, contactProbes=probes, expected="operation-inapplicable fields")
        timing = {"report": probes, "probes": probes, "annotations": probes}
        invoke("contact-timing", manifest=manifest, contactTiming=timing, expected="operation-inapplicable fields")
        invoke("contact-timing", manifest=manifest, bakeReceipt=probes, expected="operation-inapplicable fields")
        invoke("status", manifest=manifest, contactTiming=timing, expected="operation-inapplicable fields")
        initial_curves = curves_file.read_bytes()
        curves_file.write_bytes(initial_curves + b"\n")
        invoke("validate", manifest=manifest, expected="saved performance composition differs")
        curves_file.write_bytes(initial_curves)
        unexpected = curves_file.parent / "unexpected.json"
        unexpected.write_text("{}")
        invoke("validate", manifest=manifest, expected="Unexpected composition directory inventory")
        unexpected.unlink()
        context["policy"]["engine"]["effectiveEngine"] = "BABYLONJS"
        invoke("status", manifest=manifest, expected="host policy or build changed")
        context["policy"]["engine"]["effectiveEngine"] = "THREEJS"
        context["roots"]["state"] = version.rsplit("/", 1)[0]
        altered = dict(recipe, sha256="0" * 64)
        invoke("init", recipe=altered, output=version + "-2", expected="Performance reference digest changed")
        assert not (project / (version + "-2")).exists()
        successor = invoke("init", recipe=recipe, output=version + "-2", parentManifest=manifest)
        assert successor["manifest"] != manifest and ref(manifest["path"]) == manifest
        long_clock = {"rate": 24000, "length": str(24000 * 601)}
        original_track = json.loads((project / track["path"]).read_bytes())
        long_track = admit(save("inputs/long-track.json", {**original_track, "clock": long_clock}))
        long_recipe = admit(save("inputs/long-recipe.json", {**recipe_value, "clock": long_clock, "sources": [{"track": long_track}]}))
        long_manifest = admit(invoke("init", recipe=long_recipe, output=version + "-long")["manifest"])
        invoke("bake", manifest=long_manifest, source=track, blender=str(cli), authorization=track,
               rigReview=track, expected="Blender performance profile permits at most 600 seconds")
        assert not (project / "stage").exists(), "An oversized CPU-only recipe must not start a Blender attempt."
        print("PASS: protected performance CLI, immutable directed composition, and revision identity.")
        timed_viseme_fixture(project, clock, version + "-visemes", admit, save, ref, invoke, validator)
        residual_fixture(project, version + "-residual", "c" * 64, admit, save, invoke, validator=validator)
        expanded_morph_preflight(project, version + "-expanded", cli, admit, save, invoke)

        if options.blender is not None:
            native_fixture(options.blender.resolve(), project, context, references, admit, save, ref, invoke)
        else:
            print("NOT RUN: protected Blender 4.5 production path requires --blender with an exact local executable.")


def timed_viseme_fixture(project, clock, output, admit, save, ref, invoke, validator):
    rig = admit(save("inputs/viseme-rig.json", {
        "schemaVersion": "bubo-face-rig/v1", "rigFingerprint": "c" * 64,
        "channels": [{"id": "lip-seal", "region": "articulation", "neutral": 0, "minimum": 0, "maximum": 1,
                      "target": {"kind": "shapeKeyWeight", "object": "Face", "name": "LipSeal"}}]}))
    source = {"schemaVersion": "bubo-performance-timed-visemes/v1", "clock": clock,
              "neutral": {"lip-seal": 0}, "visemes": {"rest": {}, "closed": {"lip-seal": 1}},
              "cues": [{"sample": "6000", "viseme": "rest"}, {"sample": "6001", "viseme": "closed"},
                       {"sample": "6002", "viseme": "rest"}]}
    if validator is not None:
        validator.validate(source)
    tool = ROOT / "resources/model-to-performance/authoring/timed_visemes.py"
    result = subprocess.run([sys.executable, "-I", "-B", str(tool)], input=json.dumps(source).encode(),
                            capture_output=True, timeout=15, check=True)
    path = "inputs/viseme-speech.json"
    (project / path).write_bytes(result.stdout)
    speech = admit(ref(path))
    # Test-only scope for synthetic controls. Real recorded speech is checked in the receiving host.
    grant = admit(save("inputs/viseme-grant.json", {
        "schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture",
        "purpose": "model-to-performance", "scope": "speech-animation", "source": speech,
        "authorized": True, "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()}), "rights")
    recipe = admit(save("inputs/viseme-recipe.json", {
        "schemaVersion": "bubo-performance-recipe/v1", "mode": "generated", "rig": rig, "clock": clock,
        "frameRate": {"numerator": 60, "denominator": 1}, "sources": [{"track": speech, "authorization": grant}]}))
    manifest = admit(invoke("init", recipe=recipe, output=output)["manifest"])
    composed = invoke("compose", manifest=manifest)
    track = json.loads((project / composed["curves"]["path"]).read_bytes())["channels"][0]
    assert track["id"] == "lip-seal" and {"tick": "6001", "value": 1} in track["keys"], track
    assert track["keys"][-1] == {"tick": clock["length"], "value": 0}, track
    print("PASS: synthetic timed-viseme fixture enters protected composition and retains a subframe closure.")


def gnm_producer_admission(project, context, policy, clock, admit, save, invoke):
    original_context = dict(context)
    shared = ".hephaera/.cache/local-media/shared-state"
    state = ".hephaera/.cache/tasks/fixture/performance-inference"
    prefix = "inputs/gnm"
    head = save(prefix + "/head.npz", {"fixture": "head"})
    mapper = save(prefix + "/model.tflite", {"fixture": "one mapper"})
    other_mapper = save(prefix + "/alternative.tflite", {"fixture": "compatible mapper"})
    decoder = save(prefix + "/decoder.npz", {"fixture": "decoder"})
    output_names = ["eyes_closed_l", *[f"fixture_{index}" for index in range(67)]]
    layout = {"gnm_shape_version": "V4_0", "gnm_shape_variant": "HEAD", "input_dimension": 383, "output_dimension": 68,
              "input_expression_names": [f"input_{index}" for index in range(383)], "output_expression_names": output_names}
    metadata = save(prefix + "/metadata.json", layout)
    install = {"schemaVersion": "bubo-gnm-installation/v1", "sourceRevision": "c665e65c75c016c48e118fa160d2d3db5fcf3de4",
               "target": "win-x64", "backend": "gnm-head", "modelId": "fixture", "pythonVersion": "3.12.1",
               "toolRoot": prefix, "python": head, "sitePackages": prefix + "/site", "notices": metadata,
               "models": {"headBasis": head, "mapper": mapper, "decoder": decoder},
               "files": [head, decoder, mapper, metadata, other_mapper]}
    original = admit(save(prefix + "/installation.json", install))
    replacement = admit(save(prefix + "/replacement.json", {**install, "models": {**install["models"], "mapper": other_mapper}}))
    expires = (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()
    terms = admit(save(prefix + "/terms.json", {"schemaVersion": "bubo-gnm-terms/v1", "task": "fixture",
                  "purpose": "local-gnm-inference", "backend": "gnm-head", "modelId": "fixture", "installation": original,
                  "sharedState": shared, "expiresAt": expires, "authorized": True, "maximumAttempts": 1}), "rights")

    def selection(provider):
        source = admit(save(prefix + "/source.json", {"schemaVersion": "bubo-gnm-source/v1", "clock": clock,
                            "bindings": [{"providerName": provider, "semanticId": "lid-left", "neutral": 0}],
                            "pose": {"label": "WINK_LEFT", "seed": "1",
                                     "cue": [{"tick": "0", "value": 0}, {"tick": clock["length"], "value": 1}]}}))
        authorization = admit(save(prefix + "/authorization.json", {"schemaVersion": "bubo-gnm-source-authorization/v1",
                              "task": "fixture", "purpose": "model-to-performance", "scope": "gnm-pose",
                              "source": source, "expiresAt": expires, "authorized": True}), "rights")
        return {"backend": "gnm-head", "source": source, "authorization": authorization, "installation": original, "terms": terms}

    context.update(roots={**context["roots"], "state": state, "mediaState": shared},
                   policy={**context["policy"], "pipeline": "LOCAL", "media": policy},
                   budgets={**context["budgets"], "maxPrivateBytes": 268435456})
    try:
        invoke("setup", registration={"backend": "gnm-head", "installation": original, "terms": terms, "notices": None},
               expected="must omit the request notices field")
        selected = selection("eyes_closed_l")
        invoke("poses", gnm={**selected, "installation": replacement}, expected="terms must bind the exact installation")
        invoke("poses", gnm=selection("unknown_face_control"), expected="exact controls from the authorized OpenXR mapper")
        save(metadata["path"], {**layout, "output_expression_names": output_names[::-1]})
        invoke("poses", gnm=selection("eyes_closed_l"), expected="reference digest changed")
        assert not (project / state / "gnm").exists(), "Rejected producer substitutions must never start a native attempt."
        print("PASS: protected GNM CLI rejects explicit null registration notices and mapper or channel-order substitutions.")
    finally:
        context.update(original_context)



def provider_bundle_fixture(project, context, references, policy, admit, save, ref, invoke, validator):
    original_context, original_refs = context.copy(), references.copy()
    source = "bundle-payload"
    store = ".hephaera/.cache/tools/model-to-performance"
    destination = store + "/gnm-head/win-x64/v1-fixture"
    notice, payload = b"Synthetic fixture notice.\n", b"Test-only payload, never loaded or executed."
    files = [
        {"path": "notices/fixture.txt", "sha256": hashlib.sha256(notice).hexdigest(), "bytes": len(notice)},
        {"path": "bin/fixture", "sha256": hashlib.sha256(payload).hexdigest(), "bytes": len(payload), "executable": True},
    ]
    manifest = {"schemaVersion": "bubo-performance-provider-bundle/v1", "backend": "gnm-head", "target": "win-x64",
                "version": "v1-fixture", "sourceRevision": "c665e65c75c016c48e118fa160d2d3db5fcf3de4",
                "modelRevision": "synthetic-fixture", "modelId": "fixture", "sourceRoot": source,
                "environment": {"abi": "test only", "toolchain": "fixture", "dependencies": [{"id": "fixture", "version": "1"}],
                                "buildSettings": ["inert metadata"], "cacheLayout": "offline-fixture"},
                "notices": [files[0]["path"]], "files": files}
    bundle = admit(save("inputs/provider-bundle.json", manifest))
    expiry = (datetime.now(timezone.utc) + timedelta(hours=1)).isoformat()
    terms_document = {"schemaVersion": "bubo-performance-provider-bundle-terms/v1", "task": "fixture",
                      "bundle": bundle, "notices": [{"path": files[0]["path"], "sha256": files[0]["sha256"]}],
                      "accepted": True, "expiresAt": expiry}
    terms = admit(save("inputs/provider-bundle-terms.json", terms_document), "rights")
    evidence = admit(save("inputs/provider-bundle-evidence.json", {"fixture": "no vendor terms or asset"}), "rights")
    authorized = {"schemaVersion": "bubo-performance-provider-bundle-authorization/v1", "task": "fixture",
                  "purpose": "materialize-local-bundle", "bundle": bundle, "terms": terms, "destination": destination,
                  "authorized": True, "expiresAt": expiry, "evidence": evidence}
    authorization = admit(save("inputs/provider-bundle-authority.json", authorized), "rights")
    selected = {"bundle": bundle, "authorization": authorization}
    if validator:
        for document in (manifest, terms_document, authorized,
                         {"schemaVersion": "bubo-performance-request/v1", "requestId": "fixture",
                          "operation": "provision", "bundleProvision": selected}):
            validator.validate(document)
    roots = {**context["roots"], "mediaState": ".hephaera/.cache/local-media/shared-state", "tools": [store]}
    context.update(roots=roots, policy={**context["policy"], "pipeline": "LOCAL", "media": policy})
    try:
        plan = invoke("setup", bundleProvision={"bundle": bundle})
        assert plan["stage"] == "bundle-plan" and plan["mode"] == "materialize-local-bundle"
        assert plan["plan"]["fileCount"] == 2 and plan["plan"]["installBytes"] == len(notice) + len(payload)
        assert plan["plan"]["downloadBytes"] == 0 and plan["plan"]["toolRoot"] == destination + "/payload"
        assert not (project / source).exists() and not (project / store).exists()
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="protected setup authority")
        invoke("setup", bundleProvision=selected, registration={"backend": "gnm-head", "installation": bundle, "terms": terms},
               expected="operation-inapplicable fields")
        context["permissions"] = {**context["permissions"], "provisioning": True}
        context["roots"] = {**roots, "inputs": [*roots["inputs"], source]}
        denied = admit(save("inputs/provider-bundle-denied.json", {**authorized, "authorized": False}), "rights")
        invoke("provision", bundleProvision={**selected, "authorization": denied}, extra=("--execute",),
               expected="must be current")
        empty_path = "inputs/provider-bundle-empty-evidence.txt"
        (project / empty_path).write_bytes(b"")
        empty = admit(ref(empty_path), "rights")
        empty_grant = admit(save("inputs/provider-bundle-empty-authority.json", {**authorized, "evidence": empty}), "rights")
        invoke("provision", bundleProvision={**selected, "authorization": empty_grant}, extra=("--execute",),
               expected="outside its verified byte bounds")
        context["roots"] = {**roots, "outputs": [source]}
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="input-only root")
        context["roots"] = {**roots, "inputs": [*roots["inputs"], source]}
        for item, content in zip(files, (notice, b"changed payload")):
            file = project / source / item["path"]
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(content)
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="exact inventory")
        assert not (project / destination).exists()
        (project / source / files[1]["path"]).write_bytes(payload)
        (project / destination).mkdir()
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="without a matching installation receipt")
        assert not list((project / destination).iterdir())
        (project / destination).rmdir()
        done = invoke("provision", bundleProvision=selected, extra=("--execute",))
        assert done["stage"] == "installation-materialized" and done["plan"] == plan["plan"]
        assert done["receipt"] == ref(destination + "/receipt.json")
        contents = json.loads((project / done["receipt"]["path"]).read_bytes())
        assert contents["plan"] == done["plan"] and contents["authorization"] == authorization and contents["terms"] == terms
        assert contents["materialized"] is True and not any(contents[key] for key in ("registered", "smokeTested", "qualified"))
        assert {part.name for part in (project / destination).iterdir()} == {"receipt.json", "payload"}
        for item in files:
            assert ref(destination + "/payload/" + item["path"])["sha256"] == item["sha256"]
        if os.name != "nt":
            assert (project / destination / "payload/bin/fixture").stat().st_mode & 0o777 == 0o700
        assert invoke("provision", bundleProvision=selected, extra=("--execute",)) == done
        receipt_file = project / done["receipt"]["path"]
        original = receipt_file.read_bytes()
        receipt_file.write_bytes(original + b" ")
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="different installation receipt")
        receipt_file.write_bytes(original)
        extra = project / destination / "unexpected.txt"
        extra.write_bytes(b"not part of the installed version")
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="unexpected version-directory inventory")
        extra.unlink()
        (project / destination / "payload/bin/fixture").write_bytes(b"mutated installed bytes")
        invoke("provision", bundleProvision=selected, extra=("--execute",), expected="exact inventory")
        assert (project / source / files[1]["path"]).read_bytes() == payload
        print("PASS: protected provider bundle plan, authority, digest verification, atomic version and exact replay.")
    finally:
        context.clear()
        context.update(original_context)
        references.clear()
        references.update(original_refs)


def residual_fixture(project, output, fingerprint, admit, save, invoke, *, source=None, blender=None, rig_grant=None, validator=None):
    prefix = "inputs/residual" if blender is None else "native-inputs/residual"
    clock = {"rate": 24000, "length": "24000"}

    def channel(identity, points):
        return {"id": identity, "neutral": 0, "keys": [{"tick": str(tick), "value": value} for tick, value in points]}

    def track(name, kind, channels):
        return admit(save(f"{prefix}/{name}.json", {
            "schemaVersion": "bubo-face-track/v1", "kind": kind, "clock": clock, "channels": channels}))

    def grant(name, item, scope):
        return admit(save(f"{prefix}/{name}-grant.json", {
            "schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture", "purpose": "model-to-performance",
            "scope": scope, "source": item, "authorized": True,
            "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()}),
            "consent" if scope == "capture-retarget" else "rights")

    rig = admit(save(prefix + "/rig.json", {
        "schemaVersion": "bubo-face-rig/v1", "rigFingerprint": fingerprint,
        "channels": [
            {"id": identity, "region": region, "target": {"kind": "shapeKeyWeight", "object": "SmithFace", "name": shape},
             "neutral": 0, "minimum": 0, "maximum": 1}
            for identity, region, shape in [("smile-left", "expression", "CornerLeft"), ("lip-seal", "articulation", "LipSeal"),
                                            ("blink-right", "upper-face", "BlinkRight")]]}))
    articulation = channel("lip-seal", [(0, 0), (200, .5), (400, 0), (500, 0), (501, 1), (502, 0),
                                        (1000, 0), (1400, .75), (24000, .75)])
    speech = track("speech", "speech", [articulation, channel("smile-left", [(0, .25), (502, .25), (1000, 0),
                                                                             (1400, 1), (24000, 1)])])
    authored = track("authored", "authored", [channel("smile-left", [(0, .25), (333, .75), (24000, .75)]),
                                              channel("blink-right", [(0, 0), (1133, .8), (24000, 0)])])
    options = {"schemaVersion": "bubo-performance-recipe/v2", "mode": "generated", "rig": rig, "clock": clock,
               "frameRate": {"numerator": 60, "denominator": 1},
               "sources": [{"track": speech, "authorization": grant("speech", speech, "speech-animation")}, {"track": authored}],
               "expressionResidual": {"schemaVersion": "bubo-performance-expression-residual/v1", "rules": [
                   {"channel": "smile-left", "closureChannel": "lip-seal", "expressionSource": "authored",
                    "maximumResidual": .5, "closureThreshold": .75}]}}
    recipe = admit(save(prefix + "/recipe.json", options))
    if validator is not None:
        validator.validate(options)
        capture_policy = {**options["expressionResidual"], "rules": [
            {**options["expressionResidual"]["rules"][0], "expressionSource": "capture"}]}
        assert not validator.is_valid({**options, "expressionResidual": capture_policy})
        validator.validate({**options, "mode": "hybrid", "expressionResidual": capture_policy})
        print("PASS: residual JSON schema accepts authored generation and restricts captured residuals to hybrid.")
    if blender is None:
        legacy = admit(save(prefix + "/invalid-legacy.json", {**options, "schemaVersion": "bubo-performance-recipe/v1",
                                                               "expressionResidual": None}))
        invoke("init", output=output, recipe=legacy, expected="Only a v2 recipe can declare")
        capture = track("capture", "capture", [articulation])
        swapped = admit(save(prefix + "/substituted-speech.json", {
            **options, "sources": [{"track": capture, "authorization": grant("capture", capture, "capture-retarget")},
                                   {"track": authored}]}))
        invoke("init", output=output, recipe=swapped, expected="do not satisfy the explicit mode")
        assert not (project / output).exists(), "Ineligible speech inputs must not reserve a version."
    manifest = admit(invoke("init", output=output, recipe=recipe)["manifest"])
    composed = invoke("compose", manifest=manifest)
    assert invoke("validate", manifest=manifest) == composed
    curves = json.loads((project / composed["curves"]["path"]).read_bytes())
    smile = {key["tick"]: key["value"] for key in curves["channels"][0]["keys"]}
    assert smile["500"] == smile["502"] == .53125 and smile["501"] == .25
    assert abs(smile["333"] - (.25 + .75 * .75 * .5 * (1 - .1675 / .75))) < 1e-12
    assert abs(smile["1200"] - .59375) < 1e-12
    if blender is None:
        print("PASS: protected v2 recipe opt-in, isolated closure and deterministic exact v1 compatibility.")
        return

    args = {"manifest": manifest, "source": source, "blender": str(blender), "authorization": rig_grant}
    prepared = invoke("prepare-rig", **args)
    inspection = prepared["inspection"]["sha256"]
    reviewer = "fixture-residual-review"
    review = admit(save(prefix + "/review.json", {
        "kind": "rig", "human": False, "decision": "approved", "reviewer": reviewer, "fingerprint": inspection,
        "reason": "Synthetic review fixture for protected numerical rig control round trip.",
        "modelReview": {"schemaVersion": "hephaera-model-review/v1", "subject": "rig/" + inspection, "summary": "Fixture.",
                        "reviewer": {"id": reviewer, "mode": "higher-effort", "model": "fixture", "effort": "high"},
                        "workers": [{"id": "fixture-author", "model": "fixture", "effort": "medium"}],
                        "verdict": "pass", "findings": []}}), "review")
    baked = invoke("bake", **args, rigReview=review, bodyClip="ForgeIdle",
                   audio={"assetId": "synthetic-residual", "playableStart": "0", "playableEnd": "24000"})
    verification = json.loads((project / baked["verification"]["path"]).read_bytes())
    package = json.loads((project / baked["package"]["path"]).read_bytes())
    assert verification["freshImport"] and verification["metrics"]["bodyPreserved"] and verification["curves"] == composed["curves"]
    assert verification["metrics"]["reimport"]["maxWeightError"] <= .001
    assert package["schemaVersion"] == "hephaera-performance-package/v1"
    assert {row["id"] for row in package["channels"]} == {"smile-left", "lip-seal", "blink-right"}
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(ROOT / "resources/model-to-performance/blender"))
    from performance_glb import animation, encoded_times, read_glb, track, weight_binding

    document, binary = read_glb(project / baked["package"]["path"].rsplit("/", 1)[0] / package["glb"]["path"])
    clip = animation(document, package["clip"])
    seal = next(channel for channel in package["channels"] if channel["id"] == "lip-seal")
    sample = next(channel for channel in clip["channels"] if channel["target"] == {"node": seal["node"], "path": "weights"})
    times, vectors, interpolation = track(document, binary, clip, sample)
    weights = [value[0] for value in vectors[seal["targetIndex"]::weight_binding(document, seal)]]
    assert interpolation == "LINEAR"
    for tick, expectation in ((200, .5), (333, .1675), (400, 0), (501, 1)):
        expected_time = encoded_times([{"tick": str(tick)}], clock["rate"])[0]
        index = min(range(len(times)), key=lambda offset: abs(times[offset] - expected_time))
        assert abs(times[index] - expected_time) < 1e-8 and abs(weights[index] - expectation) < 1e-6
    smile_binding = next(channel for channel in package["channels"] if channel["id"] == "smile-left")
    expected_time = encoded_times([{"tick": "1133"}], clock["rate"])[0]
    inserted = min(range(len(times)), key=lambda offset: abs(times[offset] - expected_time))
    progress = 133 / 400
    expectation = progress + .375 * (1 - progress) ** 2
    measured = vectors[inserted * weight_binding(document, smile_binding) + smile_binding["targetIndex"]][0]
    assert abs(times[inserted] - expected_time) < 1e-8 and abs(measured - expectation) < .000251
    assert invoke("verify-package", manifest=manifest, bakeReceipt=admit(baked["bakeReceipt"])) == baked
    print("PASS: Blender 4.5 baked and independently reread the exact v2 expression controls and preserved body clip.")

def expanded_morph_preflight(project, output, cli, admit, save, invoke):
    clock = {"rate": 1000, "length": "600000"}
    variants = [(f"shape-{index}", f"Shape{index}") for index in (1, 2)]
    rig = admit(save("inputs/expanded-rig.json", {"schemaVersion": "bubo-face-rig/v1", "rigFingerprint": "b" * 64,
                     "channels": [{"id": identity, "region": "expression", "neutral": 0, "minimum": 0, "maximum": 1,
                                   "target": {"kind": "shapeKeyWeight", "object": "Face", "name": shape}}
                                  for identity, shape in variants]}))
    track = admit(save("inputs/expanded-track.json", {"schemaVersion": "bubo-face-track/v1", "kind": "authored", "clock": clock,
                       "channels": [{"id": "shape-1", "neutral": 0, "keys": [{"tick": str(tick), "value": 0}
                                     for tick in range(60001)]}, {"id": "shape-2", "neutral": 0,
                                     "keys": [{"tick": "0", "value": 0}]}]}))
    recipe = admit(save("inputs/expanded-recipe.json", {"schemaVersion": "bubo-performance-recipe/v1", "mode": "directed",
                        "clock": clock, "frameRate": {"numerator": 1, "denominator": 1}, "rig": rig, "sources": [{"track": track}]}))
    manifest = admit(invoke("init", output=output, recipe=recipe)["manifest"])
    invoke("bake", manifest=manifest, source=track, blender=str(cli), authorization=track, rigReview=track,
           expected="Common morph sampler times exceed the Blender performance key limit")
    assert not (project / "stage").exists(), "Expanded shape sampling must stop before Blender staging or launch."
    print("PASS: protected CPU admission rejects an oversized shared shape time grid before Blender.")


def wide_morph_preflight(project, prefix, output, blender, execute, refs, admit, save, invoke, review):
    source_path = prefix + "/wide-smith.blend"
    execute("fixtures/rigs/create_actor.py", "--output", project / source_path, "--wide-morphs")
    source = admit(refs(source_path))
    inspection_dir = prefix + "/wide-inspection"
    job = save(prefix + "/wide-inspect.json", {"schemaVersion": "bubo-performance-blender-job/v1", "operation": "inspect",
                                              "root": str(project), "input": source, "outputDir": inspection_dir})
    execute("blender/performance.py", "--job", project / job["path"])
    inspection = json.loads((project / inspection_dir / "inspection.json").read_bytes())
    assert sum(item["kind"] == "shapeKeyWeight" and item["object"] == "SmithFace" and item["exported"]
               for item in inspection["targets"]) >= 100
    assert not next(item for item in inspection["targets"] if item["name"] == "MutedFixture")["exported"]
    rig = admit(save(prefix + "/wide-rig.json", {"schemaVersion": "bubo-face-rig/v1", "rigFingerprint": inspection["rigFingerprint"],
        "channels": [{"id": "blink.right", "region": "upper-face", "target": {"kind": "shapeKeyWeight", "object": "SmithFace",
                         "name": "BlinkRight"}, "neutral": 0, "minimum": 0, "maximum": 1}]}))
    clock = {"rate": 24000, "length": "60000"}
    track = admit(save(prefix + "/wide-track.json", {"schemaVersion": "bubo-face-track/v1", "kind": "authored", "clock": clock,
        "channels": [{"id": "blink.right", "neutral": 0, "keys": [{"tick": str(tick), "value": 0} for tick in range(60_001)]}]}))
    recipe = admit(save(prefix + "/wide-recipe.json", {"schemaVersion": "bubo-performance-recipe/v1", "mode": "directed", "rig": rig,
                       "clock": clock, "frameRate": {"numerator": 60, "denominator": 1}, "sources": [{"track": track}]}))
    grant = admit(save(prefix + "/wide-rights.json", {"schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture",
        "purpose": "model-to-performance", "scope": "rig-authoring", "source": source, "authorized": True,
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()}), "rights")
    manifest = admit(invoke("init", output=output, recipe=recipe)["manifest"])
    args = {"manifest": manifest, "source": source, "blender": str(blender), "authorization": grant}
    prepared = invoke("prepare-rig", **args)
    accepted = admit(save(prefix + "/wide-review.json", {**review, "fingerprint": prepared["inspection"]["sha256"],
        "modelReview": {**review["modelReview"], "subject": prepared["review"]["subject"]}}), "review")
    invoke("compose", manifest=manifest)
    before = set((project / "native-staging").iterdir())
    invoke("bake", **args, rigReview=accepted, expected="Packed morph sampler weights exceed the Blender performance limit")
    assert set((project / "native-staging").iterdir()) == before, "Packed preflight must precede any Blender bake launch."
    print("PASS: a real rig with unbound morphs is inspected and its packed export rejected before Blender bake.")


def fixture_blender(blender, project, script, *args):
    subprocess.run([str(blender), "--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                    "--python-exit-code", "1", "--python", str(ROOT / "resources/model-to-performance" / script),
                    "--", *map(str, args)], cwd=project, check=True, capture_output=True, timeout=120)


def fixture_blender_tool(blender):
    assert blender.is_file(), "An exact local Blender 4.5 LTS executable is required."
    return {"path": str(blender), "sha256": hashlib.sha256(blender.read_bytes()).hexdigest(), "kind": "blender"}


def fixture_rig_review(prepared):
    # Synthetic receipt exercises validation. Its context cannot promote an asset.
    subject = prepared["review"]["subject"]
    return {"kind": "rig", "human": False, "decision": "approved", "reviewer": "fixture-independent",
            "fingerprint": prepared["inspection"]["sha256"], "reason": "Synthetic envelope validation fixture.",
            "modelReview": {"schemaVersion": "hephaera-model-review/v1", "subject": subject, "summary": "Fixture.",
                            "reviewer": {"id": "fixture-independent", "mode": "higher-effort", "model": "fixture", "effort": "high"},
                            "workers": [{"id": "fixture-author", "model": "fixture", "effort": "medium"}],
                            "verdict": "pass", "findings": []}}


def fixture_private_wav(project, prefix, ref):
    file = prefix + "/synthetic-provider.wav"
    payload = b"\0\0" * 2
    (project / file).write_bytes(struct.pack("<4sI4s4sIHHIIHH4sI", b"RIFF", 36 + len(payload), b"WAVE", b"fmt ", 16,
                                            1, 1, 24000, 48000, 2, 16, b"data", len(payload)) + payload)
    return ref(file)


def native_fixture(blender, project, context, references, admit, save, ref, invoke):
    prefix = "native-inputs"
    state = ".hephaera/.cache/tasks/fixture/model-to-performance/smith/line"
    source_path = prefix + "/smith.blend"
    references.clear()
    context["roots"]["state"] = state
    context["roots"]["staging"] = "native-staging"
    context["roots"]["inputs"] = ["inputs", prefix]
    context["budgets"]["timeoutSeconds"] = 120
    context["tools"] = [fixture_blender_tool(blender)]
    _ = admit(ref("inputs/style.json"), "policy")
    (project / prefix).mkdir()

    execute = partial(fixture_blender, blender, project)
    execute("fixtures/rigs/create_actor.py", "--output", project / source_path)
    source = admit(ref(source_path))
    calibration = save(prefix + "/calibration-job.json", {"schemaVersion": "bubo-performance-blender-job/v1",
                       "operation": "inspect", "root": str(project), "input": source, "outputDir": prefix + "/calibration"})
    execute("blender/performance.py", "--job", project / calibration["path"])
    inspection = json.loads((project / prefix / "calibration/inspection.json").read_bytes())
    native_rig_copy(blender, project, context, admit, save, ref, invoke, execute, source, prefix)
    rig = admit(save(prefix + "/rig.json", {
        "schemaVersion": "bubo-face-rig/v1", "rigFingerprint": inspection["rigFingerprint"],
        "channels": [
            {"id": "blink.left", "region": "upper-face", "target": {"kind": "shapeKeyWeight", "object": "SmithFace", "name": "BlinkLeft"},
             "neutral": .075, "minimum": 0, "maximum": 1},
            {"id": "blink.right", "region": "upper-face", "target": {"kind": "shapeKeyWeight", "object": "SmithFace", "name": "BlinkRight"},
             "neutral": 0, "minimum": 0, "maximum": 1},
            {"id": "jaw.open", "region": "articulation", "target": {"kind": "boneRotation", "object": "SmithRig", "name": "Jaw", "axis": [1, 0, 0]},
             "neutral": 0, "minimum": 0, "maximum": 1},
        ]}))
    clock = {"rate": 24000, "length": "48000"}
    track = admit(save(prefix + "/track.json", {
        "schemaVersion": "bubo-face-track/v1", "kind": "authored", "clock": clock,
        "channels": [{"id": channel, "neutral": 0,
                      "keys": [{"tick": tick, "value": value} for tick, value in zip(("0", "24000", "48000"), (0, peak, 0))]}
                     for channel, peak in (("blink.left", .7), ("jaw.open", .3))]}))
    recipe = admit(save(prefix + "/recipe.json", {
        "schemaVersion": "bubo-performance-recipe/v1", "mode": "directed", "clock": clock,
        "frameRate": {"numerator": 60, "denominator": 1}, "rig": rig, "sources": [{"track": track}]}))
    grant = {"schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture",
             "purpose": "model-to-performance", "scope": "rig-authoring", "source": source, "authorized": True,
             "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()}
    authorized = admit(save(prefix + "/rights.json", grant), "rights")
    expired = admit(save(prefix + "/expired.json", {**grant, "expiresAt": "2000-01-01T00:00:00Z"}), "rights")
    manifest = admit(invoke("init", recipe=recipe, output=state)["manifest"])
    args = {"manifest": manifest, "source": source, "blender": str(blender), "authorization": authorized}
    invoke("prepare-rig", **{**args, "authorization": expired}, expected="authorization expired")
    assert not (project / "native-staging").exists()
    prepared = invoke("prepare-rig", **args)
    assert prepared == invoke("prepare-rig", **args)
    assert prepared["rigFingerprint"] == inspection["rigFingerprint"] and prepared["stage"] == "rig-inspected"
    assert invoke("status", manifest=manifest)["stage"] == "rig-inspected"
    calibration_plan = {"schemaVersion": "bubo-performance-calibration-plan/v1", "rigReceipt": admit(prepared["rigReceipt"]),
                        "inspection": admit(prepared["inspection"]), "peaks": [{"channel": "blink.left", "value": .65},
                        {"channel": "jaw.open", "value": .35}], "pairs": [{"id": "blink-and-jaw", "channels": ["blink.left", "jaw.open"]}]}
    plan = admit(save(prefix + "/calibration-plan.json", calibration_plan))
    stale_plan = admit(save(prefix + "/stale-calibration.json", dict(calibration_plan, inspection=manifest)))
    invoke("calibrate", manifest=manifest, calibration=stale_plan, expected="exact prepared rig receipt and inspection")
    bad_peak_plan = admit(save(prefix + "/bad-calibration.json", dict(calibration_plan, peaks=[{"channel": "jaw.open", "value": 1.01}])))
    invoke("calibrate", manifest=manifest, calibration=bad_peak_plan, expected="within the inspected range")
    calibrated = invoke("calibrate", manifest=manifest, calibration=plan)
    assert calibrated["stage"] == "rig-calibration-verified" and calibrated["calibration"] == plan
    assert calibrated["rigReceipt"] == prepared["rigReceipt"] and calibrated["inspection"] == prepared["inspection"]
    assert {control["id"]: control["status"] for control in calibrated["controlCoverage"]} == {
        "blink.left": "neutral-and-peak-verified", "blink.right": "inspection-only", "jaw.open": "neutral-and-peak-verified"}
    assert [pose["kind"] for pose in calibrated["poses"]] == ["neutral", "isolated-peak", "isolated-peak", "pair"]
    artifacts = ["blend", "diagnosticGlb", "bindings", "curves", "verification", "evidence"]
    assert all(ref(calibrated[key]["path"]) == calibrated[key] for key in artifacts)
    calibration_receipt = json.loads((project / calibrated["evidence"]["path"]).read_bytes())
    assert calibration_receipt["schemaVersion"] == "bubo-performance-calibration-receipt/v1"
    assert calibration_receipt["result"] == {key: value for key, value in calibrated.items() if key != "evidence"}
    measured = json.loads((project / calibrated["verification"]["path"]).read_bytes())
    assert measured["freshImport"] and measured["glb"] == calibrated["diagnosticGlb"] and measured["curves"] == calibrated["curves"]
    assert "package" not in calibrated and "review" not in calibrated and not (project / state / "bake-receipt.json").exists()
    assert ref(source_path) == source and invoke("status", manifest=manifest)["stage"] == "rig-inspected"
    references.pop(prepared["rigReceipt"]["path"])
    invoke("calibrate", manifest=manifest, calibration=plan, expected="matching registered host reference")
    references.pop(prepared["inspection"]["path"])
    print("PASS: protected Blender calibration verifies neutral, isolated control peaks and declared pairs before rig approval.")
    inspection_file = project / prepared["inspection"]["path"]
    original_inspection = inspection_file.read_bytes()
    inspection_file.write_bytes(original_inspection + b"\n")
    invoke("validate", manifest=manifest, expected="Rig inspection differs")
    inspection_file.write_bytes(original_inspection)
    references.pop(authorized["path"])
    invoke("status", manifest=manifest, expected="matching registered host reference")
    admit(authorized, "rights")
    review = fixture_rig_review(prepared)
    accepted = admit(save(prefix + "/review.json", review), "review")
    human = admit(save(prefix + "/human.json", {**review, "human": True}), "review")
    invoke("bake", **args, rigReview=human, expected="independent model rig decision")
    invoke("compose", manifest=manifest)
    baked = invoke("bake", **args, rigReview=accepted, bodyClip="ForgeIdle")
    assert baked["stage"] == "baked" and baked["valid"]
    saved_bake = admit(baked["bakeReceipt"])
    exact_bake = {"manifest": manifest, "bakeReceipt": saved_bake}
    invoke("verify-package", manifest=manifest, expected="operation-inapplicable fields")
    invoke("validate", manifest=manifest, expected="exact original bake receipt")
    invoke("bake", **args, rigReview=accepted, bodyClip="ForgeIdle", expected="exact original bake receipt")
    assert baked == invoke("bake", **args, rigReview=accepted, bodyClip="ForgeIdle", bakeReceipt=saved_bake)
    assert baked == invoke("export", **exact_bake) == invoke("verify-package", **exact_bake) == invoke("validate", **exact_bake)
    private_ref = admit(fixture_private_wav(project, prefix, ref))
    try:
        invoke("verify-package", **exact_bake, private_media=(private_ref,))
    except ValueError as error:
        assert str(error) == "Qualification evidence cannot include private provider media."
    else:
        raise AssertionError("A protected provider WAV reached the native package verifier.")
    references.pop(private_ref["path"])
    assert invoke("verify-package", **exact_bake, private_media=(private_ref,)) == baked
    print("PASS: the qualification handoff removes the overlapping synthetic WAV before the real native package verification.")
    composition = project / (state + "/composition")
    rig_receipt = project / prepared["rigReceipt"]["path"]
    closure = (composition / "curves.json", composition / "receipt.json", rig_receipt)
    assert all(path.resolve().is_relative_to(project) for path in (*closure, composition))
    earlier_bytes = {path: path.read_bytes() for path in closure}
    try:
        for path in closure:
            path.unlink()
        composition.rmdir()
        invoke("status", manifest=manifest, expected="exact original bake receipt")
        invoke("status", **exact_bake, expected="Prepare the exact rig")
    finally:
        composition.mkdir(exist_ok=True)
        for path, contents in earlier_bytes.items():
            path.write_bytes(contents)
    assert ref(source_path) == source and ref(manifest["path"]) == manifest
    package_path = project / baked["package"]["path"]
    package = json.loads(package_path.read_bytes())
    assert package["schemaVersion"] == "hephaera-performance-package/v1" and package["clock"] == clock
    assert "audio" not in package and package["rigFingerprint"] == inspection["rigFingerprint"]
    assert {entry["primitive"] for entry in package["channels"] if entry["id"] == "blink.left"} == {0, 1}
    verification = json.loads((project / baked["verification"]["path"]).read_bytes())
    assert verification["freshImport"] and verification["metrics"]["bodyPreserved"] and "curves" in verification
    verification_path = project / baked["verification"]["path"]
    receipt_path = project / baked["bakeReceipt"]["path"]
    original_verification = verification_path.read_bytes()
    original_receipt = receipt_path.read_bytes()
    receipt = json.loads(original_receipt)
    assert receipt["bodyClip"] == "ForgeIdle"
    original_artifacts = [baked[key] for key in ("blend", "package", "verification", "bakeReceipt")]
    original_artifacts.extend(receipt[key] for key in ("authoredGlb", "authoredBindings"))
    original_portable = {file.name: ref(file.relative_to(project).as_posix()) for file in package_path.parent.iterdir()}
    admit(prepared["rigReceipt"])
    admit(prepared["inspection"])
    post_bake_calibration = invoke("calibrate", manifest=manifest, calibration=plan)
    assert post_bake_calibration["stage"] == "rig-calibration-verified"
    assert post_bake_calibration["poses"] == calibrated["poses"]
    assert post_bake_calibration["evidence"] != calibrated["evidence"]
    assert all(ref(artifact["path"]) == artifact for artifact in original_artifacts)
    assert original_portable == {file.name: ref(file.relative_to(project).as_posix()) for file in package_path.parent.iterdir()}
    assert invoke("verify-package", **exact_bake) == baked
    print("PASS: fresh protected calibration preserves the existing ForgeIdle bake, receipt and portable package.")
    verification["curves"]["sha256"] = "0" * 64
    changed_verification = save(baked["verification"]["path"], verification)
    changed_bake = save(baked["bakeReceipt"]["path"], dict(receipt, verification=changed_verification))
    invoke("verify-package", **exact_bake, expected="Host reference hash changed")
    # A trusted host must keep the original receipt. Even if a new reference is
    # submitted to exercise deeper validation, the verifier still checks curves.
    admit(changed_bake)
    invoke("verify-package", manifest=manifest, bakeReceipt=changed_bake, expected="candidate, bindings and composition")
    verification_path.write_bytes(original_verification)
    receipt_path.write_bytes(original_receipt)
    admit(saved_bake)
    surprise = package_path.parent / "private.wav"
    surprise.write_bytes(b"unapproved content")
    invoke("verify-package", **exact_bake, expected="inventory contains")
    surprise.unlink()
    glb = package_path.parent / package["glb"]["path"]
    original_glb = glb.read_bytes()
    original_package = package_path.read_bytes()
    contact_timing_fixture(project, prefix, glb, original_glb, baked, package, exact_bake, admit, save, ref, invoke)
    glb.write_bytes(original_glb + b"tamper")
    invoke("verify-package", **exact_bake, expected="Performance artifact changed")
    rewritten_glb = ref(glb.relative_to(project).as_posix())
    package["glb"].update(sha256=rewritten_glb["sha256"], bytes=glb.stat().st_size)
    rewritten_package = save(baked["package"]["path"], package)
    verification = json.loads(original_verification)
    verification["glb"]["sha256"] = rewritten_glb["sha256"]
    rewritten_verification = save(baked["verification"]["path"], verification)
    changed_receipt = dict(receipt, package=rewritten_package, verification=rewritten_verification)
    changed_receipt["authoredGlb"] = dict(receipt["authoredGlb"], sha256=rewritten_glb["sha256"])
    save(baked["bakeReceipt"]["path"], changed_receipt)
    invoke("verify-package", **exact_bake, expected="Host reference hash changed")
    glb.write_bytes(original_glb)
    package_path.write_bytes(original_package)
    verification_path.write_bytes(original_verification)
    receipt_path.write_bytes(original_receipt)
    authored_glb = project / receipt["authoredGlb"]["path"]
    with authored_glb.open("ab") as stream:
        stream.write(b"tamper")
    invoke("verify-package", **exact_bake, expected="Performance artifact changed")
    print("PASS: protected Blender 4.5 inspect/bake/re-import, preserved body, and independently reverified portable output.")
    residual_output = state + "-residual"
    context["roots"]["state"] = residual_output
    residual_fixture(project, residual_output, inspection["rigFingerprint"], admit, save, invoke,
                     source=source, blender=blender, rig_grant=authorized)
    wide_output = state + "-wide"
    context["roots"]["state"] = wide_output
    wide_morph_preflight(project, prefix, wide_output, blender, execute, ref, admit, save, invoke, review)
    qualified_contact_handoff(project, context, references, prefix + "/contact-handoff", state + "-contact", blender,
                              ref, admit, save, invoke, private_ref)


def contact_point(binary, name, weights):
    json_length = struct.unpack_from("<I", binary, 12)[0]
    document = json.loads(binary[20:20 + json_length])
    node_index, node = next((i, node) for i, node in enumerate(document["nodes"]) if node.get("name") == name)
    primitive = document["meshes"][node["mesh"]]["primitives"][0]
    indices = document["accessors"][primitive["indices"]]
    view = document["bufferViews"][indices["bufferView"]]
    scalar = {5121: "B", 5123: "H", 5125: "I"}[indices["componentType"]]
    start = 28 + json_length + view.get("byteOffset", 0) + indices.get("byteOffset", 0)
    triangle = list(struct.unpack_from("<" + scalar * 3, binary, start))
    return {"mesh": {"node": node_index, "name": name}, "triangle": 0, "vertices": triangle, "weights": weights}


def contact_timing_fixture(project, prefix, glb, binary, baked, package, exact_bake, admit, save, ref, invoke):
    point = contact_point(binary, "UpperTeeth", [.2, .4, .40000001])
    glb_identity = ref(glb.relative_to(project).as_posix())
    probes = admit(save(prefix + "/timing-probes.json", {
        "schemaVersion": "bubo-performance-contact-probes/v1", "glb": glb_identity,
        "clip": package["clip"], "clock": package["clock"], "units": "meters",
        "probes": [{"id": "constant-contact", "kind": "lip-contact", "first": point, "second": point, "maximumGap": .001}],
        "windows": [{"id": "search", "startTick": "100", "endTick": "900", "stepTicks": "300", "probes": ["constant-contact"]}],
    }))
    measured = invoke("contact-qa", **exact_bake, contactProbes=probes)
    assert measured["stage"] == "contact-measured" and measured["passed"] and "metrics" not in measured
    report = admit(measured["evidence"])
    annotations = admit(save(prefix + "/timing-annotations.json", {
        "schemaVersion": "bubo-performance-contact-timing-annotations/v1", "package": baked["package"],
        "probes": probes, "clip": package["clip"], "clock": package["clock"],
        "events": [{"id": "unobserved-closure", "window": "search", "probe": "constant-contact", "transition": "close",
                    "earliestTick": "420", "latestTick": "540"}],
    }))
    args = {**exact_bake, "contactTiming": {"report": report, "probes": probes, "annotations": annotations}}
    source = project / report["path"]
    original_report = source.read_bytes()
    result = invoke("contact-timing", **args)
    assert result["stage"] == "contact-timing-scored" and result["contactReport"] == report and not result["passed"]
    assert result["matchedEvents"] == 0 and result["missedEvents"] == 1 and result["ambiguousEvents"] == 0, result
    assert Path(result["evidence"]["path"]).name == "completed.json"
    assert ref(result["evidence"]["path"]) == result["evidence"]
    report_value = json.loads((project / result["evidence"]["path"]).read_bytes())
    assert report_value["schemaVersion"] == "bubo-performance-contact-timing/v1"
    assert report_value["metrics"]["events"][0]["outcome"] == "missed" and "p95AbsoluteError" not in report_value["metrics"]
    assert source.read_bytes() == original_report and ref(baked["package"]["path"]) == baked["package"]
    timing_root = (project / result["evidence"]["path"]).parent.parent
    accepted = sorted(timing_root.iterdir())
    tampered = original_report.replace(b'"meters"', b'"metric"', 1)
    assert tampered != original_report and len(tampered) == len(original_report)
    try:
        source.write_bytes(tampered)
        invoke("contact-timing", **args, expected="Host reference hash changed")
        assert sorted(timing_root.iterdir()) == accepted
    finally:
        source.write_bytes(original_report)
    print("PASS: CPU timing scores the retained Blender contact report at its barycentric tolerance boundary, reports a missed crossing and refuses changed measurement bytes.")

    other = dict(point, weights=[0, 1, 0])
    aliases = [f"alias-{i}" for i in range(20)]
    alias_probes = admit(save(prefix + "/aliased-probes.json", {
        "schemaVersion": "bubo-performance-contact-probes/v1", "glb": glb_identity,
        "clip": package["clip"], "clock": package["clock"], "units": "meters",
        "probes": [{"id": alias, "kind": "lip-contact", "first": point if i % 2 == 0 else other,
                    "second": other if i % 2 == 0 else point, "maximumGap": .1 + i / 10000} for i, alias in enumerate(aliases)],
        "windows": [{"id": "search", "startTick": "100", "endTick": "900", "stepTicks": "300", "probes": aliases}],
    }))
    alias_report = admit(invoke("contact-qa", **exact_bake, contactProbes=alias_probes)["evidence"])
    alias_annotations = admit(save(prefix + "/aliased-annotations.json", {
        "schemaVersion": "bubo-performance-contact-timing-annotations/v1", "package": baked["package"],
        "probes": alias_probes, "clip": package["clip"], "clock": package["clock"],
        "events": [{"id": alias, "window": "search", "probe": alias, "transition": "close",
                    "earliestTick": "420", "latestTick": "540"} for alias in aliases],
    }))
    invoke("contact-timing", **exact_bake, contactTiming={"report": alias_report, "probes": alias_probes, "annotations": alias_annotations},
           expected="same contact transition and physical probe pair")
    assert sorted(timing_root.iterdir()) == accepted
    print("PASS: reversed endpoint names and different thresholds cannot count one calibrated lip pair twenty times.")


def qualified_contact_handoff(project, context, references, prefix, state, blender, ref, admit, save, invoke, private_wav=None):
    """Score independently marked contacts on deformed geometry without opening the private provider WAV."""
    references.clear()
    context["roots"]["state"] = state
    context["roots"]["staging"] = "contact-handoff-staging"
    context["roots"]["inputs"] = ["inputs", prefix.split("/", 1)[0]]
    context["budgets"]["timeoutSeconds"] = 120
    context["tools"] = [fixture_blender_tool(blender)]
    admit(ref("inputs/style.json"), "policy")
    execute = partial(fixture_blender, blender, project)
    source_path = prefix + "/contact.blend"
    execute("fixtures/rigs/create_contact_actor.py", "--output", project / source_path, "--labiodental")
    source = admit(ref(source_path))
    inspection_dir = prefix + "/inspection"
    inspection_job = save(prefix + "/inspection-job.json", {"schemaVersion": "bubo-performance-blender-job/v1", "operation": "inspect",
                          "root": str(project), "input": source, "outputDir": inspection_dir})
    execute("blender/performance.py", "--job", project / inspection_job["path"])
    inspection = json.loads((project / inspection_dir / "inspection.json").read_bytes())
    targets = [("lip.seal", "Seal"), ("lip.tooth", "Labiodental"), ("lip.intrude", "Intrude")]
    rig = admit(save(prefix + "/rig.json", {"schemaVersion": "bubo-face-rig/v1", "rigFingerprint": inspection["rigFingerprint"],
        "channels": [{"id": channel, "region": "articulation", "neutral": 0, "minimum": 0, "maximum": 1,
                      "target": {"kind": "shapeKeyWeight", "object": "LowerLip", "name": target}}
                     for channel, target in targets]}))
    clock = {"rate": 24000, "length": "103200"}

    def pulses(peaks):
        # Annotated windows are stored separately from the authoring keys.
        return [(0, 0), *((position, value) for peak in peaks for position, value in
                         ((peak - 200, 0), (peak, 1), (peak + 400, 1), (peak + 600, 0))), (int(clock["length"]), 0)]

    schedules = [pulses(range(2400, 48001, 2400)), pulses([*range(52800, 98401, 2400), 100800]), pulses([100800])]
    track = admit(save(prefix + "/track.json", {"schemaVersion": "bubo-face-track/v1", "kind": "authored", "clock": clock,
        "channels": [{"id": channel, "neutral": 0, "keys": [{"tick": str(at), "value": value} for at, value in samples]}
                     for (channel, _), samples in zip(targets, schedules, strict=True)]}))
    recipe = admit(save(prefix + "/recipe.json", {"schemaVersion": "bubo-performance-recipe/v1", "mode": "directed",
        "rig": rig, "clock": clock, "frameRate": {"numerator": 120, "denominator": 1}, "sources": [{"track": track}]}))
    grant = admit(save(prefix + "/rights.json", {"schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture",
        "purpose": "model-to-performance", "scope": "rig-authoring", "source": source, "authorized": True,
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()}), "rights")
    manifest = admit(invoke("init", recipe=recipe, output=state)["manifest"])
    authoring = {"manifest": manifest, "source": source, "blender": str(blender), "authorization": grant}
    prepared = invoke("prepare-rig", **authoring)
    accepted = admit(save(prefix + "/review.json", fixture_rig_review(prepared)), "review")
    invoke("compose", manifest=manifest)
    baked = invoke("bake", **authoring, rigReview=accepted)
    exact_bake = {"manifest": manifest, "bakeReceipt": admit(baked["bakeReceipt"])}
    native_bake = json.loads((project / baked["bakeReceipt"]["path"]).read_bytes())
    verification = json.loads((project / baked["verification"]["path"]).read_bytes())
    geometry = native_bake["morphGeometry"]
    assert ref(geometry["path"]) == geometry == verification["morphGeometry"]
    assert verification["geometrySource"] == source and verification["metrics"]["morphGeometry"]["animatedTargets"] == 3
    assert not list((project / geometry["path"]).parent.glob("export-actor-*"))
    assert not (project / geometry["path"]).with_name("native-export.glb").exists()
    private_wav = private_wav or fixture_private_wav(project, prefix, ref)
    assert invoke("verify-package", **exact_bake, private_media=(private_wav,)) == baked
    package_path = project / baked["package"]["path"]
    package = json.loads(package_path.read_bytes())
    assert package["clock"] == clock and "audio" not in package
    glb = package_path.with_name(package["glb"]["path"])
    binary = glb.read_bytes()
    weights = [1 / 3, 1 / 3, 1 / 3]
    expected = json.loads((ROOT / "tests/fixtures/performance-contact-timing-markers.json").read_bytes())
    assert len(expected) == len({event["id"] for event in expected}) == 20
    windows = [{"id": event["id"], "startTick": str(int(event["earliestTick"]) - 200),
                "endTick": str(int(event["latestTick"]) + 200), "stepTicks": "200", "probes": ["seal"]} for event in expected]
    probes = admit(save(prefix + "/probes.json", {"schemaVersion": "bubo-performance-contact-probes/v1", "clock": clock,
        "clip": package["clip"], "glb": ref(glb.relative_to(project).as_posix()), "units": "meters", "windows": windows,
        "probes": [{"id": "seal", "kind": "lip-contact", "first": contact_point(binary, "UpperLip", weights),
                    "second": contact_point(binary, "LowerLip", weights), "maximumGap": .001}]}))
    measured = invoke("contact-qa", **exact_bake, contactProbes=probes)
    # Both the open and closed measurements must exist for every crossing bracket.
    assert measured["stage"] == "contact-measured" and measured["passed"] is False, measured
    report = admit(measured["evidence"])
    observations = json.loads((project / report["path"]).read_bytes())["metrics"]["observations"]
    for window in windows:
        samples = [row["passed"] for row in observations if row["window"] == window["id"]]
        assert samples == [False, False, True, True], (window["id"], samples)
    annotations = admit(save(prefix + "/annotations.json", {"schemaVersion": "bubo-performance-contact-timing-annotations/v1",
        "package": baked["package"], "probes": probes, "clip": package["clip"], "clock": clock,
        "events": [{**event, "window": event["id"], "probe": "seal", "transition": "close"} for event in expected]}))
    args = {**exact_bake, "contactTiming": {"report": report, "probes": probes, "annotations": annotations}}
    timing_root = project / state / "contact-timing"
    assert not timing_root.exists()
    original_open = Path.open
    refused = invoke("contact-timing", **args, native_exclusions=(probes,),
                     expected="Secondary qualification cannot read protected provider media.")
    assert refused["status"] == "failed" and not timing_root.exists()

    def check_open(file, *args, **kwargs):
        assert file != project / private_wav["path"], "The secondary qualification harness opened the private WAV."
        return original_open(file, *args, **kwargs)

    with patch.object(Path, "open", check_open):
        admit(private_wav)
        try:
            invoke("contact-timing", **args, private_media=(private_wav,))
        except ValueError as error:
            assert str(error) == "Qualification evidence cannot include private provider media."
            assert not timing_root.exists(), "The overlapping declaration cannot start a native timing attempt."
        else:
            raise AssertionError("A protected provider WAV reached the native contact timing verifier.")
        references.pop(private_wav["path"])
        result, dispatch, guard = invoke("contact-timing", **args, private_media=(private_wav,), return_dispatch=True)
        check_contact = runpy.run_path(str(ROOT / "tests/test-performance-native-integration.py"))["check_contact"]
        score = check_contact(project, result, dispatch, baked["package"], package, expected, guard=guard)
    protected_path = project / private_wav["path"]
    probes_path = project / probes["path"]
    original_probes = probes_path.read_bytes()
    observed_opens = []

    def observe_open(file, *open_args, **open_kwargs):
        observed_opens.append(file)
        return original_open(file, *open_args, **open_kwargs)

    with patch.object(Path, "open", observe_open):
        assert check_contact(project, result, dispatch, baked["package"], package, expected, guard=guard) == score
        assert probes_path in observed_opens, "The distinct registered probe evidence must be read."
        observed_opens.clear()
        protected_path.replace(probes_path)
        try:
            try:
                check_contact(project, result, dispatch, baked["package"], package, expected, guard=guard)
            except ValueError as error:
                assert str(error) == "Qualification evidence cannot include private provider media."
            else:
                raise AssertionError("Moved private audio reached protected contact evidence.")
            assert probes_path not in observed_opens, "The moved private WAV was opened as probe evidence."
        finally:
            probes_path.replace(protected_path)
            probes_path.write_bytes(original_probes)
    assert score["matchedEvents"] == [event["id"] for event in expected]
    assert score["receipt"] == ref(result["evidence"]["path"])
    receipt = project / score["receipt"]["path"]
    assert receipt.is_relative_to(timing_root) and receipt.name == "completed.json"
    crossings = json.loads(receipt.read_bytes())["metrics"]["events"]
    for event, marker in zip(crossings, expected, strict=True):
        assert event["id"] == marker["id"] and event["outcome"] == "within" and event["crossings"] == 1
        assert event["bracket"] == {"beforeTick": marker["earliestTick"], "afterTick": marker["latestTick"]}
    assert ref(baked["package"]["path"]) == baked["package"] and ref(report["path"]) == report
    print(f"PASS: independent qualification refused the overlapping WAV and checked {len(expected)} actual Blender lip closures "
          f"(median upper {score['medianUpperMs']:.3f} ms, p95 upper {score['p95UpperMs']:.3f} ms).")
    print(f"Synthetic timing receipt SHA-256 {score['receipt']['sha256']}")
    signed = qualified_lip_tooth_timing(project, prefix, exact_bake, baked, package, glb, binary, ref, admit, save, invoke)
    rig_receipt = native_bake["rigReceipt"]
    rig_evidence = json.loads((project / rig_receipt["path"]).read_bytes())
    manifest_evidence = json.loads((project / manifest["path"]).read_bytes())
    assert ref(rig_receipt["path"]) == rig_receipt
    assert rig_evidence["blenderSha256"] == hashlib.sha256(blender.read_bytes()).hexdigest()
    protected_size = str((project / private_wav["path"]).stat().st_size)
    summary = save(prefix + "/contact-review.json", {"schemaVersion": "bubo-performance-contact-review-fixture/v1",
                  "bilabial": score["receipt"], **signed,
                  "producer": {"runtimeBuildSha256": manifest_evidence["runtimeBuildSha256"],
                               "resourceCatalogSha256": rig_evidence["resourceCatalogSha256"],
                               "blenderSha256": rig_evidence["blenderSha256"], "rigReceipt": rig_receipt},
                  "protectedWav": {"path": private_wav["path"], "bytes": protected_size}})
    print(f"Synthetic contact review summary {summary['path']} SHA-256 {summary['sha256']} with protected fixture bytes {protected_size}")


def qualified_lip_tooth_timing(project, prefix, exact_bake, baked, package, glb, binary, ref, admit, save, invoke):
    candidate = ref(glb.relative_to(project).as_posix())
    markers = json.loads((ROOT / "tests/fixtures/performance-lip-tooth-timing-markers.json").read_bytes())
    assert len(markers) == 40 and len({marker["id"] for marker in markers}) == len(markers)
    windows = [{"id": marker["id"], "probes": ["lip-tooth"], "stepTicks": "200",
                "startTick": str(int(marker["earliestTick"]) - 200), "endTick": str(int(marker["latestTick"]) + 200)}
               for marker in markers]
    weights = [1 / 3] * 3
    specification = {"schemaVersion": "bubo-performance-contact-probes/v1", "glb": candidate, "units": "meters",
                     "clock": package["clock"], "clip": package["clip"], "probes": [
                         {"id": "lip-tooth", "kind": "lip-tooth-contact", "first": contact_point(binary, "LowerLip", weights),
                          "teeth": contact_point(binary, "UpperTooth", weights)["mesh"],
                          "minimumClearance": -.0001, "maximumGap": .001}], "windows": windows}

    def measure(name, spec, events):
        probes = admit(save(f"{prefix}/{name}-probes.json", spec))
        measurement = invoke("contact-qa", **exact_bake, contactProbes=probes)
        report = admit(measurement["evidence"])
        annotations = admit(save(f"{prefix}/{name}-annotations.json", {
            "schemaVersion": "bubo-performance-contact-timing-annotations/v1", "package": baked["package"],
            "probes": probes, "clip": package["clip"], "clock": package["clock"], "events": events}))
        payload = {"report": report, "probes": probes, "annotations": annotations}
        return json.loads((project / report["path"]).read_bytes())["metrics"], payload

    events = [{**marker, "window": marker["id"], "probe": "lip-tooth"} for marker in markers]
    metrics, payload = measure("labiodental", specification, events)
    samples = metrics["observations"]
    assert all(row["kind"] == "lip-tooth-contact" and -.0001 <= row["value"] for row in samples)
    assert any(abs(row["value"]) <= .0001 and row["passed"] for row in samples)
    assert any(row["value"] > .02 and not row["passed"] for row in samples)
    scored = invoke("contact-timing", **exact_bake, contactTiming=payload)
    assert scored["passed"] and scored["matchedEvents"] == len(markers) and scored["ambiguousEvents"] == scored["missedEvents"] == 0
    report = json.loads((project / scored["evidence"]["path"]).read_bytes())
    for measured, marker in zip(report["metrics"]["events"], markers, strict=True):
        assert measured["outcome"] == "within" and measured["id"] == marker["id"]
        assert measured["bracket"] == {"beforeTick": marker["earliestTick"], "afterTick": marker["latestTick"]}

    crossing = {"id": "intrusion", "window": "intrusion", "probe": "lip-tooth", "transition": "close",
                "earliestTick": "100600", "latestTick": "100800"}
    invalid, payload = measure("penetration", {**specification, "windows": [{"id": "intrusion", "probes": ["lip-tooth"],
        "startTick": "100400", "endTick": "101000", "stepTicks": "200"}]}, [crossing])
    assert any(row["value"] < -.001 and not row["passed"] for row in invalid["observations"])
    invoke("contact-timing", **exact_bake, contactTiming=payload, expected="penetration")
    print(f"PASS: {len(markers)} measured lip-tooth onsets and releases with separate penetration refusal. "
          f"Timing receipt {scored['evidence']['sha256']}.")
    return {"labiodental": scored["evidence"], "intrusion": payload["report"]}


def native_rig_copy(blender, project, context, admit, save, ref, invoke, execute, original, prefix):
    fixture = ROOT / "tests/performance-rig-copy-fixture.py"
    source_path = prefix + "/unbound-insert.blend"
    execute(fixture, "make", project / original["path"], project / source_path)
    source = admit(ref(source_path))
    inspect_job = {"schemaVersion": "bubo-performance-blender-job/v1", "operation": "inspect", "root": str(project),
                   "input": source, "outputDir": prefix + "/inspect-insert"}
    execute("blender/performance.py", "--job", project / save(prefix + "/inspect-insert.json", inspect_job)["path"])
    before = json.loads((project / prefix / "inspect-insert/inspection.json").read_bytes())
    plan = {"schemaVersion": "bubo-performance-rig-preparation/v1", "source": source, "rigFingerprint": before["rigFingerprint"],
            "mesh": "FixtureLowerTeeth", "armature": "SmithRig", "modifier": "ApprovedSkin", "bone": "Jaw",
            "mask": "ReviewedInsert", "vertexCount": 3}
    expires = (datetime.now(timezone.utc) + timedelta(days=1)).isoformat()
    grant = {"schemaVersion": "bubo-performance-input-authorization/v1", "task": "fixture", "purpose": "model-to-performance",
             "scope": "rig-authoring", "source": source, "authorized": True, "expiresAt": expires}
    rights = admit(save(prefix + "/insert-rights.json", grant), "rights")

    def request(name, value, source_ref=source, authorization=rights):
        specification = admit(save(prefix + f"/{name}-plan.json", value))
        fingerprint = specification["sha256"]
        review = {"kind": "rig-preparation", "human": False, "decision": "approved", "reviewer": "fixture-independent",
                  "fingerprint": fingerprint, "reason": "Synthetic rig preparation fixture for the protected CLI.",
                  "modelReview": {"schemaVersion": "hephaera-model-review/v1", "subject": "rig-preparation/" + fingerprint,
                                  "summary": "Synthetic fixture.", "reviewer": {"id": "fixture-independent", "mode": "higher-effort",
                                  "model": "fixture", "effort": "high"}, "workers": [{"id": "fixture-author", "model": "fixture",
                                                                                       "effort": "medium"}], "verdict": "pass", "findings": []}}
        reviewed = admit(save(prefix + f"/{name}-review.json", review), "review")
        return {"source": source_ref, "blender": str(blender), "authorization": authorization, "rigPreparation": specification, "rigReview": reviewed}

    original_staging = context["roots"]["staging"]
    context["roots"]["staging"] = "rig-copy-staging"
    try:
        native = request("approved", plan)
        wrong_review = request("other", {**plan, "mask": "UnreviewedMask"})["rigReview"]
        invoke("prepare-rig-copy", **{**native, "rigReview": wrong_review}, expected="approve the exact rig preparation recipe")
        assert not (project / "rig-copy-staging").exists()
        assert not (project / context["roots"]["state"] / "manifest.json").exists()
        result = invoke("prepare-rig-copy", **native)
        assert result["stage"] == "rig-copy-verified" and result["rigFingerprint"] != before["rigFingerprint"]
        for key in ("candidate", "inspection", "verification", "evidence"):
            assert ref(result[key]["path"]) == result[key]
        evidence = json.loads((project / result["evidence"]["path"]).read_bytes())
        assert evidence["source"] == source and evidence["review"] == native["rigReview"] and evidence["plan"] == native["rigPreparation"]
        assert evidence["hostContext"] == ref("context.json")
        verification = json.loads((project / result["verification"]["path"]).read_bytes())
        assert verification["freshImport"] and verification["vertices"] == 3
        assert verification["maxRestError"] < .00001 and verification["maxPoseError"] < .00001 and verification["maxPoseTravel"] > .001
        execute(fixture, "check", project / source_path, project / result["candidate"]["path"])
        assert ref(source_path) == source and ref(original["path"]) == original
        assert not (project / context["roots"]["state"] / "manifest.json").exists()

        def check_failure(script, arguments, error):
            failed = subprocess.run([str(blender), "--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                                     "--python-exit-code", "1", "--python", str(script), "--", *map(str, arguments)],
                                    cwd=project, capture_output=True, timeout=120)
            assert failed.returncode and error in failed.stderr + failed.stdout, failed.stderr + failed.stdout

        keep_historical_identity = ("tamper-edge", "tamper-nla", "tamper-group", "tamper-mode", "tamper-key-mute",
                                    "tamper-key-pin", "tamper-slot", "tamper-equipment-render", "tamper-equipment-weights")
        for mutation in ("tamper-action", "tamper-rotation", *keep_historical_identity):
            tampered_path = prefix + f"/{mutation}.blend"
            execute(fixture, mutation, project / result["candidate"]["path"], project / tampered_path)
            tampered = ref(tampered_path)
            if mutation in keep_historical_identity:
                probe_job = {**inspect_job, "input": tampered, "outputDir": prefix + f"/{mutation}-legacy-inspection"}
                execute("blender/performance.py", "--job", project / save(prefix + f"/{mutation}-legacy.json", probe_job)["path"])
                historical = json.loads((project / probe_job["outputDir"] / "inspection.json").read_bytes())
                assert historical["rigFingerprint"] == result["rigFingerprint"], mutation
            tampered_job = {**inspect_job, "operation": "verify-rig-copy", "outputDir": prefix + f"/{mutation}-verification",
                            "candidate": tampered, "rigPreparation": native["rigPreparation"]}
            job = save(prefix + f"/{mutation}.json", tampered_job)
            check_failure(ROOT / "resources/model-to-performance/blender/performance.py", ["--job", project / job["path"]],
                          b"action and marker inventory")
            assert not (project / tampered_job["outputDir"] / "verification.json").exists()
            if mutation in ("tamper-rotation", "tamper-group"):
                check_failure(fixture, ["check-rotation", project / source_path, project / tampered_path], b"Hammer world matrix changed")
            if mutation == "tamper-mode":
                check_failure(fixture, ["check", project / source_path, project / tampered_path], b"Rotation probe world matrix changed")
            if mutation in ("tamper-key-mute", "tamper-key-pin"):
                check_failure(fixture, ["check", project / source_path, project / tampered_path], b"Evaluated shape-key playback changed")
            if mutation == "tamper-slot":
                execute(fixture, "check-slots", project / source_path, project / tampered_path)
                check_failure(fixture, ["check", project / source_path, project / tampered_path], b"Named slot playback changed")
        def reject_native(arguments, message):
            staging = project / "rig-copy-staging"
            previous = set(staging.glob("rig-copy-*"))
            invoke("prepare-rig-copy", **arguments, expected="Native")
            [attempt] = set(staging.glob("rig-copy-*")) - previous
            assert message in (attempt / "prepare-rig-copy.log").read_text(encoding="utf-8")
            assert not (attempt / "completed.json").exists()

        reject_native(request("unresolved", {**plan, "mask": "UnreviewedMask"}), "authored mask is missing")
        conflicting_path = prefix + "/already-bound.blend"
        (project / conflicting_path).write_bytes((project / result["candidate"]["path"]).read_bytes())
        conflicting = admit(ref(conflicting_path))
        conflicting_rights = admit(save(prefix + "/already-bound-rights.json", {**grant, "source": conflicting}), "rights")
        reject_native(request("already-bound", {**plan, "source": conflicting, "rigFingerprint": result["rigFingerprint"]},
                              conflicting, conflicting_rights), "deform binding already exists")
        incompatible_sources = {
            "constrain-head": "each of its ancestors must be unconstrained",
            "parent-vertex-equipment": "cannot own vertex-parented attachments",
            "segment-jaw": "requires a single-segment deform bone",
            "mesh-driver": "cannot preserve mesh or armature datablock animation or drivers",
            "armature-driver": "cannot preserve mesh or armature datablock animation or drivers",
        }
        for mutation, message in incompatible_sources.items():
            path = prefix + f"/{mutation}-source.blend"
            execute(fixture, mutation, project / source_path, project / path)
            changed = admit(ref(path))
            inspect_changed = {**inspect_job, "input": changed, "outputDir": prefix + f"/inspect-{mutation}"}
            execute("blender/performance.py", "--job", project / save(prefix + f"/inspect-{mutation}.json", inspect_changed)["path"])
            fingerprint = json.loads((project / inspect_changed["outputDir"] / "inspection.json").read_bytes())["rigFingerprint"]
            current_rights = admit(save(prefix + f"/{mutation}-rights.json", {**grant, "source": changed}), "rights")
            reject_native(request(mutation, {**plan, "source": changed, "rigFingerprint": fingerprint}, changed, current_rights), message)
        assert len(list((project / "rig-copy-staging").glob("*/completed.json"))) == 1
        print("PASS: protected editable rig copy binds a three-vertex insert to the jaw, preserves the original and hammer action, and rejects changed ancestry.")
        print(f"Rig-copy fixture measurements in Blender units: rest error {verification['maxRestError']:.9g}, "
              f"pose error {verification['maxPoseError']:.9g}, pose travel {verification['maxPoseTravel']:.9g}.")
    finally:
        context["roots"]["staging"] = original_staging


if __name__ == "__main__":
    main()
