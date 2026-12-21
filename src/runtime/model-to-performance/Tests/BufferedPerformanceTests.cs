using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class BufferedPerformanceTests
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject, string? streamCli)
    {
        var root = Path.Combine(Environment.CurrentDirectory, ".bubo", "buffered-performance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var fixture = new Workspace(root);
        FileIdentity Save<T>(string file, T value)
        {
            File.WriteAllBytes(fixture.Resolve(file), JsonSerializer.SerializeToUtf8Bytes(value, Workspace.Json));
            return new FileIdentity(file, fixture.HashProjectFile(file));
        }

        var samples = Enumerable.Range(1, 12).Select(index => index / 20f).ToArray();
        var exactPcm = new[] { -.5f, -.25f }.Concat(samples).Append(.9f).ToArray();
        File.WriteAllBytes(fixture.Resolve("inputs/wav.wav"), WriteWave(exactPcm, channels: 1));
        var wav = new FileIdentity("inputs/wav.wav", fixture.HashProjectFile("inputs/wav.wav"));
        var style = Save("inputs/style.json", new { fixture = "buffered-live" });
        var take = new BufferedFaceTake("bubo-buffered-face-take/v1", new string('a', 64),
            new Clock(24_000, new Tick(12)), ["jaw-open"], [.1f],
            [new(new Tick(0), [.1f]), new(new Tick(2), [.4f]), new(new Tick(4), [.8f]),
             new(new Tick(6), [.7f]), new(new Tick(8), [.5f]), new(new Tick(10), [.3f]), new(new Tick(12), [.1f])]);
        var face = Save("inputs/face.json", take);
        var clock = new TestTime();
        var limits = new LivePerformanceLimits(24_000, 1, 8, 4, 4, 2, 2, 1, 2, 20,
            TimeSpan.FromSeconds(10), LiveUnderrun.HoldThenRelease);
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 1);

        BufferedPerformanceAdmission Admit(FileIdentity voice, FileIdentity performance) => new(
            "bubo-buffered-live-admission/v1", "fixture", "model-to-performance-buffered-live",
            true, clock.GetUtcNow().AddSeconds(8), voice, performance, new Tick(2), new Tick(14));
        var approval = Save("inputs/admission.json", Admit(wav, face));
        var request = new BufferedPerformanceOpen("bubo-buffered-live-open/v1", true, ticket, wav, face,
            approval, new Tick(2), new Tick(14), limits);

        (Workspace Workspace, FileIdentity Request, FileIdentity? Launch) Prepare(BufferedPerformanceOpen selection,
            bool includeAdmission = true, string? endpoint = null, long? maxPrivateBytes = null)
        {
            var requestRef = Save("inputs/open.json", selection);
            var refs = new List<object>
            {
                new { style.Path, style.Sha256, kind = "policy" },
                new { selection.Wav.Path, selection.Wav.Sha256, kind = "input" },
                new { selection.Face.Path, selection.Face.Sha256, kind = "input" },
                new { requestRef.Path, requestRef.Sha256, kind = "input" }
            };
            if (includeAdmission) refs.Add(new { selection.Admission.Path, selection.Admission.Sha256, kind = "rights" });
            FileIdentity? launch = null;
            if (endpoint is not null)
            {
                launch = Save("inputs/launch.json", new PerformanceRequest("bubo-performance-request/v1", "buffered-fixture",
                    "stream", Stream: new BufferedStreamRequest(true, requestRef, endpoint)));
                refs.Add(new { launch.Path, launch.Sha256, kind = "input" });
            }
            const string contextPath = "host.json";
            var budgets = new Dictionary<string, long> { ["timeoutSeconds"] = 30, ["maxLogBytes"] = 65536 };
            if (maxPrivateBytes is { } memory) budgets["maxPrivateBytes"] = memory;
            _ = Save(contextPath, new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "fixture",
                roots = new { state = "state", staging = "staging", tools = Array.Empty<string>(), inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                policy = new
                {
                    pipeline = "BLENDER", styleSha256 = style.Sha256, libraries = Array.Empty<string>(),
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('b', 64), registrySha256 = new string('c', 64) }
                },
                references = refs, tools = Array.Empty<string>(), budgets,
                permissions = new { promotion = false, provisioning = false }
            });
            var workspace = new Workspace(root, HostExecutionContext.Load(root, contextPath));
            return (workspace, requestRef, launch);
        }

        BufferedPerformanceTransport Open(BufferedPerformanceOpen selection, bool includeAdmission = true, long? maxPrivateBytes = null)
        {
            var inputs = Prepare(selection, includeAdmission, maxPrivateBytes: maxPrivateBytes);
            return BufferedPerformanceTransport.Open(inputs.Workspace, inputs.Request, clock);
        }

        reject(() => Open(request with { OptIn = false }), "prepared transport requires explicit opt-in");
        reject(() => Open(request, includeAdmission: false), "prepared transport needs the exact host admission");
        reject(() => Open(request with { PlayableStart = new Tick(1) }), "a revised playable offset needs its own exact authorization");
        RejectsMemory(request, 512 * 1024, "registered JSON packet");
        RejectsMemory(request with { Limits = limits with { Capacity = 72_000 } }, 700_000, "decoded PCM and playback queues");
        var mismatched = Save("inputs/wrong-clock.json", take with { Clock = new Clock(16_000, new Tick(12)) });
        var mismatchAdmission = Save("inputs/wrong-clock-admission.json", Admit(wav, mismatched));
        reject(() => Open(request with { Face = mismatched, Admission = mismatchAdmission }), "prepared transport rejects different face and audio clocks");
        var sparse = Save("inputs/sparse.json", take with { Frames = [take.Frames[0], take.Frames[^1]] });
        var sparseAdmission = Save("inputs/sparse-admission.json", Admit(wav, sparse));
        reject(() => Open(request with { Face = sparse, Admission = sparseAdmission }), "prepared sparse take cannot deadlock during negotiated startup");
        var alteredApproval = Save("inputs/expired.json", Admit(wav, face) with { ExpiresAt = clock.GetUtcNow() });
        reject(() => Open(request with { Admission = alteredApproval }), "expired prepared voice/face authorization blocks receiving");

        var sparseAfterStart = Save("inputs/sparse-after-start.json", take with { Frames = [take.Frames[0], take.Frames[1], take.Frames[^1]] });
        var sparseAfterStartAdmission = Save("inputs/sparse-after-start-admission.json", Admit(wav, sparseAfterStart));
        using (var wideGap = Open(request with { Face = sparseAfterStart, Admission = sparseAfterStartAdmission }))
        {
            var beginning = new float[4];
            var gapPose = new float[1];
            check(wideGap.PushAudio(ticket, 0, new Tick(0), 4).Status == LiveInputResult.Accepted
                && wideGap.ReadForPlayback(ticket, beginning) == 4 && beginning.SequenceEqual(samples[..4])
                && wideGap.Present(ticket, new Tick(3), gapPose) == LivePoseResult.Applied
                && Math.Abs(gapPose[0] - .37f) < 1e-6f,
                "sparse prepared interpolation uses a right key beyond the PCM write cursor");
        }

        using var live = Open(request);
        var audio = new[] { 1f, 1f, 1f, 1f };
        var pose = new[] { 1f };
        check(live.Info.Clock == take.Clock && live.Info.RigFingerprint == take.RigFingerprint
            && live.ReadForPlayback(ticket, audio) == 0 && audio.All(value => value == 0),
            "prepared local port binds exact rig and sample clock and stays silent before startup");
        reject(() => live.Flush(ticket), "prepared flush enforces the authorized audio length");
        var ack = live.PushAudio(ticket, 0, new Tick(0), 4);
        check(ack == new BufferedAudioAck(ticket, LiveInputResult.Accepted, 1, new Tick(4), 4, 4),
            "prepared transport acknowledges the exact enqueue and next sequence");
        reject(() => live.PushAudio(ticket, 0, new Tick(0), 4), "prepared transport rejects a duplicate chunk sequence");
        reject(() => live.PushAudio(ticket, 2, new Tick(4), 4), "prepared transport rejects a missing chunk sequence");
        _ = live.PushAudio(ticket, 1, new Tick(4), 4);
        var retry = live.PushAudio(ticket, 2, new Tick(8), 4);
        check(retry.Status == LiveInputResult.Backpressure && retry.NextSequence == 2 && retry.NextStart == new Tick(8)
            && retry.AcceptedFrames == 0 && retry.AvailableFrames == 0, "prepared backpressure keeps the exact retry position");
        check(live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[..4])
            && live.Present(ticket, new Tick(3), pose) == LivePoseResult.Applied && Math.Abs(pose[0] - .6f) < 1e-6f,
            "prepared playback uses exact trimmed PCM and samples face against actual played time");
        check(live.PushAudio(ticket, 2, new Tick(8), 4).Status == LiveInputResult.Accepted
            && live.Flush(ticket) == new Tick(12) && live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[4..8])
            && live.Present(ticket, new Tick(8), pose) == LivePoseResult.Applied && Math.Abs(pose[0] - .5f) < 1e-6f,
            "prepared wraparound, facial backpressure and flush retain the exact timeline");
        reject(() => live.Close(ticket), "prepared close waits for presented samples");
        check(live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[8..])
            && live.Present(ticket, new Tick(12), pose) == LivePoseResult.Ended && pose[0] == .1f
            && live.Close(ticket) && live.Close(ticket), "prepared terminal output returns to neutral and closes idempotently");

        var replacement = ticket with { Generation = 2 };
        using var next = Open(request with { Ticket = replacement });
        check(!next.Cancel(ticket) && next.PushAudio(ticket, 0, new Tick(0), 4).Status == LiveInputResult.Stale
            && next.PushAudio(replacement, 0, new Tick(0), 4).Status == LiveInputResult.Accepted,
            "late chunks and cancellation cannot affect a replacement generation");
        clock.Advance(TimeSpan.FromSeconds(9));
        check(next.ReadForPlayback(replacement, audio) == 0 && audio.All(value => value == 0)
            && next.Present(replacement, new Tick(1), pose) == LivePoseResult.Stale && pose[0] == .1f,
            "expired buffered admission immediately releases the old audio and face output");

        var pipeTicket = ticket with { Generation = 3 };
        var pipeApproval = Save("inputs/pipe-admission.json", Admit(wav, face));
        var pipeInputs = Prepare(request with { Ticket = pipeTicket, Admission = pipeApproval });
        PipeChecks(pipeInputs.Workspace, pipeInputs.Request, pipeTicket, samples, clock, check).GetAwaiter().GetResult();
        if (streamCli is not null)
        {
            var endpoint = BufferedPerformancePipe.CreateEndpoint();
            var cliTicket = pipeTicket with { Generation = 4 };
            var cliApproval = Save("inputs/cli-admission.json", Admit(wav, face) with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1) });
            var cli = Prepare(request with { Ticket = cliTicket, Admission = cliApproval }, endpoint: endpoint);
            CliCheck(streamCli, cli.Workspace, cli.Request, cli.Launch!, cliTicket, endpoint, check).GetAwaiter().GetResult();
        }

        void RejectsMemory(BufferedPerformanceOpen selection, long maximum, string use)
        {
            var rejected = false;
            try { using var unused = Open(selection, maxPrivateBytes: maximum); }
            catch (InvalidOperationException error)
            {
                rejected = error.Message.Contains("host memory budget for " + use, StringComparison.Ordinal);
            }
            check(rejected, "prepared playback enforces the host memory budget for " + use);
        }
    }

    static async Task CliCheck(string cli, Workspace workspace, FileIdentity open, FileIdentity launch,
        BufferedPerformanceTicket ticket, string endpoint, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        var info = new ProcessStartInfo(Path.GetExtension(cli).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (info.FileName == "dotnet") info.ArgumentList.Add(cli);
        foreach (var argument in new[] { "model-to-performance", "stream", "--api-version", "2", "--root",
            workspace.Root, "--host-context", workspace.HostContext!.ContextPath, "--request", launch.Path })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("The protected stream CLI could not start.");
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = stopped.Token;
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            async Task<JsonElement> Send<T>(T value)
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, json) + "\n"), token);
                var line = await reader.ReadLineAsync(token) ?? throw new InvalidOperationException("The CLI fixture pipe closed.");
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.Clone();
            }
            var ready = await Send(new { schemaVersion = schema, operation = "open", request = open });
            check(ready.GetProperty("status").GetString() == "accepted", "published CLI opens its exact selected local prepared line");
            var pushed = await Send(new { schemaVersion = schema, operation = "push-audio", ticket, sequence = 0, position = "0", frames = 4 });
            var stoppedLine = await Send(new { schemaVersion = schema, operation = "cancel", ticket });
            check(pushed.GetProperty("status").GetString() == "accepted" && stoppedLine.GetProperty("status").GetString() == "accepted",
                "published CLI receives exact local pipe commands and cancels the selected generation");
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException("The protected stream CLI failed: " + await stderr);
            using var output = JsonDocument.Parse(await stdout);
            var value = output.RootElement;
            var data = value.GetProperty("data");
            var evidence = data.GetProperty("evidence");
            using var persisted = JsonDocument.Parse(File.ReadAllBytes(workspace.Resolve(evidence.GetProperty("path").GetString()!)));
            check(value.GetProperty("schemaVersion").GetString() == "bubo-execution-result/v1" && data.GetProperty("terminal").GetString() == "canceled"
                && persisted.RootElement.GetProperty("outcome").GetProperty("progress").GetProperty("queued").GetString() == "4",
                "stream CLI preserves a machine result and exact private closure evidence");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    static async Task PipeChecks(Workspace workspace, FileIdentity request, BufferedPerformanceTicket ticket,
        float[] source, TimeProvider time, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellation = stopped.Token;
        var endpoint = BufferedPerformancePipe.CreateEndpoint();
        check(PerformanceService.Capabilities()["bufferedPlayback"]?["endpointPrefix"]?.GetValue<string>() == BufferedPerformancePipe.EndpointPrefix
            && Encoding.UTF8.GetByteCount("/home/runner/work/Bubo/Bubo/.bubo/test-temp/CoreFxPipe_" + endpoint) <= 107,
            "the generated pipe fits Linux socket paths from the standard repository-local fixture root");
        var server = BufferedPerformancePipe.ServeOnce(workspace, endpoint, time, cancellation);
        await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(cancellation); }
        catch (OperationCanceledException) when (server.IsFaulted)
        {
            await server;
            throw;
        }
        using var reader = new StreamReader(pipe, leaveOpen: true);

        async Task<JsonElement> Send<T>(T value)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, json) + "\n");
            await pipe.WriteAsync(bytes, cancellation);
            var line = await reader.ReadLineAsync(cancellation) ?? throw new InvalidOperationException("The local fixture pipe closed.");
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }

        var opened = await Send(new { schemaVersion = schema, operation = "open", request });
        check(opened.GetProperty("status").GetString() == "accepted" && opened.GetProperty("data").GetProperty("maximumWireFrames").GetInt32() == 4,
            "current-user-only pipe opens one exact protected prepared line and negotiates its wire block");
        var ack = await Send(new { schemaVersion = schema, operation = "push-audio", ticket, sequence = 0, position = "0", frames = 4 });
        check(ack.GetProperty("status").GetString() == "accepted" && ack.GetProperty("data").GetProperty("nextStart").GetString() == "4",
            "pipe enqueue acknowledges the exact absolute position as a decimal tick");
        var bad = await Send(new { schemaVersion = schema, operation = "flush", ticket });
        check(bad.GetProperty("status").GetString() == "rejected", "pipe reports a recoverable incomplete flush without losing the pending audio");
        var audio = await Send(new { schemaVersion = schema, operation = "read-audio", ticket, frames = 4 });
        check(audio.GetProperty("data").GetProperty("samples").EnumerateArray().Select(value => value.GetSingle()).SequenceEqual(source[..4]),
            "pipe transports the exact admitted audio samples");
        var pose = await Send(new { schemaVersion = schema, operation = "present", ticket, position = "3" });
        check(pose.GetProperty("data").GetProperty("pose").GetString() == "Applied"
            && Math.Abs(pose.GetProperty("data").GetProperty("values")[0].GetSingle() - .6f) < 1e-6,
            "pipe returns a face evaluated at the actual played sample position");
        var stale = await Send(new { schemaVersion = schema, operation = "cancel", ticket = ticket with { Generation = 1 } });
        var canceled = await Send(new { schemaVersion = schema, operation = "cancel", ticket });
        await server.WaitAsync(cancellation);
        check(stale.GetProperty("status").GetString() == "stale" && canceled.GetProperty("status").GetString() == "accepted"
            && await reader.ReadLineAsync(cancellation) is null,
            "pipe ignores the old generation, terminates on current cancel, and closes without leaked output");

        var invalidEndpoint = BufferedPerformancePipe.CreateEndpoint();
        var invalidServer = BufferedPerformancePipe.ServeOnce(workspace, invalidEndpoint, time, cancellation);
        await using var invalid = new NamedPipeClientStream(".", invalidEndpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await invalid.ConnectAsync(cancellation);
        await invalid.WriteAsync(new byte[8193], cancellation);
        var bounded = false;
        try { await invalidServer.WaitAsync(cancellation); }
        catch (JsonException error) { bounded = error.Message.Contains("byte bound", StringComparison.Ordinal); }
        check(bounded, "pipe rejects a command exceeding its byte ceiling before opening any take");
    }

    static byte[] WriteWave(float[] samples, ushort channels)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * 4);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)3);
        writer.Write(channels);
        writer.Write(24_000);
        writer.Write(24_000 * channels * 4);
        writer.Write((ushort)(channels * 4));
        writer.Write((ushort)32);
        writer.Write("data"u8);
        writer.Write(samples.Length * 4);
        foreach (var sample in samples) writer.Write(sample);
        return buffer.ToArray();
    }

    sealed class TestTime : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(ticks);
        public void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }
}
