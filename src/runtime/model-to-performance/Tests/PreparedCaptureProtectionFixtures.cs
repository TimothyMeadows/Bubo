using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class PreparedCaptureProtectionFixtures
{
    internal static async Task Run(Action<bool, string> check)
    {
        var parent = Path.GetFullPath(".bubo/test-temp");
        Directory.CreateDirectory(parent);
        var root = Path.Combine(parent, "capture-protection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            if (PerformanceDirectoryMove.NativePlatformSupported)
            {
                await SourceCanOnlyDeliverAdmittedBytes(root, check);
                foreach (var mutation in new[] { "consent", "context", "tool", "expiry" })
                    await AuthorityRejectsChanges(root, mutation, check);
                foreach (var checkpoint in new[] { PreparedCaptureCompletion.Checkpoint.Staged, PreparedCaptureCompletion.Checkpoint.Published })
                    foreach (var mutation in new[] { "original", "selection", "request", "tool", "context", "consent", "claim", "claim-deleted" })
                        await AuthorityRejectsChanges(root, mutation, check, checkpoint);
                foreach (var mutation in new[] { "selection", "capture" })
                    await AuthorityRejectsChanges(root, mutation, check, PreparedCaptureCompletion.Checkpoint.Published, duringRawScan: true);
                await PreparedCaptureProcessFixtures.Run(root, check);
            }
            var request = new PreparedCaptureDecode("ffmpeg", "clip.mov", "mov", 0, 4096, 4096, 10,
                "frames.rgb", "timestamps.txt", "decode.log");
            check(FfmpegPreparedCapture.RawByteCeiling(request) == 503_316_480
                && Rejected(() => FfmpegPreparedCapture.RawByteCeiling(request with { MaximumFrames = 11 }), "raw byte ceiling"),
                "decoder RGB budget accepts ten 4096-square frames and cannot reserve an eleventh");
            var maximum = request with { Width = 2, Height = 2, MaximumFrames = 6000 };
            var arguments = FfmpegPreparedCapture.Arguments(maximum);
            check(arguments.Contains("6000") && !arguments.Any(value => value.Contains("6001", StringComparison.Ordinal))
                && arguments.Contains("2") && arguments.Contains("pipe:1")
                && Rejected(() => FfmpegPreparedCapture.RawByteCeiling(maximum with { MaximumFrames = 6001 }), "frame or raster"),
                "maximum decode can only output 6000 RGB frames and uses a separate two-packet overflow check");
            using var source = new MemoryStream([1, 2, 3, 4, 5]);
            using var bounded = new MemoryStream();
            var rejected = await Reject(() => NativeProcess.CopyBoundedOutput(source, bounded, 4, default), "exact byte ceiling");
            check(rejected && bounded.ToArray().SequenceEqual((byte[])[1, 2, 3, 4]),
                "owned binary output reads only one overflow byte and retains no byte past the declared ceiling");
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == parent) Directory.Delete(root, recursive: true);
        }
    }

    static async Task SourceCanOnlyDeliverAdmittedBytes(string root, Action<bool, string> check)
    {
        var source = Path.Combine(root, "clip.mov");
        var original = new byte[] { 5, 8, 13, 21, 34 };
        await File.WriteAllBytesAsync(source, original);
        var request = new PreparedCaptureDecode("unused", source, "mov", 0, 2, 2, 1,
            Path.Combine(root, "frames.rgb"), "unused", "unused")
        {
            SourceBytes = original.Length, SourceSha256 = Workspace.Hash(source)
        };
        using var pin = await PreparedCaptureSource.Pin(request, default);
        if (OperatingSystem.IsWindows())
        {
            bool Refused(Action change)
            {
                try { change(); return false; }
                catch (IOException) { return true; }
            }
            File.Move(source, source + ".approved");
            await File.WriteAllBytesAsync(source, [0, 0, 0, 0, 0]);
            var temporary = Directory.GetFiles(root, "private-capture-*.snapshot").Single();
            var deniedWrite = Refused(() => File.WriteAllBytes(temporary, [0, 0, 0, 0, 0]));
            var deniedReplacement = Refused(() => File.Move(temporary, temporary + ".renamed"));
            using var copy = new MemoryStream();
            await pin.StandardInput!.CopyToAsync(copy);
            check(deniedWrite && deniedReplacement && pin.Address == "pipe:0" && copy.ToArray().SequenceEqual(original),
                "Windows feeds the exact share-protected snapshot after original pathname replacement");
            pin.Dispose();
            check(!File.Exists(temporary), "Windows deletes the private media snapshot when the owning descriptor closes");
            CheckWindowsSourceReparse(root, check);
        }
        else
        {
            var tampered = await Reject(() => PreparedCaptureSource.Pin(request, default, address =>
            {
                using var writer = File.OpenWrite(address);
                writer.WriteByte(99);
            }), "differs from authorized bytes");
            check(tampered, "Linux rehashes the sealed descriptor and refuses a mutation during snapshot copying");
            File.Move(source, source + ".approved");
            await File.WriteAllBytesAsync(source, [0, 0, 0, 0, 0]);
            var sealedWriteRejected = false;
            try { await File.WriteAllBytesAsync(pin.Address, [3]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { sealedWriteRejected = true; }
            check(sealedWriteRejected && pin.StandardInput is null && (await File.ReadAllBytesAsync(pin.Address)).SequenceEqual(original),
                "Linux decoder-side proc FD still reads sealed authorized bytes after pathname replacement");
            CheckLinuxSourceReparse(root, check);
        }
    }

    static void CheckLinuxSourceReparse(string root, Action<bool, string> check)
    {
        var parent = Path.Combine(root, "capture-parent");
        var relocated = parent + "-relocated";
        var external = Path.Combine(root, "unapproved");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(external);
        var source = Path.Combine(parent, "clip.mov");
        File.WriteAllText(source, "exact capture bytes");
        File.WriteAllText(Path.Combine(external, "clip.mov"), "foreign bytes");
        var redirected = false;
        var rejected = false;
        try
        {
            using var _ = NativePerformanceDirectoryMover.OpenPhysicalReadFile(source, opening =>
            {
                if (opening != parent) return;
                Directory.Move(parent, relocated);
                Directory.CreateSymbolicLink(parent, external);
                redirected = File.ReadAllText(source) == "foreign bytes";
            });
        }
        catch (IOException) when (redirected) { rejected = true; }
        check(rejected && File.ReadAllText(Path.Combine(relocated, "clip.mov")) == "exact capture bytes",
            "Linux source admission refuses a parent link inserted immediately before the descriptor lookup");
    }

    static void CheckWindowsSourceReparse(string root, Action<bool, string> check)
    {
        var ancestor = Path.Combine(root, "verified");
        var outside = Path.Combine(root, "unapproved");
        Directory.CreateDirectory(ancestor);
        Directory.CreateDirectory(outside);
        var source = Path.Combine(ancestor, "movie.mov");
        var foreign = Path.Combine(outside, "movie.mov");
        File.WriteAllText(source, "admitted bytes");
        File.WriteAllText(foreign, "foreign bytes");
        var attached = false;
        var ordinaryOpenRedirected = false;
        var rejected = false;
        try
        {
            using var _ = NativePerformanceDirectoryMover.OpenPhysicalReadFile(source, path =>
            {
                if (path != source) return;
                File.Move(source, source + ".replace-window");
                File.Move(source + ".replace-window", Path.Combine(outside, "approved-original.mov"));
                DirectoryMoveTests.SetJunction(ancestor, outside);
                attached = true;
                ordinaryOpenRedirected = File.ReadAllText(source) == "foreign bytes";
            });
        }
        catch (IOException) when (attached) { rejected = true; }
        finally { if (attached) DirectoryMoveTests.SetJunction(ancestor, null); }
        check(attached && ordinaryOpenRedirected && rejected && File.ReadAllText(foreign) == "foreign bytes",
            "Windows source admission refuses a junction inserted after the physical parent was opened");
    }

    static async Task AuthorityRejectsChanges(string root, string mutation, Action<bool, string> check,
        PreparedCaptureCompletion.Checkpoint? checkpoint = null, bool duringRawScan = false)
    {
        var phase = checkpoint?.ToString().ToLowerInvariant();
        var attemptId = phase is null ? mutation : (duringRawScan ? "raw-scan-" : phase + "-") + mutation;
        var scope = Path.Combine(root, "mutate-" + attemptId);
        Directory.CreateDirectory(Path.Combine(scope, "input"));
        const string task = "capture-fixture";
        const string output = ".hephaera/.cache/tasks/" + task + "/performance-capture";
        var tool = Path.Combine(scope, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        var source = Path.Combine(scope, "input", "original.mov");
        File.WriteAllText(tool, "registered fixture executable");
        File.WriteAllText(source, "exact fixture video");
        var workspace = new Workspace(scope);
        var sourceRef = new FileIdentity("input/original.mov", Workspace.Hash(source));
        var selection = PerformanceJson.Write(workspace, "input/selection.json", new CapturePreparationSelection(
            PerformanceService.CaptureSelectionSchema, sourceRef, "fixture", 0, 2, 2, new(1, 1000), new(0), new(0),
            new(24_000, new(24_000)), false, [new CapturePreparationFrame(new(0), "shot", [0, 0, 2, 2])]));
        var toolHash = Workspace.Hash(tool);
        var expires = DateTimeOffset.UtcNow.AddSeconds(mutation == "expiry" ? 3 : 60);
        var consent = PerformanceJson.Write(workspace, "input/consent.json", new CapturePreparationAuthorization(
            PerformanceService.CaptureConsentSchema, task, "model-to-performance", "prepare-gnm-capture",
            sourceRef, selection, "fixture", toolHash, expires, true));
        var request = PerformanceJson.Write(workspace, "input/request.json", new PerformanceRequest(
            "bubo-performance-request/v1", attemptId, "prepare-capture") { PrepareCapture = new(sourceRef, selection, consent, tool) });
        var state = PerformanceJson.Write(workspace, "context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = scope, task,
            roots = new { state = output, staging = "staging", inputs = new[] { "input" } },
            policy = new { pipeline = "BLENDER", styleSha256 = new string('a', 64),
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default",
                    definitionSha256 = new string('b', 64), registrySha256 = new string('c', 64) } },
            tools = new[] { new { path = tool, sha256 = toolHash } },
            references = new[] { (consent, "consent"), (selection, "input"), (sourceRef, "input"), (request, "input") }
                .Select(pair => new { pair.Item1.Path, pair.Item1.Sha256, kind = pair.Item2 }),
            budgets = new { timeoutSeconds = 30, maxLogBytes = 8192 }
        });
        var context = HostExecutionContext.Load(scope, state.Path);
        var reachedMutation = false;
        var attempt = output + "/attempts/" + attemptId;
        var publishedMarker = workspace.Resolve(attempt + "/completed.json");
        var claim = workspace.Resolve(attempt + "/request-receipt.json");
        var mutationPrevented = false;
        var fixtureDecoder = new CompleteFixtureDecoder();
        IPreparedCaptureDecoder decoder = checkpoint is null
            ? new FfmpegPreparedCapture(context, mutation == "tool" ? Mutate : null, Mutate)
            : fixtureDecoder;
        var service = new PerformanceService(new Workspace(scope, context), context, new string('a', 64),
            null!, null!, null!, new NativePerformanceDirectoryMover(), decoder)
        {
            CaptureCompletionCheckpoint = (at, _) =>
            {
                if (at != checkpoint || duringRawScan) return;
                if (File.Exists(publishedMarker) != (at == PreparedCaptureCompletion.Checkpoint.Published))
                    throw new Exception("The configured authority mutation did not reach the expected receipt boundary.");
                Mutate();
            },
            CaptureFinalRawVerification = duringRawScan ? () =>
            {
                if (!File.Exists(publishedMarker)) throw new Exception("The final raw scan did not reach receipt confirmation.");
                try { Mutate(); }
                catch (IOException) when (OperatingSystem.IsWindows()) { mutationPrevented = true; }
                catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { mutationPrevented = true; }
            } : null
        };
        if (duringRawScan)
        {
            if (OperatingSystem.IsWindows())
            {
                await Execute();
                check(reachedMutation && mutationPrevented && File.Exists(publishedMarker),
                    $"the held Windows {mutation} file cannot be replaced during the final raw RGB scan");
            }
            else
            {
                check(await Reject(Execute, "changed during receipt verification") && reachedMutation && !File.Exists(publishedMarker),
                    $"Linux detects a concurrent {mutation} replacement during the final raw RGB scan and retires completion");
            }
            return;
        }
        var rejected = mutation switch
        {
            "original" or "selection" or "request" or "consent" => await Reject(Execute, "Host reference"),
            "context" => await Reject(Execute, "Host context hash changed"),
            "tool" => await Reject(Execute, checkpoint is null ? "differs from authorized bytes" : "Registered tool hash changed"),
            "claim" => await Reject(Execute, "Retained capture output differs"),
            "claim-deleted" => await RejectMissingClaim(),
            "expiry" => await RejectExpired(),
            _ => false
        };
        check(rejected && reachedMutation && !File.Exists(publishedMarker) && (checkpoint is null || fixtureDecoder.Ran),
            phase is not null ? $"actual performance service rejects changed {mutation} at the {phase} receipt boundary"
                : mutation == "tool" ? "actual performance service rejects changed bytes while acquiring the decoder image"
                : "actual performance service rejects the " + mutation + " mutation during image revalidation before launch");
        async Task Execute() => _ = await service.Execute("prepare-capture", request.Path, default);
        async Task<bool> RejectMissingClaim()
        {
            try { await Execute(); return false; }
            catch (IOException) when (!File.Exists(claim)) { return true; }
        }
        async Task<bool> RejectExpired()
        {
            try { await Execute(); return false; }
            catch (OperationCanceledException) { return true; }
            catch (InvalidOperationException error) when (error.Message.Contains("consent expired", StringComparison.Ordinal)) { return true; }
        }
        void Mutate()
        {
            reachedMutation = true;
            switch (mutation)
            {
                case "original": Substitute(source); break;
                case "selection": Substitute(workspace.Resolve(selection.Path)); break;
                case "request": Substitute(workspace.Resolve(request.Path)); break;
                case "consent": Substitute(workspace.Resolve(consent.Path)); break;
                case "context": Substitute(workspace.Resolve(state.Path), replace: phase is not null); break;
                case "tool": Substitute(tool); break;
                case "claim": Substitute(claim); break;
                case "claim-deleted": File.Delete(claim); break;
                case "capture": Substitute(workspace.Resolve(attempt + "/capture.npy")); break;
                case "expiry":
                    var wait = expires - DateTimeOffset.UtcNow;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait + TimeSpan.FromMilliseconds(30));
                    break;
            }
        }
    }

    static void Substitute(string file, bool replace = true)
    {
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 0x11;
        if (replace) File.Move(file, file + ".admitted");
        File.WriteAllBytes(file, bytes);
    }

    sealed class CompleteFixtureDecoder : IPreparedCaptureDecoder
    {
        internal bool Ran { get; private set; }

        public Task<PreparedCaptureDecoded> Decode(PreparedCaptureDecode request, CancellationToken cancellation)
        {
            request.BeforeDecoderStart!();
            cancellation.ThrowIfCancellationRequested();
            File.WriteAllBytes(request.Pixels, new byte[12]);
            File.WriteAllText(request.Timestamps, "0 0 0 1/1000 12\n");
            Ran = true;
            return Task.FromResult(new PreparedCaptureDecoded(Workspace.Hash(request.Pixels), Workspace.Hash(request.Timestamps)));
        }
    }

    static async Task<bool> Reject(Func<Task> work, string message)
    {
        try { await work(); return false; }
        catch (InvalidOperationException error) { return error.Message.Contains(message, StringComparison.OrdinalIgnoreCase); }
    }

    static bool Rejected(Action work, string message)
    {
        try { work(); return false; }
        catch (InvalidOperationException error) { return error.Message.Contains(message, StringComparison.OrdinalIgnoreCase); }
    }
}
