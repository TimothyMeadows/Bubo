using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed record GnmRequest(string Backend, FileIdentity Installation, FileIdentity Terms,
    FileIdentity Source, FileIdentity Authorization);

public sealed record GnmModels(FileIdentity HeadBasis, FileIdentity Mapper, FileIdentity? Decoder = null,
    string? Glr = null, string? Gmr = null);

public sealed record GnmInstallation(string SchemaVersion, string SourceRevision, string Target, string Backend,
    string ModelId, string PythonVersion, string ToolRoot, FileIdentity Python, string SitePackages,
    FileIdentity Notices, GnmModels Models, FileIdentity[] Files, string? GlrPreset = null);

public sealed record GnmTerms(string SchemaVersion, string Task, string Purpose, string Backend, string ModelId,
    FileIdentity Installation, string SharedState, DateTimeOffset ExpiresAt, bool Authorized, int MaximumAttempts);

public sealed record GnmAuthorization(string SchemaVersion, string Task, string Purpose, string Scope,
    FileIdentity Source, DateTimeOffset ExpiresAt, bool Authorized, FileIdentity? Original = null, string? Performer = null);

public sealed record GnmBinding(string ProviderName, string SemanticId, double Neutral);
public sealed record GnmCue(Tick Tick, double Value);
public sealed record GnmPose(string Label, string Seed, GnmCue[] Cue);
public sealed record GnmCapture(FileIdentity Original, FileIdentity Rgb, FileIdentity Timeline, string Performer,
    string Accelerator, string Preset, int MinimumLandmarks, bool CaptureEyes, int MaximumGapMs);
public sealed record GnmSource(string SchemaVersion, Clock Clock, GnmBinding[] Bindings,
    GnmPose? Pose = null, GnmCapture? Capture = null);

public sealed record GnmNativeInput(string Attempt, string Operation, GnmRequest Request,
    GnmInstallation Installation, GnmSource Source, FileIdentity[] References, GnmProducer Producer,
    ReadOnlyMemory<byte> WorkerRequestBytes, DateTimeOffset AuthorityExpiresAt);

public sealed record GnmProducer(string SchemaVersion, string Attempt, string SourceRevision, string ModelId,
    GnmRequest Selection, IReadOnlyDictionary<string, FileIdentity> Files, string[] OpenxrNames);

public sealed record GnmWorkerResult(FileIdentity Track, FileIdentity Evidence, FileIdentity WorkerRequest);

public interface IPerformanceGnm
{
    void VerifyExistingInstallation(GnmInstallation installation, string operation, CancellationToken cancellation) =>
        throw new InvalidOperationException("Offline GNM installation registration is unavailable.");

    Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation);
}
