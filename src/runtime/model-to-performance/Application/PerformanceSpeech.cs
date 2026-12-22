using System.Text.Json.Nodes;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    internal const string SdkRevision = "1ca0f02535ed774f5dbcd724a31cd486368dc783";
    internal TimeProvider SpeechTime { get; init; } = TimeProvider.System;
    internal const string ConditioningProfile = "audio2emotion-v2.2";
    internal const string ConditioningRelease = "ce1358310179ed7f6b6ea63fe4fa9de5694c1b87";
    const string ConditioningSourceNetwork = "92eab06c234b78ee3d5efe4762d0ac198cf39e085f942fe8e1065120e3d411b7";
    static readonly string[] ConditioningFiles = ["LICENSE", "model.json", "model_config.json", "network_info.json", "network.onnx", "network.trt"];
    internal static ReadOnlySpan<string> ConditioningInventoryNames => ConditioningFiles;
    sealed record AdmittedSpeech(SpeechNativeInput Input, DateTimeOffset ExpiresAt,
        Action<CancellationToken> Revalidate, Action<CancellationToken> VerifyPlaybackAuthority,
        Func<CancellationToken, Task> Reserve, Func<FileIdentity?> VerifyIssuedClaim)
    {
        internal FileIdentity VerifyClaim() => VerifyIssuedClaim()
            ?? throw new InvalidOperationException("Audio2Face output requires the original attempt reservation.");
    }

    async Task<object> GenerateSpeech(PerformanceRequest request, FileIdentity requestReference, CancellationToken cancellation)
    {
        var selection = request.Speech!;
        var admitted = AdmitSpeech(selection, request.RequestId, new SpeechDispatchMetadata(requestReference), cancellation);
        var input = admitted.Input;
        using var conditioningDeadline = input.Conditioning is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (conditioningDeadline is not null)
        {
            var remaining = admitted.ExpiresAt - SpeechTime.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Audio2Emotion conditioning authority expired before speech.");
            if (remaining <= TimeSpan.FromMilliseconds(uint.MaxValue - 1))
                conditioningDeadline.CancelAfter(remaining);
            cancellation = conditioningDeadline.Token;
        }
        var projection = await speech.Generate(input, () => admitted.VerifyPlaybackAuthority(cancellation), admitted.Reserve, cancellation);
        admitted.Revalidate(cancellation);
        var claim = admitted.VerifyClaim();
        var track = PerformanceJson.Write(workspace, input.Attempt + "/speech-track.json", projection.Track);
        var provisional = PerformanceJson.Write(workspace, input.Attempt + "/receipt.pending.json", new
        {
            schemaVersion = "bubo-performance-speech/v1", backend = selection.Backend ?? Audio2FaceRegressionBackend, installation = selection.Installation,
            model = input.Installation.Model, input.Installation.IdentityIndex, sdkRevision = input.Installation.SdkRevision,
            conditioning = input.Conditioning is { } chosen
                ? new { chosen.Selection.Profile, releaseRevision = ConditioningRelease, chosen.Selection.Installation,
                    chosen.Installation.Model, chosen.Installation.SourceNetwork, chosen.Selection.Terms }
                : null,
            runtimeBuildSha256 = buildSha256, original = selection.Wav,
            authorization = selection.Authorization, terms = selection.Terms, claim,
            selection.PlayableStart, selection.PlayableEnd, selection.Clock, selection.Map, track, projection.Callbacks, projection.ProviderRate,
            projection.FrameCount, projection.FrameRate, firstCallback = new Tick(projection.FirstCallback),
            finalCallbackEnd = new Tick(projection.FinalCallbackEnd), projection.UnmappedNames, resampler = "centered-hann-sinc-v1",
            filterDelay = new Tick(0), timingQualification = "needs-reviewed-visible-event-measurement"
        });
        var evidence = PublishProviderReceipt(provisional, input.Attempt, () =>
        {
            admitted.VerifyPlaybackAuthority(cancellation);
            _ = admitted.VerifyClaim();
        }, cancellation);
        return new { operation = "speech", stage = "inferred-track", track, evidence, qualified = false };
    }

    FileIdentity PublishProviderReceipt(FileIdentity pending, string attempt, Action verifyAuthorityAndClaim,
        CancellationToken cancellation)
    {
        const int maximumReceiptBytes = 2_097_152;
        var published = new FileIdentity(attempt + "/receipt.json", pending.Sha256);
        verifyAuthorityAndClaim();
        _ = PerformanceJson.Load<JsonObject>(workspace, pending, maximumReceiptBytes, cancellation: cancellation);
        File.Move(workspace.Resolve(pending.Path), workspace.ResolveWrite(published.Path));
        try
        {
            verifyAuthorityAndClaim();
            _ = PerformanceJson.Load<JsonObject>(workspace, published, maximumReceiptBytes, cancellation: cancellation);
            verifyAuthorityAndClaim();
            return published;
        }
        catch (Exception failure)
        {
            try
            {
                // Only the exact receipt we wrote may return to staging. A conflicting
                // file or a failure during retirement must keep the original error intact.
                _ = PerformanceJson.Load<JsonObject>(workspace, published, maximumReceiptBytes);
                File.Move(workspace.Resolve(published.Path), workspace.ResolveWrite(pending.Path));
            }
            catch (Exception retirement)
            {
                failure.Data["bubo-provider-receipt-retirement-failure"] = retirement.GetType().Name;
            }
            throw;
        }
    }

    AdmittedSpeech AdmitSpeech(SpeechRequest selection, string requestId, SpeechDispatchMetadata dispatch, CancellationToken cancellation,
        Action<CancellationToken>? verifyAdditionalAuthority = null, FileIdentity? liveAdmission = null)
    {
        PerformanceAudioContext.RequireLocalSpeechContext(context);
        Timeline.ValidateClock(selection.Clock);
        if (selection.PlayableStart.Value < 0 || selection.PlayableEnd.Value <= selection.PlayableStart.Value
            || selection.PlayableEnd.Value - selection.PlayableStart.Value != selection.Clock.Length.Value)
            throw new InvalidOperationException("Speech playable sample interval must match its declared master clock.");
        PerformanceAudioContext.RequireWaveReference(context, selection.Wav, "Audio2Face speech expects the exact authorized WAV take.");
        var grant = ReadAuthorization(selection.Authorization, selection.Wav, cancellation);
        if (grant.Scope != "speech-analysis")
            throw new InvalidOperationException("Audio2Face requires current speech-analysis rights for the exact WAV take.");
        var (install, terms) = ReadSpeechInstallation(selection.Installation, selection.Terms,
            selection.Backend ?? Audio2FaceRegressionBackend, cancellation);
        var (conditioning, conditioningExpiry) = AdmitConditioning(workspace, selection, install, SpeechTime.GetUtcNow(), cancellation);
        var mapping = Registered<Audio2FaceMap>(selection.Map, "input", 262_144, cancellation: cancellation);
        Audio2FaceTrack.ValidateMap(mapping, selection.Clock, install.Cadence ?? new FrameRate(60, 1));
        var audioContext = PerformanceAudioContext.EnsureWaveCustody(context, cancellation, metadata:
            PerformanceAudioContext.SpeechMetadataBounds(selection.Installation, selection.Map, selection.Authorization,
                selection.Terms, liveAdmission, dispatch, conditioning: selection.Conditioning));
        void CheckRights(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var now = SpeechTime.GetUtcNow();
            if (grant.ExpiresAt <= now)
                throw new InvalidOperationException("The performance source authorization expired.");
            if (terms.ExpiresAt <= now)
                throw new InvalidOperationException("Audio2Face installation authorization expired.");
            if (conditioningExpiry <= now)
                throw new InvalidOperationException("Audio2Emotion conditioning authorization expired.");
        }
        void Fresh(CancellationToken token)
        {
            VerifyPlaybackAuthority(token);
            audioContext.VerifyBoundedReference(selection.Wav.Path, "input", selection.Wav.Sha256, PcmWave.MaximumBytes,
                token, minimumBytes: 44, beforeBody: () => VerifyPlaybackAuthority(token));
            VerifyPlaybackAuthority(token);
            audioContext.ValidateFresh(token);
            VerifyPlaybackAuthority(token);
        }
        void VerifyPlaybackAuthority(CancellationToken token)
        {
            CheckRights(token);
            audioContext.VerifyContextIdentity(token);
            foreach (var policy in audioContext.References.Where(reference => reference.Kind == "policy"))
                audioContext.VerifyBoundedReference(policy.Path, policy.Kind, policy.Sha256, 1_048_576, token);
            audioContext.VerifyBoundedReference(selection.Authorization.Path, "rights", selection.Authorization.Sha256, 65_536, token);
            audioContext.VerifyBoundedReference(selection.Terms.Path, "rights", selection.Terms.Sha256, 65_536, token);
            if (selection.Conditioning is { } chosen)
            {
                audioContext.VerifyBoundedReference(chosen.Terms.Path, "rights", chosen.Terms.Sha256, 65_536, token);
                audioContext.VerifyBoundedReference(chosen.Installation.Path, "input", chosen.Installation.Sha256, 1_048_576, token);
            }
            CheckRights(token);
            verifyAdditionalAuthority?.Invoke(token);
            CheckRights(token);
        }
        Fresh(cancellation);
        var id = Guid.NewGuid().ToString("N");
        var attempt = context.StateRoot + "/audio2face/attempts/" + id;
        var claims = context.MediaStateRoot + "/model-to-performance/audio2face/" + selection.Wav.Sha256;
        var input = new SpeechNativeInput(attempt, install, selection.Installation, selection.Terms, selection.Wav,
            selection.Authorization, selection.Map, mapping, selection.Clock, selection.PlayableStart, selection.PlayableEnd,
            terms.MaximumAttempts) { LiveAdmission = liveAdmission, DispatchMetadata = dispatch, Conditioning = conditioning };
        var reservationWrite = new object();
        FileIdentity? reserved = null;
        Task Reserve(CancellationToken providerCancellation)
        {
            using var reservationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, providerCancellation);
            var token = reservationCancellation.Token;
            Fresh(token);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(workspace.ResolveWrite(claims));
            using var ownership = workspace.Lock(claims + "/claim.lock");
            token.ThrowIfCancellationRequested();
            lock (reservationWrite)
                if (reserved is not null) throw new InvalidOperationException("This Audio2Face attempt already has a reservation.");
            var allowance = claims + "/allowance.json";
            if (!File.Exists(workspace.Resolve(allowance)))
                _ = PerformanceJson.Write(workspace, allowance, input.MaximumAttempts);
            var original = PerformanceJson.Load<int>(workspace, allowance, 256).Value;
            if (original is < 1 or > 16 || Directory.EnumerateFiles(workspace.Resolve(claims), "claim-*.json")
                    .Take(Math.Min(original, input.MaximumAttempts)).Count() >= Math.Min(original, input.MaximumAttempts))
                throw new InvalidOperationException("The immutable Audio2Face attempt allowance for this source is exhausted.");
            VerifyPlaybackAuthority(token);
            lock (reservationWrite)
            {
                token.ThrowIfCancellationRequested();
                reserved = PerformanceJson.Write(workspace, claims + "/claim-" + id + ".json", new
                {
                    task = context.TaskId, attempt, RequestId = requestId, selection.Wav, selection.Installation, selection.Terms,
                    conditioning = selection.Conditioning,
                    runtimeBuildSha256 = buildSha256, reservedAt = DateTimeOffset.UtcNow
                });
            }
            return Task.CompletedTask;
        }
        FileIdentity? VerifyIssuedClaim()
        {
            FileIdentity? claim;
            lock (reservationWrite) claim = reserved;
            if (claim is not null) _ = PerformanceJson.Load<JsonObject>(workspace, claim, 65_536);
            return claim;
        }
        var expiresAt = grant.ExpiresAt < terms.ExpiresAt ? grant.ExpiresAt : terms.ExpiresAt;
        if (conditioningExpiry is { } expiry && expiry < expiresAt) expiresAt = expiry;
        return new AdmittedSpeech(input, expiresAt,
            Fresh, VerifyPlaybackAuthority, Reserve, VerifyIssuedClaim);
    }

    internal static (Audio2EmotionNativeInput? Input, DateTimeOffset? ExpiresAt) AdmitConditioning(Workspace workspace,
        SpeechRequest speech, SpeechInstallation audio2Face, DateTimeOffset now, CancellationToken cancellation)
    {
        if (speech.Conditioning is not { } selection) return (null, null);
        var host = workspace.HostContext ?? throw new InvalidOperationException("Conditioning requires protected host context.");
        if (selection.Profile != ConditioningProfile)
            throw new InvalidOperationException("Select the exact optional Audio2Emotion v2.2 internal conditioning profile.");
        if (audio2Face.SdkRevision != SdkRevision || audio2Face.Target is not ("win-x64" or "linux-x64"))
            throw new InvalidOperationException("Audio2Emotion conditioning requires the pinned Audio2Face SDK and a supported x64 target.");
        var installation = SpeechNativeInput.ReadMetadata<Audio2EmotionInstallation>(workspace, host, selection.Installation,
            "input", 1_048_576, cancellation);
        PerformanceJson.ValidateIdentity(installation.Model);
        PerformanceJson.ValidateIdentity(installation.License);
        PerformanceJson.ValidatePath(installation.ToolRoot);
        var modelFolder = installation.ToolRoot + "/";
        var speechFolder = audio2Face.ToolRoot + "/";
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (modelFolder.StartsWith(speechFolder, pathComparison) || speechFolder.StartsWith(modelFolder, pathComparison))
            throw new InvalidOperationException("Audio2Emotion conditioning requires its own closed tool directory.");
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ConditioningInventoryNames) missing.Add(modelFolder + file);
        const string invalidInventory = "Audio2Emotion conditioning requires the six unique canonical files of its closed installation.";
        if (installation.Files is null || installation.Files.Length != missing.Count)
            throw new InvalidOperationException(invalidInventory);
        foreach (var file in installation.Files)
        {
            if (file is null || !Mixer.IsDigest(file.Sha256) || !missing.Remove(file.Path))
                throw new InvalidOperationException(invalidInventory);
        }
        if (installation.SchemaVersion != "bubo-audio2emotion-installation/v1" || installation.SdkRevision != SdkRevision
            || installation.ReleaseRevision != ConditioningRelease || installation.Target != audio2Face.Target
            || installation.Model.Path != modelFolder + "model.json"
            || installation.SourceNetwork != new FileIdentity(modelFolder + "network.onnx", ConditioningSourceNetwork)
            || installation.License.Path != modelFolder + "LICENSE"
            || !new[] { installation.Model, installation.SourceNetwork, installation.License }
                .All(installation.Files.Contains))
            throw new InvalidOperationException("Audio2Emotion v2.2 requires the exact source network and local model in its separate closed installation.");

        var terms = SpeechNativeInput.ReadMetadata<Audio2EmotionTerms>(workspace, host, selection.Terms, "rights", 65_536, cancellation);
        if (terms.SchemaVersion != "bubo-audio2emotion-terms/v1" || terms.Task != host.TaskId
            || terms.Purpose != "offline-audio2face-internal-conditioning" || terms.ReleaseRevision != ConditioningRelease
            || terms.Installation != speech.Installation || terms.ConditioningInstallation != selection.Installation
            || terms.Model != installation.Model || terms.SourceNetwork != installation.SourceNetwork || terms.License != installation.License
            || terms.Wav != speech.Wav || terms.PlayableStart != speech.PlayableStart || terms.PlayableEnd != speech.PlayableEnd
            || !terms.Authorized || terms.ExpiresAt <= now)
            throw new InvalidOperationException("Current Audio2Emotion v2.2 terms must authorize this exact installation, model and playable take for offline facial animation.");
        return (new Audio2EmotionNativeInput(selection, installation), terms.ExpiresAt);
    }

    (SpeechInstallation Installation, SpeechTerms Terms) ReadSpeechInstallation(FileIdentity installation, FileIdentity termsRef,
        string backend, CancellationToken cancellation)
    {
        var profile = backend switch
        {
            Audio2FaceRegressionBackend => "regression",
            Audio2FaceDiffusionBackend => "diffusion",
            _ => throw new InvalidOperationException("Select an explicitly supported Audio2Face backend.")
        };
        var install = Registered<SpeechInstallation>(installation, "input", 1_048_576, cancellation: cancellation);
        if (install.SchemaVersion != "bubo-audio2face-installation/v1" || install.SdkRevision != SdkRevision
            || install.Profile != profile || !PerformanceRequests.Id().IsMatch(install.ModelId)
            || install.SamplingRate is < 8000 or > 96000)
            throw new InvalidOperationException("Select an explicitly registered exact pinned Audio2Face installation for this profile.");
        ValidateSpeechProfile(install);
        var terms = Registered<SpeechTerms>(termsRef, "rights", 65_536, cancellation: cancellation);
        if (terms.SchemaVersion != "bubo-audio2face-terms/v1" || terms.Installation != installation
            || terms.Task != context.TaskId || terms.ModelId != install.ModelId || !terms.Authorized
            || terms.Purpose != "local-audio2face-inference" || terms.MaximumAttempts is < 1 or > 16
            || terms.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Current model and SDK terms must cover the exact selection and finite attempt budget.");
        return (install, terms);
    }

    internal static void ValidateSpeechProfile(SpeechInstallation install)
    {
        if (install.Profile == "diffusion")
        {
            if (install.IdentityIndex is not (>= 0 and <= 2) || install.Cadence is not { } cadence)
                throw new InvalidOperationException("Audio2Face diffusion requires the selected identity and exact provider cadence.");
            Audio2FaceTrack.ValidateCadence(cadence);
        }
        else if (install.IdentityIndex is not null || install.Cadence is not null)
            throw new InvalidOperationException("Audio2Face regression uses the existing 60 Hz profile and has no diffusion selection.");
    }
}
