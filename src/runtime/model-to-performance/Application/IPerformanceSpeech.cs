using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed record SpeechRequest(FileIdentity Wav, FileIdentity Authorization, FileIdentity Installation,
    FileIdentity Terms, FileIdentity Map, Clock Clock, Tick PlayableStart, Tick PlayableEnd);

public sealed record SpeechInstallation(string SchemaVersion, string SdkRevision, string Target, string Profile,
    string ModelId, string ToolRoot, FileIdentity Worker, FileIdentity Model, FileIdentity[] Files, int SamplingRate);

public sealed record SpeechTerms(string SchemaVersion, string Task, string Purpose, FileIdentity Installation,
    string ModelId, DateTimeOffset ExpiresAt, bool Authorized, int MaximumAttempts);

public sealed record SpeechNativeInput(string Attempt, SpeechInstallation Installation, FileIdentity InstallationRef,
    FileIdentity Terms, FileIdentity Wav, FileIdentity Authorization, FileIdentity Map, Audio2FaceMap Mapping,
    Clock Clock, Tick PlayableStart, Tick PlayableEnd, int MaximumAttempts);

public enum Audio2FacePacketKind { Open, Frames, Complete }

public sealed record Audio2FaceLiveWorker(DecodedWave PlayableAudio, int ProviderSampleCount,
    string PacketDirectory, Task Completion,
    Func<Audio2FacePacketKind, int, CancellationToken, Task<byte[]?>> ReadPacket,
    Func<int, CancellationToken, Task> VerifyClosedPackets);

public interface IPerformanceSpeech
{
    void VerifyExistingInstallation(SpeechInstallation installation, CancellationToken cancellation) =>
        throw new InvalidOperationException("Offline Audio2Face installation registration is unavailable.");

    Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation);

    Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation) => throw new PlatformNotSupportedException("Incremental Audio2Face is unavailable.");
}
