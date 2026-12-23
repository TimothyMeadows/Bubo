using System.Diagnostics;
using System.ComponentModel;
using System.Text;
namespace Hephaera.AssetProduction;

public sealed record NativeProcessIo(Stream? Input, Stream Output, long MaximumOutputBytes, Action BeforeStart)
{
    public Action<string>? ObserveStandardError { get; init; }
}

public sealed record NativeProcessIoResult(bool InputTransferredCompletely);

internal enum NativeCooperativeDisposition { None, Canceled, StopTimedOut }

public class NativeProcess : INativeProcess
{
    internal const int CooperativeStopExitCode = 42;
    static readonly TimeSpan CooperativeStopGrace = TimeSpan.FromSeconds(2);
    readonly record struct NativeProcessResult(bool InputTransferredCompletely, NativeCooperativeDisposition Disposition);

    public bool LastRetirementConfirmed { get; private set; } = true;
    internal bool LastProcessStarted { get; private set; }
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

    internal async Task<NativeProcessIoResult> RunWithIo(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds,
        long? maximumPrivateBytes, NativeProcessIo io, CancellationToken cancellation, long maximumLogBytes,
        IReadOnlyDictionary<string, string>? environment, (NativeExecutableLease Image, Func<string> VerifyHash)? registered)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateMemoryLimit(maximumPrivateBytes);
        if (io.MaximumOutputBytes <= 0) throw new InvalidOperationException("The native output must have a positive byte ceiling.");
        registered?.Image.RequirePath(executable);
        var result = await RunCore(executable, arguments, cwd, log, seconds, maximumPrivateBytes, cancellation, maximumLogBytes,
            environment, io, registered);
        return new(result.InputTransferredCompletely);
    }

    internal async Task<NativeCooperativeDisposition> RunWithCooperativeStop(string executable,
        IEnumerable<string> arguments, string cwd, string log, int seconds, long? maximumPrivateBytes,
        CancellationToken cancellation, long maximumLogBytes, IReadOnlyDictionary<string, string>? environment,
        string identity, CancellationToken stopRequested)
    {
        cancellation.ThrowIfCancellationRequested();
        stopRequested.ThrowIfCancellationRequested();
        ValidateMemoryLimit(maximumPrivateBytes);
        var result = await RunCore(executable, arguments, cwd, log, seconds, maximumPrivateBytes, cancellation,
            maximumLogBytes, environment, cooperativeStop: (identity, stopRequested));
        return result.Disposition;
    }

    void ValidateMemoryLimit(long? maximumPrivateBytes)
    {
        if (maximumPrivateBytes is null) return;
        if (maximumPrivateBytes is < 67_108_864 or > 68_719_476_736)
            throw new InvalidOperationException("Owned-job committed-memory budget must be 64MiB..64GiB");
        if (!SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("The selected aggregate committed-memory ceiling requires 64-bit Windows owned jobs; blocked before launch and log creation");
    }

    async Task<NativeProcessResult> RunCore(string executable, IEnumerable<string> arguments, string cwd, string log, int seconds, long? maximumPrivateBytes,
        CancellationToken cancellation, long maximumLogBytes, IReadOnlyDictionary<string, string>? environment, NativeProcessIo? io = null,
        (NativeExecutableLease Image, Func<string> VerifyHash)? registered = null,
        (string Identity, CancellationToken Requested)? cooperativeStop = null)
    {
        cancellation.ThrowIfCancellationRequested();
        LastRetirementConfirmed=true;
        LastProcessStarted = false;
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
        cooperativeStop?.Requested.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Native process could not start");
            LastProcessStarted = true;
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
            // Ordinary jobs receive EOF. Only typed media input and the one-shot
            // guardian stop control may keep this pipe open.
            if (io?.Input is null && cooperativeStop is null) process.StandardInput.Close();
            lifetime = new OwnedProcessTree(process, maximumPrivateBytes);
        }
        catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
        using var owned = lifetime;
        using var runtimeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var stopGrace = cooperativeStop is null ? null : new CancellationTokenSource();
        using var deadline = stopGrace is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, runtimeDeadline.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellation, runtimeDeadline.Token, stopGrace.Token);
        using var stopSender = stopGrace is null ? null : CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var armStopGrace = cooperativeStop?.Requested.Register(() =>
        {
            if (!process.HasExited) stopGrace!.CancelAfter(CooperativeStopGrace);
        });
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
        var stopLinePrefix = cooperativeStop is { } stopPolicy ? "stopped " + stopPolicy.Identity + " " : null;
        var stopOutput = new StringBuilder();
        var invalidStopOutput = false;
        void ObserveStopOutput(string chunk)
        {
            if (invalidStopOutput) return;
            if (stopOutput.Length + chunk.Length > stopLinePrefix!.Length + 32 + 2)
                invalidStopOutput = true;
            else
                stopOutput.Append(chunk);
        }
        using var stopOutputReader = stopLinePrefix is null ? null
            : new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var output = io is null ? Pump(stopOutputReader ?? process.StandardOutput, "stdout",
                stopLinePrefix is null ? null : ObserveStopOutput)
            : Transfer(() => CopyBoundedOutput(process.StandardOutput.BaseStream, io.Output, io.MaximumOutputBytes, deadline.Token));
        var input = io?.Input is { } source
            ? ForwardOwnedInput(source) : Task.FromResult(true);
        var error = Pump(process.StandardError, "stderr", io?.ObserveStandardError);
        var stop = cooperativeStop is { } request ? SendStop(request.Identity, request.Requested) : Task.FromResult<string?>(null);
        try
        {
            var exit = process.WaitForExitAsync(deadline.Token);
            await await Task.WhenAny(exit, failed.Task);
            stopGrace?.CancelAfter(Timeout.InfiniteTimeSpan);
            stopSender?.Cancel();
            await owned.Retire(process,processGroup);
            LastRetirementConfirmed=true;
            await Task.WhenAll(output, error, input, stop).WaitAsync(deadline.Token);
            if (stopLinePrefix is not null && process.ExitCode == CooperativeStopExitCode && !invalidStopOutput
                && (await stop) is { } sentNonce)
            {
                var expectedStopLine = stopLinePrefix + sentNonce;
                var observed = stopOutput.ToString();
                if (observed == expectedStopLine + "\n" || observed == expectedStopLine + "\r\n")
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return new(true, NativeCooperativeDisposition.Canceled);
                }
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException(io is null ? $"Native process exited {process.ExitCode}; see {log}"
                    : $"The protected native decoder exited {process.ExitCode}. Inspect its private attempt log.");
            return new(await input, NativeCooperativeDisposition.None);
        }
        catch (Exception failure)
        {
            var timedOutInStop = failure is OperationCanceledException && stopGrace?.IsCancellationRequested == true
                && !runtimeDeadline.IsCancellationRequested && !cancellation.IsCancellationRequested && !process.HasExited;
            deadline.Cancel();
            // An orphan can hold inherited pipes after its intermediate parent has
            // exited. Retire the owned job/group before waiting for those pumps.
            await owned.Retire(process, processGroup);
            LastRetirementConfirmed = true;
            await process.WaitForExitAsync();
            try { await Task.WhenAll(output, error, input, stop); } catch (Exception) { }
            if (timedOutInStop && stop.IsCompletedSuccessfully && stop.Result is not null
                && failed.Task.Exception?.InnerExceptions.Any(error => error is not OperationCanceledException) != true
                && !runtimeDeadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
                return new(true, NativeCooperativeDisposition.StopTimedOut);
            throw;
        }
        finally { await owned.Retire(process,processGroup); LastRetirementConfirmed=true; }

        async Task<string?> SendStop(string identity, CancellationToken requested)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = requested.Register(() => signal.TrySetResult());
            var token = stopSender!.Token;
            try
            {
                await signal.Task.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (process.HasExited) return null;
                var nonce = Guid.NewGuid().ToString("N");
                var control = process.StandardInput.BaseStream;
                // Root exit releases a sender that is waiting for a stop request.
                // Once the pipe write starts, only a hard deadline may cancel it.
                await control.WriteAsync(Encoding.ASCII.GetBytes($"stop {identity} {nonce}\n"), deadline.Token);
                await control.FlushAsync(deadline.Token);
                return nonce;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                || exception is OperationCanceledException && token.IsCancellationRequested)
            {
                return null;
            }
        }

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
