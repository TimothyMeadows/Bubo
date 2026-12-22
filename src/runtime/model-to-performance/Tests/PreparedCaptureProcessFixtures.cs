using System.Runtime.InteropServices;
using System.Text;
using Bubo.Performance.Application;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class PreparedCaptureProcessFixtures
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        await VerifyExecutableImage(root, check);
        await VerifyPipes(root, check);
        await VerifyCanceledRetirement(root, check);
    }

    static async Task VerifyCanceledRetirement(string root, Action<bool, string> check)
    {
        var process = new NativeProcess();
        var retirement = typeof(NativeProcess).GetProperty(nameof(NativeProcess.LastRetirementConfirmed))!;
        var cancellation = new CancellationToken(true);
        var log = Path.Combine(root, "pre-cancel.log");
        var io = new NativeProcessIo(null, Stream.Null, 8, () => throw new InvalidOperationException("Unexpected startup."));
        (string Entry, Func<Task> Run)[] operations =
        [
            ("Run", () => process.Run("unused", [], root, log, 1, cancellation)),
            ("RunWithLimits", () => process.RunWithLimits("unused", [], root, log, 1, 67_108_864, cancellation)),
            ("RunWithIo", () => process.RunWithIo("unused", [], root, log, 1, null, io, cancellation, 8192))
        ];
        foreach (var (entry, run) in operations)
        {
            retirement.SetValue(process, false);
            var canceled = false;
            try { await run(); }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && !process.LastRetirementConfirmed && !File.Exists(log),
                $"pre-canceled {entry} preserves unconfirmed retirement without launching");
        }
    }

    static async Task VerifyExecutableImage(string root, Action<bool, string> check)
    {
        var toolRoot = Path.Combine(root, "pinned-image");
        var outside = Path.Combine(root, "foreign-image");
        Directory.CreateDirectory(toolRoot);
        Directory.CreateDirectory(outside);
        var windows = OperatingSystem.IsWindows();
        var tool = Path.Combine(toolRoot, windows ? "decoder.exe" : "decoder");
        var unrelated = Path.Combine(outside, Path.GetFileName(tool));
        var expected = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/usr/bin/sed";
        File.Copy(expected, tool);
        File.Copy(expected, unrelated);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var toolHash = Workspace.Hash(tool);
        var workspace = new Workspace(root);
        var contextFile = PerformanceJson.Write(workspace, "native-lease-context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "capture-fixture",
            roots = new { state = "state", staging = "staging" },
            policy = new { pipeline = "BLENDER", styleSha256 = new string('a', 64),
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default",
                    definitionSha256 = new string('b', 64), registrySha256 = new string('c', 64) } },
            tools = new[] { new { path = tool, sha256 = toolHash } }, budgets = new { timeoutSeconds = 30, maxLogBytes = 8192 }
        });
        var context = HostExecutionContext.Load(root, contextFile.Path);
        var runner = new HostNativeProcess(context, new NativeProcess());
        using (var wrongImage = await PreparedCaptureSource.PinExecutable(unrelated, toolHash, default))
        {
            var mismatchLog = Path.Combine(root, "state", "wrong-image.log");
            var reachedStart = false;
            var refused = false;
            try
            {
                _ = await runner.RunWithIo(tool, [], root, mismatchLog, 20, wrongImage,
                    new NativeProcessIo(null, Stream.Null, 8, () => reachedStart = true), default, 8192);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("another registered executable path", StringComparison.Ordinal))
            { refused = true; }
            check(refused && !reachedStart && !File.Exists(mismatchLog),
                "protected runner refuses a same-byte executable lease from an unrelated path before opening an attempt");
        }

        using var executable = await PreparedCaptureSource.PinExecutable(tool, toolHash, default);
        using var input = new MemoryStream("approved-image\n"u8.ToArray());
        using var output = new MemoryStream();
        var fileProtected = false;
        var parentsProtected = false;
        var log = Path.Combine(root, "state", "image.log");
        NativeProcessIoResult result;
        try
        {
            result = await runner.RunWithIo(tool, windows ? ["/d", "/c", "echo approved-image"] : ["-n", "1p"],
            root, log, 20, executable,
            new NativeProcessIo(windows ? null : input, output, 64, () =>
            {
                if (windows)
                {
                    fileProtected = Refused(() => File.Move(tool, tool + ".moved"))
                        && Refused(() => File.WriteAllText(tool, "new tool bytes"));
                    parentsProtected = Refused(() => Directory.Move(toolRoot, toolRoot + ".moved"))
                        && Refused(() => DirectoryMoveTests.SetJunction(toolRoot, outside));
                }
                else
                {
                    File.Move(tool, tool + ".moved");
                    File.Copy("/usr/bin/false", tool);
                    fileProtected = Refused(() => File.WriteAllText(executable.ImagePath, "new tool bytes"));
                    parentsProtected = true;
                }
            }), default, 8192);
        }
        catch (Exception error) when (File.Exists(log))
        { throw new InvalidOperationException("Fixture launch failed. " + File.ReadAllText(log), error); }
        check(fileProtected && parentsProtected && result.InputTransferredCompletely
            && Encoding.UTF8.GetString(output.ToArray()).Trim() == "approved-image",
            "actual owned launch cannot switch its verified image after final tool selection");
    }

    static async Task VerifyPipes(string root, Action<bool, string> check)
    {
        var executable = Environment.ProcessPath!;
        string[] Args(string scenario) => Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [typeof(PreparedCaptureProcessFixtures).Assembly.Location, "--capture-process-fixture", scenario]
            : ["--capture-process-fixture", scenario];
        var oldError = Console.Error;
        using var visible = new StringWriter();
        Console.SetError(visible);
        try
        {
            var runner = new NativeProcess();
            var delayed = new StringBuilder();
            using var input = new MemoryStream(new byte[1_048_576]);
            using var output = new MemoryStream();
            var successLog = Path.Combine(root, "delayed-private.log");
            var outcome = await runner.RunWithIo(executable, Args("close-early"), root, successLog, 15,
                null, new NativeProcessIo(input, output, 8, () => { })
                { ObserveStandardError = text => delayed.Append(text) }, default, 8192);
            check(!outcome.InputTransferredCompletely && delayed.ToString().Contains("bubo-capture-guard 0", StringComparison.Ordinal)
                && output.ToArray().SequenceEqual((byte[])[2, 3, 4]),
                "early input closure is retained until delayed raw and guard streams drain");
            check(visible.ToString().Length == 0 && File.ReadAllText(successLog).Contains("private-fixture", StringComparison.Ordinal),
                "successful owned decoder diagnostics remain in the private log");

            var failureLog = Path.Combine(root, "failed-private.log");
            var privateFailure = false;
            try
            {
                _ = await runner.RunWithIo(executable, Args("fail"), root, failureLog, 15, null,
                    new NativeProcessIo(null, Stream.Null, 8, () => { }), default, 8192);
            }
            catch (InvalidOperationException error)
            {
                privateFailure = error.Message.Contains("exited 7", StringComparison.Ordinal)
                    && !error.Message.Contains(root, StringComparison.Ordinal)
                    && !error.Message.Contains("private-fixture", StringComparison.Ordinal);
            }
            check(privateFailure && visible.ToString().Length == 0
                && File.ReadAllText(failureLog).Contains("private-fixture", StringComparison.Ordinal),
                "failed owned decoder diagnostics and the absolute log path remain private");

            using var canceledInput = new MemoryStream(new byte[1_048_576]);
            using var cancellation = new CancellationTokenSource(500);
            var canceled = false;
            try
            {
                _ = await runner.RunWithIo(executable, Args("cancel"), root, Path.Combine(root, "cancel-private.log"), 15, null,
                    new NativeProcessIo(canceledInput, Stream.Null, 8, () => { }), cancellation.Token, 8192);
            }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && runner.LastRetirementConfirmed, "canceled stream admission retires its child while guard delivery is pending");
        }
        finally { Console.SetError(oldError); }
    }

    internal static async Task<int> Worker(string scenario)
    {
        if (scenario is "close-early" or "cancel")
        {
            if (OperatingSystem.IsWindows()) CloseHandle(GetStdHandle(-10));
            else Close(0);
            await Task.Delay(scenario == "cancel" ? 10_000 : 150);
        }
        Console.Error.WriteLine("private-fixture");
        if (scenario == "fail") return 7;
        Console.Error.WriteLine("bubo-capture-guard 0");
        await Console.OpenStandardOutput().WriteAsync(new byte[] { 2, 3, 4 });
        return 0;
    }

    static bool Refused(Action operation)
    {
        try { operation(); return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    [DllImport("libc", EntryPoint = "close")]
    static extern int Close(int descriptor);
    [DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int stream);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);
}
