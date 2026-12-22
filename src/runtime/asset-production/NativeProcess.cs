using System.Diagnostics;
using System.ComponentModel;
namespace Hephaera.AssetProduction;

public sealed record NativeProcessIo(Stream? Input, Stream Output, long MaximumOutputBytes, Action BeforeStart)
{
    public Action<string>? ObserveStandardError { get; init; }
}

public sealed record NativeProcessIoResult(bool InputTransferredCompletely);

public class NativeProcess : INativeProcess
{
    public bool LastRetirementConfirmed { get; private set; } = true;
    public bool SupportsPrivateMemoryLimit => OperatingSystem.IsWindows() && Environment.Is64BitProcess;
    public Task Run(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, CancellationToken cancellation = default, long maximumLogBytes = 16777216, IReadOnlyDictionary<string, string>? environment = null)
        => RunCore(executable, arguments, cwd, log, seconds, null, cancellation, maximumLogBytes, environment);
    public Task RunWithLimits(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, long maximumPrivateBytes, CancellationToken cancellation = default, long maximumLogBytes = 16777216, IReadOnlyDictionary<string, string>? environment = null)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateMemoryLimit(maximumPrivateBytes);
        return RunCore(executable, arguments, cwd, log, seconds, maximumPrivateBytes, cancellation, maximumLogBytes, environment);
    }

    public Task<NativeProcessIoResult> RunWithIo(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds,
        long? maximumPrivateBytes, NativeProcessIo io, CancellationToken cancellation, long maximumLogBytes,
        IReadOnlyDictionary<string, string>? environment = null)
        => RunWithIo(executable, arguments, cwd, log, seconds, maximumPrivateBytes, io, cancellation,
            maximumLogBytes, environment, null);

    internal Task<NativeProcessIoResult> RunWithIo(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds,
        long? maximumPrivateBytes, NativeProcessIo io, CancellationToken cancellation, long maximumLogBytes,
        IReadOnlyDictionary<string, string>? environment, (NativeExecutableLease Image, Func<string> VerifyHash)? registered)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateMemoryLimit(maximumPrivateBytes);
        if (io.MaximumOutputBytes <= 0) throw new InvalidOperationException("The native output must have a positive byte ceiling.");
        registered?.Image.RequirePath(executable);
        return RunCore(executable, arguments, cwd, log, seconds, maximumPrivateBytes, cancellation, maximumLogBytes,
            environment, io, registered);
    }

    void ValidateMemoryLimit(long? maximumPrivateBytes)
    {
        if (maximumPrivateBytes is null) return;
        if (maximumPrivateBytes is < 67_108_864 or > 68_719_476_736)
            throw new InvalidOperationException("Owned-job committed-memory budget must be 64MiB..64GiB");
        if (!SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("The selected aggregate committed-memory ceiling requires 64-bit Windows owned jobs; blocked before launch and log creation");
    }

    async Task<NativeProcessIoResult> RunCore(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, long? maximumPrivateBytes,
        CancellationToken cancellation, long maximumLogBytes, IReadOnlyDictionary<string, string>? environment, NativeProcessIo? io = null,
        (NativeExecutableLease Image, Func<string> VerifyHash)? registered = null)
    {
        cancellation.ThrowIfCancellationRequested();
        LastRetirementConfirmed=true;
        if (seconds < 1 || seconds > 86400)
            throw new InvalidOperationException("Deadline must be 1..86400 seconds");
        if (maximumLogBytes < 1024 || maximumLogBytes > 1073741824)
            throw new InvalidOperationException("Log budget must be 1KiB..1GiB");
        var processGroup = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
        if (!OperatingSystem.IsWindows() && !processGroup)
            throw new PlatformNotSupportedException("Owned native process cleanup requires Windows jobs or Linux /usr/bin/setsid; this platform is blocked before launch. No OS sandbox is implied.");
        var image = registered?.Image.ImagePath ?? executable;
        var info = new ProcessStartInfo(processGroup ? "/usr/bin/setsid" : image) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (processGroup)
            info.ArgumentList.Add(image);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var variable in environment)
                info.Environment[variable.Key] = variable.Value;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var logOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
        if (io is not null && !OperatingSystem.IsWindows()) logOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var writer = new StreamWriter(new FileStream(log, logOptions));
        using var process = new Process { StartInfo = info };
        if (registered is { } bound) bound.Image.Revalidate(executable, bound.VerifyHash);
        io?.BeforeStart();
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Native process could not start");
        }
        catch (Win32Exception startupError) when (io is not null)
        {
            await writer.WriteLineAsync(FormattableString.Invariant($"native startup system error {startupError.NativeErrorCode}"));
            throw new InvalidOperationException("The protected native decoder could not start.");
        }
        LastRetirementConfirmed=false;
        OwnedProcessTree lifetime;
        try
        {
            // Only the typed media runner can supply approved bytes to stdin.
            if (io?.Input is null) process.StandardInput.Close();
            lifetime = new OwnedProcessTree(process, maximumPrivateBytes);
        }
        catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
        using var owned = lifetime;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var gate = new SemaphoreSlim(1, 1);
        long logged = 0;
        if (maximumPrivateBytes is { } memory)
        {
            var policy = $"resource-policy: windows-owned-job-aggregate-committed-memory maxPrivateBytes={memory}; process-start-to-job-assignment window is not sandboxed; resident RAM and GPU memory are not measured\n";
            logged = System.Text.Encoding.UTF8.GetByteCount(policy);
            await writer.WriteAsync(policy);
            await writer.FlushAsync();
        }
        var maximumLog = maximumLogBytes;
        if (maximumLog < 1024 || maximumLog > 1073741824)
            throw new InvalidOperationException("Log budget must be 1KiB..1GiB");
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Pump(StreamReader stream, string channel, Action<string>? observe = null)
        {
            try
            {
                var buffer = new char[4096];
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), deadline.Token)) > 0)
                {
                    var chunk = new string(buffer, 0, count);
                    await gate.WaitAsync(deadline.Token);
                    try
                    {
                        logged += System.Text.Encoding.UTF8.GetByteCount(channel + ": " + chunk);
                        if (logged > maximumLog)
                            throw new InvalidOperationException("Native log exceeded configured byte budget");
                        observe?.Invoke(chunk);
                        await writer.WriteAsync(channel + ": " + chunk);
                        await writer.FlushAsync();
                    }
                    finally { gate.Release(); }
                    if (io is null) Console.Error.Write(chunk);
                }
            }
            catch (Exception e) { failed.TrySetException(e); throw; }
        }
        async Task Transfer(Func<Task> work)
        {
            try { await work(); }
            catch (Exception exception) { failed.TrySetException(exception); throw; }
        }
        var output = io is null ? Pump(process.StandardOutput, "stdout")
            : Transfer(() => CopyBoundedOutput(process.StandardOutput.BaseStream, io.Output, io.MaximumOutputBytes, deadline.Token));
        var input = io?.Input is { } source
            ? ForwardOwnedInput(source) : Task.FromResult(true);
        var error = Pump(process.StandardError, "stderr", io?.ObserveStandardError);
        try
        {
            var exit = process.WaitForExitAsync(deadline.Token);
            await await Task.WhenAny(exit, failed.Task);
            await owned.Retire(process,processGroup);
            LastRetirementConfirmed=true;
            await Task.WhenAll(output, error, input).WaitAsync(deadline.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(io is null ? $"Native process exited {process.ExitCode}; see {log}"
                    : $"The protected native decoder exited {process.ExitCode}. Inspect its private attempt log.");
            return new NativeProcessIoResult(await input);
        }
        catch { if (processGroup) OwnedProcessTree.kill(-process.Id, 9); if (!process.HasExited) process.Kill(entireProcessTree: true); deadline.Cancel(); await process.WaitForExitAsync(); try { await Task.WhenAll(output, error, input); } catch (Exception) { } throw; }
        finally { await owned.Retire(process,processGroup); LastRetirementConfirmed=true; }

        async Task<bool> ForwardOwnedInput(Stream source)
        {
            try { return await ForwardInput(source, process.StandardInput.BaseStream, deadline.Token); }
            catch (Exception exception) { failed.TrySetException(exception); throw; }
        }
    }

    public static async Task CopyBoundedOutput(Stream source, Stream destination, long remaining, CancellationToken cancellation)
    {
        var buffer = new byte[65_536];
        while (remaining > 0)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), cancellation);
            if (count == 0) return;
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellation);
            remaining -= count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), cancellation) != 0)
            throw new InvalidOperationException("Native binary output exceeded its exact byte ceiling.");
    }

    static async Task<bool> ForwardInput(Stream source, Stream destination, CancellationToken cancellation)
    {
        var complete = true;
        try
        {
            var buffer = new byte[65_536];
            for (int count; (count = await source.ReadAsync(buffer, cancellation)) != 0;)
            {
                try { await destination.WriteAsync(buffer.AsMemory(0, count), cancellation); }
                catch (IOException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    complete = false;
                    break;
                }
            }
        }
        finally
        {
            // A buffered pipe can detect that the receiver closed only while
            // flushing the final bytes. Preserve the same deferred outcome.
            try { await destination.DisposeAsync(); }
            catch (IOException)
            {
                cancellation.ThrowIfCancellationRequested();
                complete = false;
            }
        }
        return complete;
    }
}
