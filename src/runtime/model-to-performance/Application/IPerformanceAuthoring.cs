using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed record BlenderPerformanceJob(string SchemaVersion, string Operation, string Root,
    FileIdentity Input, string OutputDir, FileIdentity? Curves = null, FileIdentity? Authored = null,
    string? BodyClip = null, FileIdentity? Probes = null)
{
    public FileIdentity? RigPreparation { get; init; }
    public FileIdentity? Candidate { get; init; }
    public FileIdentity? MorphGeometry { get; init; }
    public FileIdentity? GeometrySource { get; init; }
}

public interface IPerformanceAuthoring
{
    string VerifyBundle();
    Task Run(string executable, string jobPath, string logPath, CancellationToken cancellation);
}
