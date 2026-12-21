using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;

internal static class GnmDispatchFixtures
{
    const string MediaState = ".hephaera/.cache/local-media/shared-state";
    static readonly string Build = new('b', 64);
    static readonly Clock Clock = new(1_000, new Tick(100));
    static readonly GnmBinding[] Bindings = [new("eyes_closed_l", "blink.left", 0)];
    static readonly GnmPose Pose = new("WINK_LEFT", "123", [new(new Tick(0), 0), new(new Tick(50), 1), new(new Tick(100), 0)]);

    internal static async Task Run(Action<bool, string> check)
    {
        var parent = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".bubo", "gnm-dispatch-fixtures"));
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestClosedInstallation(root, check);
            var firstSource = Write(root, "inputs/source.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose));
            var first = new Worker(root);
            var output = await Dispatch(root, "fixture-a", firstSource, first);
            using var payload = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(output.Data, Workspace.Json));
            check(first.Launches == 1 && payload.RootElement.GetProperty("stage").GetString() == "inferred-track"
                && !payload.RootElement.GetProperty("qualified").GetBoolean(), "GNM owned pose transport publishes an explicitly unqualified canonical fixture");
            var differentTask = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-b", firstSource, differentTask), "allowance for this source is exhausted");
            check(differentTask.Launches == 0 && Claims(root, "gnm-head", firstSource) == 1, "GNM source allowance cannot reset across tasks");
            await Reject(() => Dispatch(root, "fixture-b", firstSource, differentTask, mediaState: MediaState + "-alternate"), "canonical shared media ledger");
            check(differentTask.Launches == 0, "GNM cannot select a new ledger root to reset a source allowance");

            var alternate = Write(root, "inputs/alternate.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "456" }));
            var expired = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-c", alternate, expired, expiresAt: DateTimeOffset.UnixEpoch), "Current GNM source authority");
            check(expired.Launches == 0 && Claims(root, "gnm-head", alternate) == 0, "GNM expired source authority fails before consuming an attempt");
            var badOutput = new Worker(root, wrongClock: true);
            await Reject(() => Dispatch(root, "fixture-c", alternate, badOutput), "track kind, clock or channel count");
            check(badOutput.Launches == 1 && Claims(root, "gnm-head", alternate) == 1 && !File.Exists(Path.Combine(root, badOutput.Attempt!, "receipt.json")),
                "GNM invalid worker output preserves the reserved attempt and emits no accepted receipt");

            var interruption = Write(root, "inputs/interrupted.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "789" }));
            using var cancellation = new CancellationTokenSource();
            var cancelled = new Worker(root, cancel: cancellation);
            try { _ = await Dispatch(root, "fixture-c", interruption, cancelled, cancellation: cancellation.Token); }
            catch (OperationCanceledException) { }
            check(cancellation.IsCancellationRequested && Claims(root, "gnm-head", interruption) == 1
                && !File.Exists(Path.Combine(root, cancelled.Attempt!, "receipt.json")), "GNM cancellation leaves the owned claim and no accepted receipt");

            var video = Write(root, "inputs/original.mp4", new { fixture = "not a decoded recording" });
            var rgb = Write(root, "inputs/prepared.npy", new { fixture = "RGB" });
            var timing = Write(root, "inputs/timeline.json", new { fixture = "presentation" });
            var capture = new GnmCapture(video, rgb, timing, "performer-a", "cpu", "edge_xxs", 450, true, 80);
            var prepared = Write(root, "inputs/capture.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Capture: capture));
            var captured = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-d", prepared, captured, capture, performer: "performer-b"), "selected performer");
            check(captured.Launches == 0, "GNM capture must bind consent to the exact selected performer");
            _ = await Dispatch(root, "fixture-d", prepared, captured, capture);
            var otherCapture = capture with { Timeline = Write(root, "inputs/another-timeline.json", new { fixture = "edited presentation" }) };
            var reEdit = Write(root, "inputs/re-edit.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Capture: otherCapture));
            await Reject(() => Dispatch(root, "fixture-e", reEdit, new Worker(root), otherCapture), "allowance for this source is exhausted");
            check(Claims(root, "gnm-prediction", video) == 1, "GNM prepared capture edits do not reset the original video's allowance");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static void TestClosedInstallation(string root, Action<bool, string> check)
    {
        const string toolRoot = "local-tools/gnm-closure";
        const string runtime = toolRoot + "/runtime";
        const string site = runtime + "/Lib/site-packages";
        var files = new[] { runtime + "/python.exe", runtime + "/python312.dll", runtime + "/python312.zip",
            site + "/gnm/gnm_specs.py", site + "/numpy/__init__.py", site + "/jax/__init__.py", site + "/ai_edge_litert/__init__.py",
            toolRoot + "/NOTICE", toolRoot + "/head.npz", toolRoot + "/mapper.tflite", toolRoot + "/metadata.json", toolRoot + "/decoder.npz" }
            .Select(file => Write(root, file, new { fixture = true })).ToArray();
        var install = new GnmInstallation("bubo-gnm-installation/v1", PerformanceService.GnmSourceRevision, "win-x64", "gnm-head", "fixture",
            "3.12.1", toolRoot, files[0], site, files[7], new GnmModels(files[8], files[9], files[11]), files);
        var policy = Write(root, "inputs/closure-policy.json", new { fixture = true });
        var contextFile = Write(root, "closure-context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "closure-fixture",
            roots = new { state = "state", staging = "staging", mediaState = MediaState, tools = new[] { toolRoot },
                inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default" }, libraries = Array.Empty<string>() },
            references = new[] { Reference(policy, "policy") },
            tools = new[] { new { path = Path.Combine(root, files[0].Path), files[0].Sha256, kind = "python" } },
            budgets = new { timeoutSeconds = 30, maxLogBytes = 32768, maxPrivateBytes = 268435456 }
        });
        var host = Bubo.Host.HostExecutionContext.Load(root, contextFile.Path);
        var worker = new GnmPerformanceWorker(new Workspace(root, host), host, new AuditedResources(root, Build));
        check(worker.VerifyInstallation(install, "poses", default).Length == files.Length,
            "GNM exact closed installation inventory verifies without executing a fixture tool");
        var extra = Write(root, site + "/unregistered.pth", new { fixture = true });
        RejectClosure("unexpected entry", "GNM rejects unexpected installation files before process admission");
        File.Delete(Path.Combine(root, extra.Path));
        _ = Write(root, files[8].Path, new { fixture = "changed model bytes" });
        RejectClosure("exact inventory", "GNM rejects changed registered model bytes before process admission");

        void RejectClosure(string expected, string message)
        {
            try { _ = worker.VerifyInstallation(install, "poses", default); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
            {
                check(true, message);
                return;
            }
            throw new InvalidOperationException("Expected GNM closure rejection: " + expected);
        }
    }

    static int Claims(string root, string backend, FileIdentity source)
    {
        var folder = Path.Combine(root, MediaState, "model-to-performance", "gnm", backend, source.Sha256);
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "claim-*.json").Length : 0;
    }

    static async Task Reject(Func<Task<PerformanceExecution<object>>> run, string expected)
    {
        try { _ = await run(); }
        catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected GNM rejection: " + expected);
    }

    static async Task<PerformanceExecution<object>> Dispatch(string root, string task, FileIdentity source, Worker worker,
        GnmCapture? capture = null, string? performer = null, DateTimeOffset? expiresAt = null, CancellationToken cancellation = default,
        string mediaState = MediaState)
    {
        var backend = capture is null ? "gnm-head" : "gnm-prediction";
        var operation = capture is null ? "poses" : "capture";
        var deadline = DateTimeOffset.UtcNow.AddDays(1);
        var metadata = Write(root, "inputs/policy.json", new { fixture = true });
        var installation = Write(root, "inputs/install.json", new GnmInstallation("bubo-gnm-installation/v1", PerformanceService.GnmSourceRevision,
            "win-x64", backend, "fixture-model", "3.12.1", "local-tools", metadata, "local-tools/site", metadata,
            new GnmModels(metadata, metadata), [], capture?.Preset));
        var terms = Write(root, "inputs/terms.json", new GnmTerms("bubo-gnm-terms/v1", task, "local-gnm-inference", backend,
            "fixture-model", installation, mediaState, deadline, true, 1));
        var authority = Write(root, "inputs/grant.json", new GnmAuthorization("bubo-gnm-source-authorization/v1", task, "model-to-performance",
            capture is null ? "gnm-pose" : "gnm-capture", source, expiresAt ?? deadline, true, capture?.Original, performer ?? capture?.Performer));
        var request = Write(root, "inputs/request.json", new PerformanceRequest("bubo-performance-request/v1", "synthetic-gnm", operation,
            Gnm: new GnmRequest(backend, installation, terms, source, authority)));
        var references = new List<object>
        {
            Reference(metadata, "policy"), Reference(installation, "input"), Reference(terms, "rights"), Reference(source, "input"),
            Reference(authority, capture is null ? "rights" : "consent"), Reference(request, "input")
        };
        if (capture is not null) references.AddRange([Reference(capture.Original, "input"), Reference(capture.Rgb, "input"), Reference(capture.Timeline, "input")]);
        var contextFile = Write(root, "context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
            roots = new { state = ".hephaera/.cache/tasks/" + task + "/performance-inference", staging = "staging/" + task,
                mediaState, inputs = new[] { "inputs" }, tools = Array.Empty<string>(), outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = metadata.Sha256, media = metadata,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64), registrySha256 = Build },
                libraries = Array.Empty<string>() },
            references, tools = Array.Empty<object>(), budgets = new { timeoutSeconds = 30, maxLogBytes = 32768, maxPrivateBytes = 268435456 }
        });
        var host = Bubo.Host.HostExecutionContext.Load(root, contextFile.Path);
        var service = new PerformanceService(new Workspace(root, host), host, Build, worker, worker, worker);
        return await service.Execute(operation, request.Path, cancellation);
    }

    static object Reference(FileIdentity identity, string kind) => new { identity.Path, identity.Sha256, kind };

    static FileIdentity Write<T>(string root, string relative, T value)
    {
        var file = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(value, Workspace.Json));
        return new FileIdentity(relative, Workspace.Hash(file));
    }

    private sealed class Worker(string root, bool wrongClock = false, CancellationTokenSource? cancel = null)
        : IPerformanceAuthoring, IPerformanceSpeech, IPerformanceGnm
    {
        public int Launches { get; private set; }
        public string? Attempt { get; private set; }
        public string VerifyBundle() => throw new InvalidOperationException("The GNM fixture never runs Blender.");
        public Task Run(string executable, string jobPath, string logPath, CancellationToken cancellation) => throw new InvalidOperationException("The GNM fixture never runs Blender.");
        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
            => throw new InvalidOperationException("The GNM fixture never runs Audio2Face.");

        public async Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
        {
            await reserve(cancellation);
            Launches++;
            Attempt = input.Attempt;
            cancel?.Cancel();
            cancellation.ThrowIfCancellationRequested();
            var track = new Track("bubo-face-track/v1", input.Operation == "poses" ? "authored" : "capture",
                wrongClock ? new Clock(Clock.Rate, new Tick(99)) : Clock, [new("blink.left", 0, [new(new Tick(50), 0.7)])]);
            var evidence = new { sourceRevision = PerformanceService.GnmSourceRevision, label = input.Source.Pose?.Label,
                seed = input.Source.Pose?.Seed, preset = input.Source.Capture?.Preset,
                accelerator = input.Source.Capture?.Accelerator, capturesAudio = false };
            return new GnmWorkerResult(Write(root, input.Attempt + "/worker-track.json", track),
                Write(root, input.Attempt + "/worker-evidence.json", evidence));
        }
    }
}
