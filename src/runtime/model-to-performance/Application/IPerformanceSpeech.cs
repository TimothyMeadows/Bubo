using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed record SpeechRequest(FileIdentity Wav, FileIdentity Authorization, FileIdentity Installation,
    FileIdentity Terms, FileIdentity Map, Clock Clock, Tick PlayableStart, Tick PlayableEnd);

public sealed record SpeechInstallation(string SchemaVersion, string SdkRevision, string Target, string Profile,
    string ModelId, string ToolRoot, FileIdentity Worker, FileIdentity Model, FileIdentity[] Files, int SamplingRate);

public sealed record SpeechTerms(string SchemaVersion, string Task, string Purpose, FileIdentity Installation,
    string ModelId, DateTimeOffset ExpiresAt, bool Authorized, int MaximumAttempts);

public sealed record SpeechNativeInput(string Attempt, SpeechInstallation Installation, FileIdentity InstallationRef,
    FileIdentity Terms, FileIdentity Wav, FileIdentity Authorization, FileIdentity Map, Audio2FaceMap Mapping,
    Clock Clock, Tick PlayableStart, Tick PlayableEnd, int MaximumAttempts)
{
    public void RevalidateAuthority(Workspace workspace, CancellationToken cancellation)
    {
        var host = workspace.HostContext ?? throw new InvalidOperationException("Speech requires protected host context.");
        host.VerifyContextIdentity(cancellation);
        if (host.Pipeline != "LOCAL" || !host.HasExplicitMediaStateRoot)
            throw new InvalidOperationException("Speech requires an explicit LOCAL policy and shared media state.");
        foreach (var policy in host.References.Where(reference => reference.Kind == "policy"))
            host.VerifyBoundedReference(policy.Path, policy.Kind, policy.Sha256, 1_048_576, cancellation);
        host.VerifyBoundedReference(Authorization.Path, "rights", Authorization.Sha256, 65_536, cancellation);
        host.VerifyBoundedReference(Terms.Path, "rights", Terms.Sha256, 65_536, cancellation);
        var grant = PerformanceJson.Load<InputAuthorization>(workspace, Authorization, 65_536, cancellation: cancellation).Value;
        var terms = PerformanceJson.Load<SpeechTerms>(workspace, Terms, 65_536, cancellation: cancellation).Value;
        var now = DateTimeOffset.UtcNow;
        if (grant.SchemaVersion != "bubo-performance-input-authorization/v1" || grant.Task != host.TaskId
            || grant.Scope != "speech-analysis" || grant.Purpose != "model-to-performance" || grant.Source != Wav
            || !grant.Authorized || grant.ExpiresAt <= now)
            throw new InvalidOperationException("Current speech-analysis authority must bind the exact WAV take.");
        if (terms.SchemaVersion != "bubo-audio2face-terms/v1" || terms.Task != host.TaskId
            || terms.Purpose != "local-audio2face-inference" || terms.Installation != InstallationRef
            || terms.ModelId != Installation.ModelId || terms.MaximumAttempts != MaximumAttempts || MaximumAttempts is < 1 or > 16
            || !terms.Authorized || terms.ExpiresAt <= now)
            throw new InvalidOperationException("Current Audio2Face terms must bind the exact installed model.");
    }
}

public enum Audio2FacePacketKind { Open, Frames, Complete }

public sealed record Audio2FaceLiveWorker(DecodedWave PlayableAudio, int ProviderSampleCount,
    string PacketDirectory, Task Completion,
    Func<Audio2FacePacketKind, int, CancellationToken, Task<byte[]?>> ReadPacket,
    Func<int, CancellationToken, Task> VerifyClosedPackets);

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
}
