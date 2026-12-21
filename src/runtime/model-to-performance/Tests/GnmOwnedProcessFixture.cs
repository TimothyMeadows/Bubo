using System.Diagnostics;
using System.Text.Json;
using Bubo.Performance.Application;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal sealed class GnmOwnedProcessFixture(HostExecutionContext host, string executable) : IPerformanceGnm
{
    const string MarkerName = "fixture-processes.json";
    internal string? Attempt { get; private set; }
    internal string? Marker => Attempt is null ? null : Path.Combine(host.Root, Attempt, MarkerName);

    public async Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation)
    {
        Attempt = input.Attempt;
        var workspace = new Workspace(host.Root, host);
        var working = workspace.ResolveWrite(input.Attempt);
        Directory.CreateDirectory(working);
        var spec = new GpuProcessSpec(executable, ["--gnm-process-fixture", workspace.ResolveWrite(input.Attempt + "/" + MarkerName)],
            working, workspace.ResolveWrite(input.Attempt + "/fixture-process.log"), host.TimeoutSeconds, host.MaxLogBytes,
            host.MaxPrivateBytes, MaximumWaitSeconds: host.TimeoutSeconds,
            Inputs: input.References.Select(file => new GpuInputIdentity(file.Path, file.Sha256)).ToArray());
        await new HostNativeProcess(host, new NativeProcess()).RunGpu(spec, cancellation, reserve);
        throw new InvalidOperationException("The waiting process fixture reached normal completion.");
    }

    internal static async Task<int> Worker(string marker)
    {
        using var self = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--gnm-child-fixture");
        using var child = Process.Start(info) ?? throw new InvalidOperationException("The test worker could not start its child.");
        var identities = new[] { IdentityOf(self), IdentityOf(child) };
        var temporary = marker + ".partial";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(identities));
        File.Move(temporary, marker);
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    internal static async Task WaitFor(Func<bool> ready, Task operation, CancellationToken cancellation)
    {
        while (!ready())
        {
            if (operation.IsCompleted)
            {
                await operation;
                throw new InvalidOperationException("The operation completed before the expected guardian or worker observation.");
            }
            await Task.Delay(20, cancellation);
        }
    }

    internal static bool Alive(Identity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.Pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == identity.StartTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    static Identity IdentityOf(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks);

    internal sealed record Identity(int Pid, long StartTicks);
}
