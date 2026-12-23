using Bubo.Host;
using System.Text.Json.Serialization;
using HostExecutionContext = Bubo.Host.HostExecutionContext;
namespace Hephaera.AssetProduction;

public interface IWorkspace
{
    string Root { get; }
    HostExecutionContext? HostContext => null;
    string Resolve(string path);
    string ResolveWrite(string path)
    {
        HostContext?.EnsureWriteAllowed(path);
        return Resolve(path);
    }
    string Relative(string path);
    string HashFile(string absolutePath);
    string HashProjectFile(string path) => HashFile(Resolve(path));
    void Save<T>(string path, T value);
    T Load<T>(string path);
    FileStream Lock(string path);
    FileStream LockRead(string path)
        => new(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.None);
}
public interface INativeProcess
{
    Task Run(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, CancellationToken cancellation = default, long maximumLogBytes = 16777216, IReadOnlyDictionary<string, string>? environment = null);
    bool SupportsPrivateMemoryLimit => false;
    Task RunWithLimits(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, long maximumPrivateBytes, CancellationToken cancellation = default, long maximumLogBytes = 16777216, IReadOnlyDictionary<string, string>? environment = null)
        => throw new PlatformNotSupportedException("This native runner does not implement the explicitly selected owned-job committed-memory ceiling; nothing was launched");
    Task RunGpu(GpuProcessSpec request, CancellationToken cancellation = default, Func<CancellationToken,Task>? beforeStart = null)
        => throw new PlatformNotSupportedException("GPU execution requires the explicitly built Bubo guardian; no unguarded fallback");
}

/// <summary>Trusted compiled callers construct jobs; recipe callbacks are never serialized.</summary>
public sealed record GpuProcessSpec(string Executable,string[] Arguments,string WorkingDirectory,string Log,int TimeoutSeconds,
    long MaximumLogBytes,long? MaximumPrivateBytes,IReadOnlyDictionary<string,string>? Environment=null,
    IReadOnlyList<GpuInputIdentity>? Inputs=null,string? CompatibilityLock=null,int MaximumWaitSeconds=300)
{
    // The worker consumes derived PCM. The parent verifies the exact WAV under
    // the lease in its reservation callback, with the original authority.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GpuInputIdentity? ParentVerifiedWave { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AuthorityExpiresAt { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GpuReferenceLimit[]? ReferenceLimits { get; init; }
    // A registered interpreter must see the exact closed tree at native launch.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ClosedToolRoot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CooperativeStop { get; init; }
}
public sealed record GpuInputIdentity(string Path,string Sha256);
public sealed record GpuReferenceLimit(string Path,string Kind,string Sha256,long MaximumBytes);
