using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed record SpeechRequest(FileIdentity Wav, FileIdentity Authorization, FileIdentity Installation,
    FileIdentity Terms, FileIdentity Map, Clock Clock, Tick PlayableStart, Tick PlayableEnd)
{
    public string? Backend { get; init; }
    public Audio2EmotionConditioning? Conditioning { get; init; }
}

public sealed record Audio2EmotionConditioning(string Profile, FileIdentity Installation, FileIdentity Terms);

public sealed record Audio2EmotionInstallation(string SchemaVersion, string ReleaseRevision, string SdkRevision, string Target,
    string ToolRoot, FileIdentity Model, FileIdentity SourceNetwork, FileIdentity License, FileIdentity[] Files);

public sealed record Audio2EmotionTerms(string SchemaVersion, string Task, string Purpose, string ReleaseRevision,
    FileIdentity Installation, FileIdentity ConditioningInstallation, FileIdentity Model, FileIdentity SourceNetwork,
    FileIdentity License, FileIdentity Wav,
    Tick PlayableStart, Tick PlayableEnd, DateTimeOffset ExpiresAt, bool Authorized);

public sealed record Audio2EmotionNativeInput(Audio2EmotionConditioning Selection, Audio2EmotionInstallation Installation);

public sealed record SpeechInstallation(string SchemaVersion, string SdkRevision, string Target, string Profile,
    string ModelId, string ToolRoot, FileIdentity Worker, FileIdentity Model, FileIdentity[] Files, int SamplingRate)
{
    public int? IdentityIndex { get; init; }
    public FrameRate? Cadence { get; init; }
}

public sealed record SpeechTerms(string SchemaVersion, string Task, string Purpose, FileIdentity Installation,
    string ModelId, DateTimeOffset ExpiresAt, bool Authorized, int MaximumAttempts);

public sealed record SpeechDispatchMetadata(FileIdentity Request, FileIdentity? LiveOpen = null, FileIdentity? LiveRig = null);

public sealed record SpeechNativeInput(string Attempt, SpeechInstallation Installation, FileIdentity InstallationRef,
    FileIdentity Terms, FileIdentity Wav, FileIdentity Authorization, FileIdentity Map, Audio2FaceMap Mapping,
    Clock Clock, Tick PlayableStart, Tick PlayableEnd, int MaximumAttempts)
{
    public FileIdentity? LiveAdmission { get; init; }
    public SpeechDispatchMetadata? DispatchMetadata { get; init; }
    public DateTimeOffset? LaunchDeadline { get; init; }
    public Audio2EmotionNativeInput? Conditioning { get; init; }

    public SpeechNativeInput BindRegisteredSelection(Workspace workspace, CancellationToken cancellation)
    {
        var host = workspace.HostContext ?? throw new InvalidOperationException("Speech requires protected host context.");
        host.VerifyContextIdentity(cancellation);
        var installation = ReadMetadata<SpeechInstallation>(workspace, host, InstallationRef, "input", 1_048_576, cancellation);
        if (installation.SchemaVersion != "bubo-audio2face-installation/v1" || installation.SdkRevision != PerformanceService.SdkRevision
            || installation.Profile is not ("regression" or "diffusion") || !PerformanceRequests.Id().IsMatch(installation.ModelId)
            || installation.SamplingRate is < 8000 or > 96000 || installation.Files is null || Installation.Files is null
            || (installation with { Files = Installation.Files }) != Installation || !installation.Files.SequenceEqual(Installation.Files))
            throw new InvalidOperationException("The supplied speech installation differs from its exact registered descriptor.");
        PerformanceService.ValidateSpeechProfile(installation);
        var mapping = ReadMetadata<Audio2FaceMap>(workspace, host, Map, "input", 262_144, cancellation);
        if (mapping.Bindings is null || Mapping.Bindings is null
            || (mapping with { Bindings = Mapping.Bindings }) != Mapping || !mapping.Bindings.SequenceEqual(Mapping.Bindings))
            throw new InvalidOperationException("The supplied speech mapping differs from its exact registered descriptor.");
        Audio2FaceTrack.ValidateMap(mapping, Clock, installation.Cadence ?? new FrameRate(60, 1));
        return this with { Installation = installation, Mapping = mapping };
    }

    public void RevalidateAuthority(Workspace workspace, CancellationToken cancellation) =>
        _ = BindAuthority(workspace, cancellation);

    public Action<CancellationToken> BindAuthority(Workspace workspace, CancellationToken cancellation, Action? additional = null)
        => BindAuthority(workspace, cancellation, additional, out _);

    public Action<CancellationToken> BindAuthority(Workspace workspace, CancellationToken cancellation, Action? additional,
        out DateTimeOffset validUntil, TimeProvider? time = null)
        => BindAuthority(workspace, cancellation, additional, out validUntil, out _, time);

    internal Action<CancellationToken> BindAuthority(Workspace workspace, CancellationToken cancellation, Action? additional,
        out DateTimeOffset validUntil, out Audio2EmotionNativeInput? boundConditioning, TimeProvider? time = null)
    {
        var host = workspace.HostContext ?? throw new InvalidOperationException("Speech requires protected host context.");
        host.VerifyContextIdentity(cancellation);
        if (host.Pipeline != "LOCAL" || !host.HasExplicitMediaStateRoot)
            throw new InvalidOperationException("Speech requires an explicit LOCAL policy and shared media state.");
        if (Conditioning is not null && (LiveAdmission is not null || DispatchMetadata?.LiveOpen is not null))
            throw new InvalidOperationException("Internal Audio2Emotion conditioning is only available for offline speech.");
        var grant = ReadMetadata<InputAuthorization>(workspace, host, Authorization, "rights", 65_536, cancellation);
        var terms = ReadMetadata<SpeechTerms>(workspace, host, Terms, "rights", 65_536, cancellation);
        if (grant.SchemaVersion != "bubo-performance-input-authorization/v1" || grant.Task != host.TaskId
            || grant.Scope != "speech-analysis" || grant.Purpose != "model-to-performance" || grant.Source != Wav
            || !grant.Authorized)
            throw new InvalidOperationException("Current speech-analysis authority must bind the exact WAV take.");
        if (terms.SchemaVersion != "bubo-audio2face-terms/v1" || terms.Task != host.TaskId
            || terms.Purpose != "local-audio2face-inference" || terms.Installation != InstallationRef
            || terms.ModelId != Installation.ModelId || terms.MaximumAttempts != MaximumAttempts || MaximumAttempts is < 1 or > 16
            || !terms.Authorized)
            throw new InvalidOperationException("Current Audio2Face terms must bind the exact installed model.");
        time ??= TimeProvider.System;
        var request = new SpeechRequest(Wav, Authorization, InstallationRef, Terms, Map, Clock, PlayableStart, PlayableEnd)
            { Conditioning = Conditioning?.Selection };
        var (conditioned, conditioningExpiry) = PerformanceService.AdmitConditioning(workspace, request, Installation,
            time.GetUtcNow(), cancellation);
        if (conditioned is { } accepted && Conditioning is { Installation: var supplied }
            && (supplied.Files is null || (accepted.Installation with { Files = supplied.Files }) != supplied
                || !accepted.Installation.Files.SequenceEqual(supplied.Files)))
            throw new InvalidOperationException("The supplied conditioning installation differs from its exact registered descriptor.");
        boundConditioning = conditioned;
        var expiresAt = grant.ExpiresAt < terms.ExpiresAt ? grant.ExpiresAt : terms.ExpiresAt;
        if (conditioningExpiry is { } expiry && expiry < expiresAt) expiresAt = expiry;
        if (LaunchDeadline is DateTimeOffset deadline && deadline < expiresAt) expiresAt = deadline;
        validUntil = expiresAt;
        void RequireCurrent(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (expiresAt <= time.GetUtcNow())
                throw new InvalidOperationException("Audio2Face speech-analysis authority or installation terms expired.");
        }
        void Verify(CancellationToken token)
        {
            RequireCurrent(token);
            host.VerifyContextIdentity(token);
            foreach (var policy in host.References.Where(reference => reference.Kind == "policy"))
                host.VerifyBoundedReference(policy.Path, policy.Kind, policy.Sha256, 1_048_576, token);
            host.VerifyBoundedReference(Authorization.Path, "rights", Authorization.Sha256, 65_536, token);
            host.VerifyBoundedReference(Terms.Path, "rights", Terms.Sha256, 65_536, token);
            if (conditioned is { Selection: var selected })
            {
                host.VerifyBoundedReference(selected.Terms.Path, "rights", selected.Terms.Sha256, 65_536, token);
                host.VerifyBoundedReference(selected.Installation.Path, "input", selected.Installation.Sha256, 1_048_576, token);
            }
            additional?.Invoke();
            RequireCurrent(token);
        }
        Verify(cancellation);
        return Verify;
    }

    internal static T ReadMetadata<T>(Workspace workspace, Bubo.Host.HostExecutionContext host, FileIdentity reference,
        string kind, int maximum, CancellationToken cancellation)
    {
        PerformanceJson.ValidateIdentity(reference);
        if (reference.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A private WAV cannot be used as speech metadata.");
        host.VerifyBoundedReference(reference.Path, kind, reference.Sha256, maximum, cancellation);
        return PerformanceJson.LoadRegistered<T>(workspace, reference, kind, maximum, cancellation: cancellation).Value;
    }
}

public enum Audio2FacePacketKind { Open, Frames, Complete }

public sealed record Audio2FaceLiveWorker(DecodedWave PlayableAudio, int ProviderSampleCount,
    string PacketDirectory, Task Completion,
    Func<Audio2FacePacketKind, int, CancellationToken, Task<byte[]?>> ReadPacket,
    Func<int, CancellationToken, Task> VerifyClosedPackets)
{
    public Task<GpuGuardianOutcome?>? GuardianOutcome { get; init; }
    public Action<CancellationToken>? VerifyStoppedPackets { get; init; }
}

public interface IPerformanceSpeech
{
    void VerifyExistingInstallation(SpeechInstallation installation, CancellationToken cancellation) =>
        throw new InvalidOperationException("Offline Audio2Face installation registration is unavailable.");

    Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation);

    Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        revalidate();
        return Generate(input, reserve, cancellation);
    }

    Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation) => throw new PlatformNotSupportedException("Incremental Audio2Face is unavailable.");

    Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken stopRequested, CancellationToken cancellation) => StartLive(input, revalidate, reserve, cancellation);
}
