using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bubo.Host;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService(Workspace workspace, HostExecutionContext context, string buildSha256,
    IPerformanceAuthoring authoring, IPerformanceSpeech speech, IPerformanceGnm gnm, IPerformanceDirectoryMover? directoryMover,
    IPreparedCaptureDecoder? captureDecoder)
{
    public PerformanceService(Workspace workspace, HostExecutionContext context, string buildSha256,
        IPerformanceAuthoring authoring, IPerformanceSpeech speech, IPerformanceGnm gnm, IPerformanceDirectoryMover? directoryMover)
        : this(workspace, context, buildSha256, authoring, speech, gnm, directoryMover, null)
    {
    }

    public PerformanceService(Workspace workspace, HostExecutionContext context, string buildSha256,
        IPerformanceAuthoring authoring, IPerformanceSpeech speech, IPerformanceGnm gnm)
        : this(workspace, context, buildSha256, authoring, speech, gnm, null)
    {
    }

    public PerformanceService(Workspace workspace, HostExecutionContext context, string buildSha256,
        IPerformanceAuthoring authoring, IPerformanceSpeech speech)
        : this(workspace, context, buildSha256, authoring, speech, UnavailableGnm.Instance)
    {
    }

    sealed class UnavailableGnm : IPerformanceGnm
    {
        internal static readonly UnavailableGnm Instance = new();

        public Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
            => Task.FromException<GnmWorkerResult>(new InvalidOperationException("No protected GNM worker is configured for this performance receiver."));
    }

    const string ManifestName = "manifest.json";
    const string CompositionDirectory = "composition";
    const string CurvesName = "curves.json";
    const string CompositionName = "receipt.json";
    const string ManifestSchema = "bubo-performance-manifest/v1";
    const string CompositionSchema = "bubo-performance-composition/v1";
    internal const string Audio2FaceRegressionBackend = "audio2face-3d-regression";
    const string Audio2FaceDiffusionBackend = "audio2face-3d-diffusion";

    public static bool Supports(string operation) => PerformanceRequests.Operations.Contains(operation);

    public static JsonObject Capabilities() => new()
    {
        ["schemaVersions"] = new JsonObject
        {
            ["request"] = "bubo-performance-request/v1", ["recipe"] = Mixer.RecipeV1,
            ["recipeExpressionResidual"] = Mixer.RecipeV2, ["expressionResidual"] = Mixer.ResidualSchema,
            ["manifest"] = ManifestSchema, ["rig"] = "bubo-face-rig/v1", ["track"] = "bubo-face-track/v1",
            ["curves"] = "bubo-performance-curves/v1", ["package"] = PackageSchema, ["gnmSource"] = GnmInputSchema,
            ["contactProbes"] = "bubo-performance-contact-probes/v1", ["calibration"] = CalibrationPlanSchema,
            ["captureSelection"] = CaptureSelectionSchema, ["contactTimingAnnotations"] = ContactTimingAnnotationSchema,
            ["contactTiming"] = ContactTimingSchema, ["rigPreparation"] = RigPreparationSchema,
            ["morphGeometry"] = "bubo-performance-morph-geometry/v1",
            ["audio2FaceLiveOpen"] = Audio2FaceLiveSchema, ["audio2FaceLiveAdmission"] = Audio2FaceLiveAdmissionSchema,
            ["audio2EmotionInstallation"] = "bubo-audio2emotion-installation/v1",
            ["audio2EmotionTerms"] = "bubo-audio2emotion-terms/v1",
            ["providerBundle"] = ProviderBundle.Schema, ["providerBundleTerms"] = BundleTermsSchema,
            ["providerBundleAuthorization"] = BundleAuthorizationSchema
        },
        ["operations"] = new JsonArray(PerformanceRequests.Operations.Select(static op => (JsonNode?)JsonValue.Create(op)).ToArray()),
        ["contactProbeKinds"] = new JsonArray(ContactTiming.LipContactKind, "deformation", "tooth-clearance", ContactTiming.LipToothContactKind),
        ["directoryMove"] = new JsonObject
        {
            ["operation"] = "move-directory", ["mode"] = "atomic-no-replace", ["scope"] = "performance-publication",
            ["platformSupported"] = PerformanceDirectoryMove.NativePlatformSupported,
            ["atomicSourceIdentity"] = OperatingSystem.IsWindows()
        },
        ["providerRegistration"] = new JsonObject
        {
            ["operation"] = "provision", ["mode"] = "verify-existing-local", ["canDownload"] = false,
            ["canInstall"] = false, ["permitsInference"] = false
        },
        ["providerBundleProvision"] = new JsonObject
        {
            ["operation"] = "provision", ["mode"] = BundleProvisionMode, ["canDownload"] = false,
            ["canInstall"] = PerformanceDirectoryMove.NativePlatformSupported, ["permitsInference"] = false
        },
        ["phaserAtlasBake"] = new JsonObject
        {
            ["engine"] = "PHASERJS", ["handoff"] = "hephaera-performance-atlas/v1",
            ["module"] = "resources/model-to-performance/engines/phaserjs-atlas.mjs",
            ["mode"] = "offline"
        },
        ["bufferedPlayback"] = new JsonObject
        {
            ["operation"] = "stream", ["profile"] = "prepared-mono-pcm", ["transport"] = "local-named-pipe",
            ["endpointPrefix"] = BufferedPerformancePipe.EndpointPrefix, ["providerInference"] = false
        },
        ["audio2FaceLive"] = new JsonObject
        {
            ["operation"] = "stream", ["profile"] = Audio2FaceRegressionBackend,
            ["input"] = "authorized-completed-mono-wav", ["transport"] = "local-named-pipe",
            ["endpointPrefix"] = BufferedPerformancePipe.EndpointPrefix,
            ["supportedTargets"] = new JsonArray("win-x64", "linux-x64"),
            ["platformSupported"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.X64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()),
            ["terminalClaim"] = true,
            ["cooperativeStopEvidence"] = true,
            ["requiresStreamingWorkerBuild"] = true, ["installed"] = false, ["verified"] = false,
            ["smokeTested"] = false, ["qualified"] = false, ["liveSynthesis"] = false
        },
        ["audio2FaceConditioning"] = new JsonObject
        {
            ["operation"] = "speech", ["profile"] = ConditioningProfile, ["releaseRevision"] = ConditioningRelease,
            ["optIn"] = true, ["installed"] = false, ["verified"] = false, ["smokeTested"] = false, ["qualified"] = false
        },
        ["backends"] = new JsonArray(new JsonObject
        {
            ["id"] = Audio2FaceRegressionBackend, ["operation"] = "speech", ["installed"] = false,
            ["verified"] = false, ["smokeTested"] = false, ["qualified"] = false,
            ["requires"] = "Explicit local installation and terms, selected auditable WAV, CUDA 12.8–12.9 and TensorRT 10.13–10.x."
        }, new JsonObject
        {
            ["id"] = Audio2FaceDiffusionBackend, ["operation"] = "speech", ["installed"] = false,
            ["verified"] = false, ["smokeTested"] = false, ["qualified"] = false,
            ["requires"] = "Explicit diffusion model, solver and terms, exact named identity and cadence, and rebuilt offline worker."
        }, GnmCapability("gnm-head", "poses"), GnmCapability("gnm-prediction", "capture")),
        ["importedTrackModes"] = new JsonArray(Mixer.Modes.Select(static mode => (JsonNode?)JsonValue.Create(mode)).ToArray()),
        ["requiredFeatures"] = new JsonArray("full-art-host-context", "immutable-performance-inputs", "signed-decimal-ticks"),
        ["platformLimits"] = new JsonObject
        {
            ["cpuComposition"] = true, ["blenderTool"] = "4.5 LTS", ["blenderQualified"] = false,
            ["nativeInferenceQualified"] = false, ["liveQualified"] = false,
            ["contactTimingPublication"] = PerformanceDirectoryMove.NativePlatformSupported,
            ["blenderMaxDurationSeconds"] = NativeDurationSeconds, ["blenderMaxCurveKeys"] = NativeCurveKeyLimit,
            ["portableMaxBindings"] = PortableBindingLimit, ["rigCopyMaxVertices"] = RigPreparationVertexLimit,
            ["rigCopyCompletionSupported"] = PerformanceDirectoryMove.NativePlatformSupported
        }
    };

    static JsonObject GnmCapability(string backend, string operation) => new()
    {
        ["id"] = backend, ["operation"] = operation, ["installed"] = false, ["verified"] = false, ["smokeTested"] = false,
        ["qualified"] = false, ["sourceRevision"] = GnmSourceRevision, ["target"] = "win-x64", ["sharedMediaState"] = GnmSharedState,
        ["requires"] = "Exact local Python 3.12 and model closure, current source authority and terms, shared state and owned native memory limits."
    };

    public Task<PerformanceExecution<object>> Execute(string operation, string requestPath, CancellationToken cancellation) =>
        Execute(operation, requestPath, cancellation, execute: false);

    public Task<PerformanceExecution<object>> Execute(string operation, string requestPath, CancellationToken cancellation, bool execute)
    {
        if (operation is "speech" or "stream" && !execute && !context.InspectionOnly && !context.MediaOnly)
        {
            var scoped = PerformanceAudioContext.GuardMetadata(context);
            if (!ReferenceEquals(scoped, context))
                return new PerformanceService(new Workspace(workspace.Root, scoped), scoped, buildSha256, authoring, speech,
                    gnm, directoryMover, captureDecoder) { SpeechTime = SpeechTime, ObserveLiveTerminalReply = ObserveLiveTerminalReply }
                    .ExecuteCore(operation, requestPath, cancellation, execute);
        }
        return ExecuteCore(operation, requestPath, cancellation, execute);
    }

    async Task<PerformanceExecution<object>> ExecuteCore(string operation, string requestPath, CancellationToken cancellation, bool execute)
    {
        if (execute && operation != "provision")
            throw new InvalidOperationException("Execute is valid only on the performance provision operation.");
        if (context.InspectionOnly || context.MediaOnly || !Mixer.IsDigest(buildSha256))
            throw new InvalidOperationException("Performance requires full art host context and an exact runtime build.");
        var engine = context.Engine;
        foreach (var field in new[] { "definitionSha256", "registrySha256" }.Concat(
            engine["selectionSource"]?.GetValue<string>() == "default" ? [] : ["contractSha256"]))
            if (engine[field] is not JsonValue value || !value.TryGetValue<string>(out var hash) || !Mixer.IsDigest(hash))
                throw new InvalidOperationException("Performance requires a current resolved engine " + field + ".");
        cancellation.ThrowIfCancellationRequested();
        PerformanceJson.RequireMetadataPath(requestPath);
        var registered = context.HashReference(requestPath, "input", cancellation, 65_536);
        var request = PerformanceJson.LoadRegistered<PerformanceRequest>(workspace, new(requestPath, registered), "input", 65_536,
            PerformanceRequests.ValidateShape, cancellation);
        PerformanceRequests.Validate(request.Value, operation);
        var data = operation switch
        {
            "setup" or "provision" when request.Value.BundleProvision is not null =>
                ProvisionBundle(request.Value, request.Identity, execute, cancellation),
            "setup" or "provision" when request.Value.Registration is not null =>
                RegisterInstallation(request.Value, request.Identity, execute, cancellation),
            "doctor" or "setup" => Diagnostics(operation),
            "speech" => await GenerateSpeech(request.Value, request.Identity, cancellation),
            "poses" or "capture" => await GenerateGnm(request.Value, cancellation),
            "prepare-capture" => await PrepareCapture(request.Value, request.Identity, cancellation),
            "prepare-rig-copy" => await PrepareRigCopy(request.Value, request.Identity, cancellation),
            "stream" => await StreamBuffered(request.Value.Stream!, request.Identity, request.Value.RequestId, cancellation),
            "move-directory" => MoveDirectory(request.Value.DirectoryMove!, cancellation),
            "init" => Initialize(request.Value, cancellation),
            "inspect" or "status" or "compose" or "validate" or "prepare-rig" or "calibrate" or "bake" or "export" or "verify-package" or "contact-qa" or "contact-timing" =>
                await ExecuteStage(request.Value, cancellation),
            _ => throw new InvalidOperationException("Unsupported performance operation.")
        };
        return new PerformanceExecution<object>(request.Value.RequestId, request.Identity.Sha256, data);
    }

    object Diagnostics(string operation) => new
    {
        operation, task = context.TaskId, status = "available", cpuComposition = true,
        engine = context.Engine["effectiveEngine"]?.GetValue<string>(), pipeline = context.Pipeline,
        nativeProviders = new[]
        {
            new { id = "gnm-head", qualified = false, requirement = "Verified pinned source, weights, applicable terms and local worker." },
            new { id = "gnm-prediction", qualified = false, requirement = "Verified pinned source, weights, local worker and authorized single-performer take." },
            new { id = Audio2FaceRegressionBackend, qualified = false, requirement = "Verified pinned SDK, compatible CUDA/TensorRT installation, model and authorized recording." },
            new { id = Audio2FaceDiffusionBackend, qualified = false, requirement = "Verified pinned SDK, diffusion model and solver, profile identity, cadence and authorized recording." }
        },
        provisioning = false, capabilities = Capabilities()
    };

    object Initialize(PerformanceRequest request, CancellationToken cancellation)
    {
        var directory = request.Output!;
        var (asset, version) = VersionIdentity(directory);
        var manifestPath = directory + "/" + ManifestName;
        if (File.Exists(workspace.Resolve(manifestPath)) || Directory.Exists(workspace.Resolve(directory + "/" + CompositionDirectory)))
            throw new InvalidOperationException("This immutable performance version already exists or needs recovery.");
        if (request.ParentManifest is { } parent)
        {
            var previous = ReadManifest(parent, requireCurrentBuild: false);
            var (priorAsset, priorVersion) = VersionIdentity(previous.Directory);
            if (priorAsset != asset || priorVersion == version)
                throw new InvalidOperationException("A revision must identify a different version of the same asset and task.");
        }
        var inputs = ReadInputs(request.Recipe!);
        // Admission validates ownership and all curves before creating this version.
        _ = Mixer.Compose(inputs.Recipe, inputs.Rig, inputs.Sources, cancellation);
        var manifest = new Manifest(ManifestSchema, context.TaskId, directory, inputs.Recipe.Mode,
            HostPolicyIdentity.Fingerprint(context), buildSha256, request.Recipe!, request.ParentManifest);
        Directory.CreateDirectory(workspace.ResolveWrite(directory));
        var pending = directory + "/.init-" + Guid.NewGuid().ToString("N") + ".json";
        var identity = PerformanceJson.Write(workspace, pending, manifest);
        CheckFresh(inputs, cancellation);
        File.Move(workspace.ResolveWrite(pending), workspace.ResolveWrite(manifestPath));
        return new { manifest = identity with { Path = manifestPath }, mode = manifest.Mode, stage = "initialized" };
    }

    async Task<object> ExecuteStage(PerformanceRequest request, CancellationToken cancellation)
    {
        var manifestRef = request.Manifest!;
        var manifest = ReadManifest(manifestRef, requireCurrentBuild: true);
        var inputs = ReadInputs(manifest.Recipe);
        if (inputs.Recipe.Mode != manifest.Mode) throw new InvalidOperationException("Performance manifest mode differs from the exact recipe.");
        if (request.Operation == "calibrate")
            return await Calibrate(request, manifest, inputs, cancellation);
        var directory = manifest.Directory + "/" + CompositionDirectory;
        var compositionExists = Directory.Exists(workspace.Resolve(directory));
        var rigExists = File.Exists(workspace.Resolve(RigReceiptPath(manifest)));
        var completedBake = request.BakeReceipt is not null || File.Exists(workspace.Resolve(BakeReceiptPath(manifest)));
        if (request.Operation == "status" && !compositionExists && !rigExists && !completedBake)
            return new { manifest = manifestRef, mode = manifest.Mode, stage = "initialized", rigFingerprint = inputs.Rig.RigFingerprint };
        var curves = Mixer.Compose(inputs.Recipe, inputs.Rig, inputs.Sources, cancellation);
        if (request.Operation == "inspect")
            return new
            {
                manifest = manifestRef, mode = manifest.Mode, stage = compositionExists ? "composed" : "initialized",
                rigFingerprint = curves.RigFingerprint, clock = curves.Clock,
                declaredCoverage = inputs.Rig.Channels.GroupBy(channel => channel.Region, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Select(channel => channel.Id).ToArray(), StringComparer.Ordinal),
                requestedTargets = curves.Channels.Select(channel => channel.Target).ToArray(), blenderInspected = false
            };
        if (request.Operation == "prepare-rig")
            return await PrepareRig(request, manifest, inputs, cancellation);
        if (request.Operation == "bake")
            return await Bake(request, manifest, inputs, curves, completedBake, cancellation);
        if (request.Operation == "contact-qa")
            return await MeasureContact(request, manifest, inputs, curves, cancellation);
        if (request.Operation == "contact-timing")
            return ScoreContactTiming(request, manifest, inputs, curves, cancellation);
        if (request.Operation is "export" or "verify-package" || completedBake && request.Operation is ("status" or "validate"))
            return VerifyBaked(manifestRef, manifest, inputs, curves, ReadBakeReceipt(manifest, request.BakeReceipt), cancellation);
        if (rigExists && request.Operation is ("status" or "validate"))
        {
            var prepared = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
            if (!compositionExists) return RigResult(manifestRef, prepared);
        }
        if (compositionExists) return VerifyComposition(manifestRef, manifest, curves);
        if (request.Operation == "validate")
            return new { manifest = manifestRef, mode = manifest.Mode, stage = "initialized", valid = true, rigFingerprint = curves.RigFingerprint };
        if (request.Operation != "compose") throw new InvalidOperationException("Unsupported initialized performance operation.");

        var pending = manifest.Directory + "/.compose-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(pending));
        var curvePath = directory + "/" + CurvesName;
        var identity = PerformanceJson.Write(workspace, pending + "/" + CurvesName, curves) with { Path = curvePath };
        var receipt = new CompositionReceipt(CompositionSchema, manifestRef, identity, curves.RigFingerprint, curves.Channels.Length);
        var result = PerformanceJson.Write(workspace, pending + "/" + CompositionName, receipt) with { Path = directory + "/" + CompositionName };
        CheckFresh(inputs, cancellation);
        Directory.Move(workspace.ResolveWrite(pending), workspace.ResolveWrite(directory));
        return new { manifest = manifestRef, mode = manifest.Mode, stage = "composed", curves = identity, composition = result, valid = true };
    }

    object VerifyComposition(FileIdentity manifestRef, Manifest manifest, Curves curves)
    {
        var directory = manifest.Directory + "/" + CompositionDirectory;
        var inventory = Directory.EnumerateFileSystemEntries(workspace.Resolve(directory)).Take(3)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        if (!inventory.SequenceEqual(new[] { CurvesName, CompositionName }, StringComparer.Ordinal))
            throw new InvalidOperationException("Unexpected composition directory inventory.");
        var receipt = PerformanceJson.Load<CompositionReceipt>(workspace, directory + "/" + CompositionName, 65_536);
        var expectedCurves = PerformanceJson.Encode(curves);
        var identity = new FileIdentity(directory + "/" + CurvesName, PerformanceJson.Hash(expectedCurves));
        var expected = new CompositionReceipt(CompositionSchema, manifestRef, identity, curves.RigFingerprint, curves.Channels.Length);
        if (receipt.Value != expected)
            throw new InvalidOperationException("The saved performance composition differs from its exact current inputs.");
        using var savedCurves = context.OpenWorkspaceFile(identity.Path);
        if (savedCurves.Length != expectedCurves.LongLength
            || Convert.ToHexStringLower(SHA256.HashData(savedCurves)) != identity.Sha256
            || savedCurves.Position != savedCurves.Length)
            throw new InvalidOperationException("The saved performance composition differs from its exact current inputs.");
        return new { manifest = manifestRef, mode = manifest.Mode, stage = "composed", curves = identity, composition = receipt.Identity, valid = true };
    }

    Manifest ReadManifest(FileIdentity reference, bool requireCurrentBuild)
    {
        PerformanceJson.ValidateIdentity(reference);
        PerformanceJson.RequireMetadataPath(reference.Path);
        // Host registers the immutable manifest separately from the native-owned stage directories.
        if (context.HashReference(reference.Path, "input") != reference.Sha256)
            throw new InvalidOperationException("Performance manifest differs from its registered host reference.");
        var manifest = PerformanceJson.LoadRegistered<Manifest>(workspace, reference, "input", 65_536).Value;
        _ = VersionIdentity(manifest.Directory);
        if (manifest.SchemaVersion != ManifestSchema || manifest.Task != context.TaskId
            || reference.Path != manifest.Directory + "/" + ManifestName
            || requireCurrentBuild && (manifest.HostPolicySha256 != HostPolicyIdentity.Fingerprint(context) || manifest.RuntimeBuildSha256 != buildSha256))
            throw new InvalidOperationException("Manifest identity, task, host policy or build changed; initialize a new version with retained ancestry.");
        return manifest;
    }

    Inputs ReadInputs(FileIdentity reference)
    {
        var recipe = Registered<Recipe>(reference, "input", 262_144, PerformanceRequests.ValidateRecipeShape);
        Mixer.ValidateRecipe(recipe);
        var rig = Registered<Rig>(recipe.Rig, "input", 1_048_576);
        var sources = new List<LoadedSource>(recipe.Sources.Length);
        var grants = new List<InputAuthorization>();
        var declaredTracks = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var source in recipe.Sources)
        {
            PerformanceJson.ValidateIdentity(source.Track);
            if (!declaredTracks.Add(source.Track.Path)) throw new InvalidOperationException("Duplicate authorized performance track path.");
            if (source.Authorization is { } authorization)
            {
                // Open only the scoped private authorization before opening its performance source.
                PerformanceJson.ValidateIdentity(authorization);
                if (authorization.Path.Equals(source.Track.Path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Source and authorization must be distinct files.");
                var grant = ReadAuthorization(authorization, source.Track);
                var track = Registered<Track>(source.Track, "input");
                if (grant.Scope != RequiredScope(track.Kind))
                    throw new InvalidOperationException("Track kind differs from its admitted use scope.");
                grants.Add(grant);
                sources.Add(new LoadedSource(track, source.TimeMap));
            }
            else
            {
                var track = Registered<Track>(source.Track, "input");
                if (track.Kind != "authored")
                    throw new InvalidOperationException("Imported speech and capture tracks require current scoped authorization.");
                sources.Add(new LoadedSource(track, source.TimeMap));
            }
        }
        return new Inputs(recipe, rig, sources, grants);
    }

    InputAuthorization ReadAuthorization(FileIdentity reference, FileIdentity source, CancellationToken cancellation = default)
    {
        PerformanceJson.ValidateIdentity(reference);
        PerformanceJson.RequireMetadataPath(reference.Path);
        var registeredKind = context.RegisteredReferenceKind(reference.Path, reference.Sha256);
        if (registeredKind is not ("rights" or "consent"))
            throw new InvalidOperationException("Performance authorization must be a registered rights or consent reference.");
        context.VerifyBoundedReference(reference.Path, registeredKind, reference.Sha256, 65_536, cancellation);
        var value = PerformanceJson.LoadRegistered<InputAuthorization>(workspace, reference, registeredKind, 65_536,
            cancellation: cancellation).Value;
        if (value.SchemaVersion != "bubo-performance-input-authorization/v1" || value.Task != context.TaskId
            || value.Purpose != "model-to-performance" || value.Source != source || !value.Authorized)
            throw new InvalidOperationException("Performance source authorization does not bind the exact task, use and input.");
        var requiredKind = value.Scope switch
        {
            "capture-retarget" => "consent", "speech-animation" or "speech-analysis" or "rig-authoring" => "rights",
            _ => throw new InvalidOperationException("Unsupported performance source use scope.")
        };
        if (requiredKind != registeredKind)
            throw new InvalidOperationException("Performance authorization does not match its registered scope.");
        RequireUnexpired(value);
        return value;
    }

    static string RequiredScope(string kind) => kind switch
    {
        "capture" => "capture-retarget", "speech" => "speech-animation",
        _ => throw new InvalidOperationException("Imported source use scopes apply only to capture and speech.")
    };

    static void RequireUnexpired(InputAuthorization value)
    {
        if (value.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Performance source authorization expired.");
    }

    T Registered<T>(FileIdentity reference, string kind, int maximum = PerformanceJson.MaximumBytes,
        Action<JsonElement>? validateShape = null, CancellationToken cancellation = default)
    {
        PerformanceJson.ValidateIdentity(reference);
        PerformanceJson.RequireMetadataPath(reference.Path);
        if (context.HashReference(reference.Path, kind, cancellation, maximum) != reference.Sha256)
            throw new InvalidOperationException("Performance reference digest changed: " + reference.Path);
        return PerformanceJson.LoadRegistered<T>(workspace, reference, kind, maximum, validateShape, cancellation).Value;
    }

    void CheckFresh(Inputs inputs, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        context.ValidateFresh();
        foreach (var grant in inputs.Authorizations) RequireUnexpired(grant);
        cancellation.ThrowIfCancellationRequested();
    }

    (string Asset, string Version) VersionIdentity(string directory)
    {
        PerformanceJson.ValidatePath(directory);
        var root = ".hephaera/.cache/tasks/" + context.TaskId + "/model-to-performance/";
        if (!directory.StartsWith(root, StringComparison.Ordinal))
            throw new InvalidOperationException("Performance state must be scoped to the actual task.");
        var parts = directory[root.Length..].Split('/');
        if (parts.Length != 2 || parts.Any(part => !PerformanceRequests.Id().IsMatch(part)))
            throw new InvalidOperationException("Performance state requires exactly one named asset and version.");
        return (parts[0], parts[1]);
    }

    sealed record Inputs(Recipe Recipe, Rig Rig, IReadOnlyList<LoadedSource> Sources, IReadOnlyList<InputAuthorization> Authorizations);
}
