using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Application;

/// <summary>Applies exact audio operation limits before generic host reference validation.</summary>
public static class PerformanceAudioContext
{
    const int MetadataMaximum = 65_536;
    const int InstallationMaximum = 1_048_576;
    const int MapMaximum = 262_144;
    const int FaceMaximum = 16 * 1024 * 1024;

    public static HostExecutionContext Load(string root, string path, string operation, string requestPath,
        Func<string, Stream> openWave, CancellationToken cancellation)
        => Load(root, path, operation, requestPath, openWave, File.OpenRead, cancellation);

    internal static HostExecutionContext Load(string root, string path, string operation, string requestPath,
        Func<string, Stream> openWave, Func<string, Stream> openMetadata, CancellationToken cancellation)
    {
        var guard = new NativeFileCustody.WaveReferenceGuard();
        var audio = new HostExecutionContext.ReferenceVerification(PcmWave.MaximumBytes,
            file => IsWavePath(file) ? openWave(file) : openMetadata(file), IsPrivateWave)
        {
            VerifyOpenedFile = guard.Verify,
            OpenContextFile = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? NativeFileCustody.OpenSingleLinkInput : null
        };
        return HostExecutionContext.Load(root, path, audio, cancellation, context =>
        {
            if (context.InspectionOnly)
                throw new InvalidOperationException("Inspection-only context cannot execute an asset workflow");
            if (context.MediaOnly)
                throw new InvalidOperationException("Local-media context cannot execute an asset workflow or inspection");
            guard.PrivateWaves = NativeFileCustody.RegisteredPrivateWaves(context);
            var workspace = new Workspace(context.Root, context);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var registry = context.References.ToDictionary(reference => reference.Path, comparer);
            var bounds = new Dictionary<Bubo.Host.HostFileReference, long>();
            void Bound(FileIdentity identity, string kind, long maximumBytes)
            {
                PerformanceJson.ValidateIdentity(identity);
                RequireMetadataPath(identity.Path);
                if (!registry.TryGetValue(identity.Path, out var reference) || reference.Kind != kind || reference.Sha256 != identity.Sha256)
                    throw new InvalidOperationException("A matching registered performance metadata identity is required.");
                bounds[reference] = Math.Min(maximumBytes, bounds.GetValueOrDefault(reference, long.MaxValue));
            }

            RequireMetadataPath(requestPath);
            var sha = context.HashReference(requestPath, "input", cancellation, MetadataMaximum);
            var requestRef = new FileIdentity(requestPath, sha);
            Bound(requestRef, "input", MetadataMaximum);
            var request = PerformanceJson.LoadRegistered<PerformanceRequest>(workspace, requestRef, "input", MetadataMaximum,
                PerformanceRequests.ValidateShape, cancellation).Value;
            PerformanceRequests.Validate(request, operation);
            if (request.Speech is not null || request.Stream?.Profile == PerformanceService.Audio2FaceRegressionBackend)
                RequireLocalSpeechContext(context);
            void BoundSpeech(SpeechRequest speech)
            {
                RequireWaveReference(context, speech.Wav, "Audio2Face speech expects the exact authorized WAV take.");
                foreach (var (reference, kind, limit) in SpeechReferences(speech.Installation, speech.Map, speech.Authorization, speech.Terms))
                    Bound(reference, kind, limit);
                if (speech.Conditioning is { } conditioning)
                {
                    Bound(conditioning.Installation, "input", InstallationMaximum);
                    Bound(conditioning.Terms, "rights", MetadataMaximum);
                }
            }
            if (request.Speech is { } speech) BoundSpeech(speech);
            if (request.Stream is { } stream)
            {
                Bound(stream.Open, "input", MetadataMaximum);
                context.VerifyBoundedReference(stream.Open.Path, "input", stream.Open.Sha256, MetadataMaximum, cancellation);
                if (stream.Profile is null)
                {
                    var open = PerformanceJson.LoadRegistered<BufferedPerformanceOpen>(workspace, stream.Open, "input", MetadataMaximum,
                        cancellation: cancellation).Value;
                    Bound(open.Admission, "rights", MetadataMaximum);
                    Bound(open.Face, "input", FaceMaximum);
                    RequireWaveReference(context, open.Wav, "The selected buffered WAV differs from its registered input identity.");
                }
                else if (stream.Profile == PerformanceService.Audio2FaceRegressionBackend)
                {
                    var open = PerformanceJson.LoadRegistered<Audio2FaceLiveOpen>(workspace, stream.Open, "input", MetadataMaximum,
                        cancellation: cancellation).Value;
                    Bound(open.Admission, "rights", MetadataMaximum);
                    Bound(open.Rig, "input", InstallationMaximum);
                    BoundSpeech(open.Speech);
                }
                else throw new InvalidOperationException("Select a declared local performance stream profile.");
            }
            return audio with { MaximumVerifiedBytes = reference => bounds.TryGetValue(reference, out var limit) ? limit : null };
        });
    }

    internal static long RequireWaveReference(HostExecutionContext context, FileIdentity wave, string invalidSelection)
    {
        PerformanceJson.ValidateIdentity(wave);
        if (!IsWavePath(wave.Path))
            throw new InvalidOperationException(invalidSelection);
        return context.RegisteredReferenceByteLimit(wave.Path, "input", wave.Sha256, PcmWave.MaximumBytes);
    }

    internal static void RequireLocalSpeechContext(HostExecutionContext context)
    {
        if (context.Pipeline != "LOCAL" || !context.HasExplicitMediaStateRoot)
            throw new InvalidOperationException("Audio2Face speech requires an explicit full-art LOCAL media policy and shared media state.");
    }

    public static HostExecutionContext.ReferenceVerification WaveVerification(Func<string, Stream> openWave) =>
        new(PcmWave.MaximumBytes, file => IsWavePath(file) ? openWave(file) : File.OpenRead(file),
            IsPrivateWave);

    internal static HostExecutionContext GuardMetadata(HostExecutionContext context)
    {
        if (context.HasReferenceOpenValidation<NativeFileCustody.WaveReferenceGuard>()) return context;
        var privateWaves = NativeFileCustody.RegisteredPrivateWaves(context);
        return privateWaves.Length == 0 ? context : context.WithReferenceOpenValidation(
            new NativeFileCustody.WaveReferenceGuard { PrivateWaves = privateWaves }.Verify);
    }

    public static HostExecutionContext EnsureWaveCustody(HostExecutionContext context, CancellationToken cancellation,
        Func<string, Stream>? openWave = null, IReadOnlyDictionary<FileIdentity, long>? metadata = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long? MetadataLimit(Bubo.Host.HostFileReference reference) => metadata?.Where(pair =>
            pair.Key.Sha256 == reference.Sha256 && pair.Key.Path.Equals(reference.Path, comparison)).Select(pair => (long?)pair.Value).Min();
        var needsDeferral = context.References.Any(reference => IsPrivateWave(reference)
            && !context.IsDeferredReference(reference.Path, reference.Kind, reference.Sha256));
        var needsBounds = metadata is not null && context.References.Any(reference =>
            MetadataLimit(reference) is long bound
            && context.RegisteredReferenceByteLimit(reference.Path, reference.Kind, reference.Sha256, long.MaxValue) > bound);
        var privateWaves = NativeFileCustody.RegisteredPrivateWaves(context);
        var needsAliasCheck = privateWaves.Length > 0 && !context.HasReferenceOpenValidation<NativeFileCustody.WaveReferenceGuard>();
        if (!needsDeferral && !needsBounds && !needsAliasCheck) return context;
        var guard = needsAliasCheck ? new NativeFileCustody.WaveReferenceGuard { PrivateWaves = privateWaves } : null;
        var verification = WaveVerification(openWave ?? OpenDefaultWave) with
        {
            MaximumVerifiedBytes = MetadataLimit,
            VerifyOpenedFile = guard is null ? null : guard.Verify,
            OpenContextFile = guard is null ? null : NativeFileCustody.OpenSingleLinkInput
        };
        return context.WithDeferredReferences(verification, cancellation);
    }

    static Stream OpenDefaultWave(string file) => OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
        ? NativeFileCustody.OpenSingleLinkInput(file) : File.OpenRead(file);

    public static IReadOnlyDictionary<FileIdentity, long> SpeechMetadataBounds(FileIdentity installation, FileIdentity map,
        FileIdentity authorization, FileIdentity terms, FileIdentity? liveAdmission = null,
        SpeechDispatchMetadata? dispatch = null, FileIdentity? admittedRig = null, Audio2EmotionConditioning? conditioning = null)
    {
        var bounds = new Dictionary<FileIdentity, long>();
        foreach (var (reference, _, limit) in SpeechReferences(installation, map, authorization, terms))
            Bound(reference, limit);
        Bound(liveAdmission, MetadataMaximum);
        Bound(dispatch?.Request, MetadataMaximum);
        Bound(dispatch?.LiveOpen, MetadataMaximum);
        Bound(dispatch?.LiveRig, InstallationMaximum);
        Bound(admittedRig, InstallationMaximum);
        Bound(conditioning?.Installation, InstallationMaximum);
        Bound(conditioning?.Terms, MetadataMaximum);
        return bounds;

        void Bound(FileIdentity? reference, long limit)
        {
            if (reference is not null)
                bounds[reference] = Math.Min(limit, bounds.GetValueOrDefault(reference, long.MaxValue));
        }
    }

    public static FileIdentity ReadSpeechAdmissionRig(HostExecutionContext context, SpeechNativeInput input,
        FileIdentity admission, CancellationToken cancellation)
    {
        var scope = GuardMetadata(context);
        var workspace = new Workspace(scope.Root, scope);
        RequireMetadataPath(admission.Path);
        var decision = PerformanceJson.LoadRegistered<Audio2FaceLiveAdmission>(workspace, admission, "rights",
            MetadataMaximum, cancellation: cancellation).Value;
        var selected = new SpeechRequest(input.Wav, input.Authorization, input.InstallationRef, input.Terms,
            input.Map, input.Clock, input.PlayableStart, input.PlayableEnd);
        if (decision.SchemaVersion != "bubo-audio2face-live-admission/v1" || decision.Task != scope.TaskId
            || decision.Purpose != "model-to-performance-audio2face-live" || !decision.Authorized
            || decision.Speech.Conditioning is not null
            || decision.Speech.Backend is not (null or PerformanceService.Audio2FaceRegressionBackend)
            || (decision.Speech with { Backend = null }) != selected
            || decision.ExpiresAt <= DateTimeOffset.UtcNow
            || input.DispatchMetadata?.LiveRig is { } declared && decision.Rig != declared)
            throw new InvalidOperationException("The live speech admission must bind the exact selected take and rig.");
        PerformanceJson.ValidateIdentity(decision.Rig);
        RequireMetadataPath(decision.Rig.Path);
        _ = scope.RegisteredReferenceByteLimit(decision.Rig.Path, "input", decision.Rig.Sha256, InstallationMaximum);
        return decision.Rig;
    }

    static IEnumerable<(FileIdentity Reference, string Kind, long Limit)> SpeechReferences(FileIdentity installation,
        FileIdentity map, FileIdentity authorization, FileIdentity terms)
    {
        yield return (installation, "input", InstallationMaximum);
        yield return (map, "input", MapMaximum);
        yield return (authorization, "rights", MetadataMaximum);
        yield return (terms, "rights", MetadataMaximum);
    }

    static bool IsPrivateWave(Bubo.Host.HostFileReference reference) => reference.Kind == "input" && IsWavePath(reference.Path);

    static bool IsWavePath(string path) => path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    static void RequireMetadataPath(string path)
    {
        if (IsWavePath(path)) throw new InvalidOperationException("A private WAV cannot be selected as performance metadata.");
    }
}
