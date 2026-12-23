using Bubo.Host;
using HostExecutionContext = Bubo.Host.HostExecutionContext;
namespace Hephaera.AssetProduction;

/// <summary>Applies the caller's exact tool identities and process ceilings.</summary>
public sealed class HostNativeProcess(HostExecutionContext context, INativeProcess inner) : INativeProcess
{
    public bool SupportsPrivateMemoryLimit => inner.SupportsPrivateMemoryLimit;
    internal DateTimeOffset? AuthorityExpiresAt { get; init; }
    internal TimeProvider AuthorityTime { get; init; } = TimeProvider.System;

    void Admit(string executable, string cwd, string log, int seconds, long logBytes, long? privateBytes,
        CancellationToken cancellation)
    {
        context.ValidateFresh(cancellation);
        context.EnsureToolAllowed(executable);
        var fullCwd = Path.GetFullPath(cwd);
        if (!fullCwd.Equals(context.Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            context.EnsureWriteAllowed(fullCwd);
        context.EnsureWriteAllowed(log);
        if (seconds < 1 || seconds > context.TimeoutSeconds || logBytes < 1 || logBytes > context.MaxLogBytes)
            throw new InvalidOperationException("Native request exceeds the host timeout/log budget; nothing launched");
        if (privateBytes is <= 0 || (context.MaxPrivateBytes is { } maximum && privateBytes > maximum))
            throw new InvalidOperationException("Native request exceeds the host memory budget; nothing launched");
        cancellation.ThrowIfCancellationRequested();
        if (AuthorityExpiresAt is { } expiry && expiry <= AuthorityTime.GetUtcNow())
            throw new InvalidOperationException("GPU launch authority expired");
    }

    public Task Run(string executable, IEnumerable<string> arguments, string cwd, string log,
        int seconds, CancellationToken cancellation = default, long maximumLogBytes = 16777216,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        Admit(executable, cwd, log, seconds, maximumLogBytes, context.MaxPrivateBytes, cancellation);
        if (context.MaxPrivateBytes is { } memory)
            return inner.RunWithLimits(executable, arguments, cwd, log, seconds, memory, cancellation, maximumLogBytes, environment);
        return inner.Run(executable, arguments, cwd, log, seconds, cancellation, maximumLogBytes, environment);
    }

    public Task RunWithLimits(string executable, IEnumerable<string> arguments, string cwd, string log,
        int seconds, long maximumPrivateBytes, CancellationToken cancellation = default,
        long maximumLogBytes = 16777216, IReadOnlyDictionary<string, string>? environment = null)
    {
        Admit(executable, cwd, log, seconds, maximumLogBytes, maximumPrivateBytes, cancellation);
        return inner.RunWithLimits(executable, arguments, cwd, log, seconds, maximumPrivateBytes,
            cancellation, maximumLogBytes, environment);
    }
    internal Task<NativeProcessIoResult> RunWithIo(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds,
        NativeExecutableLease image, NativeProcessIo io, CancellationToken cancellation, long maximumLogBytes,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        cancellation.ThrowIfCancellationRequested();
        image.RequirePath(executable);
        Admit(executable, cwd, log, seconds, maximumLogBytes, context.MaxPrivateBytes, cancellation);
        if (inner is not NativeProcess native)
            throw new PlatformNotSupportedException("The selected native runner does not support bounded binary streams.");
        return native.RunWithIo(executable, arguments, cwd, log, seconds, context.MaxPrivateBytes, io,
            cancellation, maximumLogBytes, environment, (image, () => context.HashToolFile(executable)));
    }

    public Task RunGpu(GpuProcessSpec request,CancellationToken cancellation=default,Func<CancellationToken,Task>? beforeStart=null)
    {
        if (request.CooperativeStop)
            throw new InvalidOperationException("Cooperative GPU stop requires its explicit owned control path.");
        return GpuGuardian.Run(context, AdmitGpu(request, cancellation, beforeStart), cancellation, beforeStart);
    }

    public Task<GpuGuardianOutcome> RunGpuWithCooperativeStop(GpuProcessSpec request, CancellationToken stopRequested,
        CancellationToken cancellation, Func<CancellationToken, Task>? beforeStart = null)
    {
        using var beforeLaunch = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopRequested);
        try
        {
            var selected = AdmitGpu(request with { CooperativeStop = true }, beforeLaunch.Token, beforeStart);
            return GpuGuardian.RunWithCooperativeStop(context, selected, stopRequested, cancellation, beforeStart);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == beforeLaunch.Token
            && !cancellation.IsCancellationRequested)
        {
            stopRequested.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal Task<NativeCooperativeDisposition> RunWithCooperativeStop(GpuProcessSpec request, string identity,
        CancellationToken stopRequested, CancellationToken cancellation)
    {
        using var beforeLaunch = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopRequested);
        try
        {
            Admit(request.Executable, request.WorkingDirectory, request.Log, request.TimeoutSeconds,
                request.MaximumLogBytes, request.MaximumPrivateBytes, beforeLaunch.Token);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == beforeLaunch.Token
            && !cancellation.IsCancellationRequested)
        {
            stopRequested.ThrowIfCancellationRequested();
            throw;
        }
        if (inner is not NativeProcess native)
            throw new PlatformNotSupportedException("The selected native runner does not support cooperative GPU stop.");
        return native.RunWithCooperativeStop(request.Executable, request.Arguments, request.WorkingDirectory,
            request.Log, request.TimeoutSeconds, request.MaximumPrivateBytes, cancellation, request.MaximumLogBytes,
            request.Environment, identity, stopRequested);
    }

    GpuProcessSpec AdmitGpu(GpuProcessSpec request, CancellationToken cancellation, Func<CancellationToken, Task>? beforeStart)
    {
        var selected=request with {MaximumPrivateBytes=request.MaximumPrivateBytes??context.MaxPrivateBytes};
        GpuGuardian.RequireParentWaveAuthority(context,selected,beforeStart);
        Admit(selected.Executable,selected.WorkingDirectory,selected.Log,selected.TimeoutSeconds,selected.MaximumLogBytes,selected.MaximumPrivateBytes,cancellation);
        if(selected.MaximumPrivateBytes is not null && !inner.SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("Selected GPU memory ceiling is unavailable; no unbounded launch");
        return selected;
    }
}
