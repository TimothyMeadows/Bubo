using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class Audio2EmotionConditioningTests
{
    static readonly Clock Clock = new(16_000, new Tick(2400));
    const string TaskId = "offline-conditioning-fixture";
    const string Sdk = "1ca0f02535ed774f5dbcd724a31cd486368dc783";
    const string Source = "92eab06c234b78ee3d5efe4762d0ac198cf39e085f942fe8e1065120e3d411b7";
    const string ModelRoot = "tools/conditioning";
    static readonly string Digest = new('f', 64);

    internal static async Task Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Audio2FaceSpeech.ValidateConditioningDescriptor(
            """{"networkInfoPath":"network_info.json","networkPath":"network.trt","modelConfigPath":"model_config.json"}"""u8);
        check(true, "the optional model descriptor resolves only the installed local plan and configuration");
        reject(() => Audio2FaceSpeech.ValidateConditioningDescriptor(
            """{"networkInfoPath":"network_info.json","networkPath":"../another.trt","modelConfigPath":"model_config.json"}"""u8),
            "conditioning rejects a plan outside its closed tool root");
        reject(() => Audio2FaceSpeech.ValidateConditioningDescriptor(
            """{"networkInfoPath":"network_info.json","networkPath":"network.onnx","modelConfigPath":"model_config.json"}"""u8),
            "conditioning requires an explicit prebuilt TensorRT plan");

        var root = Directory.CreateDirectory(Path.Combine(".bubo", "a2emotion", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var mode in new[] { "neutral", "selected", "profile", "release", "source", "expired", "denied", "wrong-take",
                "wrong-role", "overlap", "revoked", "live" })
                await Exercise(Path.Combine(root, mode), mode, check, deadline.Token);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static async Task Exercise(string root, string scenario, Action<bool, string> check, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var scope = new List<object>();
        FileIdentity Save(string path, byte[] bytes, string role)
        {
            File.WriteAllBytes(Path.Combine(root, path), bytes);
            var identity = new FileIdentity(path, Workspace.Hash(Path.Combine(root, path)));
            scope.Add(new { path, identity.Sha256, kind = role });
            return identity;
        }
        FileIdentity Json<T>(string name, T value, string role = "input") =>
            Save("inputs/" + name + ".json", PerformanceJson.Encode(value), role);

        var policy = Json("media", new { fixture = "CPU-only conditioning contract" }, "policy");
        var install = Json("face", new SpeechInstallation("bubo-audio2face-installation/v1", Sdk, "win-x64", "regression",
            "fixture", "tools/face", new("tools/face/bubo-audio2face.exe", Digest), new("tools/face/model.json", Digest), [], 16_000));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);
        var terms = Json("face-terms", new SpeechTerms("bubo-audio2face-terms/v1", TaskId, "local-audio2face-inference",
            install, "fixture", expiry, true, 1), "rights");
        var wav = Save("inputs/line.wav", Enumerable.Repeat((byte)1, 128).ToArray(), "input");
        var authorization = Json("analysis", new InputAuthorization("bubo-performance-input-authorization/v1", TaskId,
            "model-to-performance", "speech-analysis", wav, expiry, true), "rights");
        var mapping = Json("map", new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "JawOpen", "jaw", .1)]));
        var speech = new SpeechRequest(wav, authorization, install, terms, mapping, Clock, new(0), Clock.Length);
        FileIdentity emotionTerms = new("unused", Digest);
        Audio2EmotionConditioning? chosen = null;
        if (scenario != "neutral")
        {
            var toolRoot = scenario == "overlap" ? "tools/face/capture" : ModelRoot;
            var model = new FileIdentity(toolRoot + "/model.json", new string('a', 64));
            var source = new FileIdentity(toolRoot + "/network.onnx", scenario == "source" ? Digest : Source);
            var license = new FileIdentity(toolRoot + "/LICENSE", new string('c', 64));
            var modelRelease = scenario == "release" ? new string('a', 40) : PerformanceService.ConditioningRelease;
            var conditioningInstall = Json("conditioner", new Audio2EmotionInstallation("bubo-audio2emotion-installation/v1", modelRelease, Sdk,
                "win-x64", toolRoot, model, source, license, [model, source, license, new(toolRoot + "/network_info.json", Digest),
                    new(toolRoot + "/model_config.json", Digest), new(toolRoot + "/network.trt", Digest)]));
            emotionTerms = Json("conditioner-terms", new Audio2EmotionTerms("bubo-audio2emotion-terms/v1", TaskId,
                "offline-audio2face-internal-conditioning", modelRelease, install, conditioningInstall, model, source, license,
                wav, new(0), scenario == "wrong-take" ? new Tick(2399) : Clock.Length, scenario == "expired" ? expiry.AddDays(-1) : expiry,
                scenario != "denied"), scenario == "wrong-role" ? "input" : "rights");
            chosen = new Audio2EmotionConditioning(scenario == "profile" ? "unselected" : PerformanceService.ConditioningProfile,
                conditioningInstall, emotionTerms);
            speech = speech with { Conditioning = chosen };
        }
        var request = new PerformanceRequest("bubo-performance-request/v1", "fixture", "speech", Speech: speech);
        if (scenario == "live")
        {
            var open = Json("conditioned-open", new Audio2FaceLiveOpen("bubo-audio2face-live-open/v1", true,
                new BufferedPerformanceTicket(Guid.NewGuid(), 1), speech, mapping, emotionTerms,
                new LivePerformanceLimits(16_000, 1, 2400, 800, 16, 1, 400, 1, 2, 2400,
                    TimeSpan.FromSeconds(10), LiveUnderrun.HoldThenRelease)));
            request = new PerformanceRequest("bubo-performance-request/v1", "fixture", "stream",
                Stream: new(true, open, BufferedPerformancePipe.CreateEndpoint()) { Profile = "audio2face-3d-regression" });
        }
        var requestFile = Json("request", request);
        File.WriteAllBytes(Path.Combine(root, "context.json"), PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = TaskId,
            roots = new { state = "state", staging = "staging", mediaState = "media", tools = new[] { "tools" },
                inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = Digest, registrySha256 = Digest },
                libraries = Array.Empty<string>() },
            references = scope, tools = Array.Empty<object>(), budgets = new { timeoutSeconds = 20, maxLogBytes = 32768 },
            permissions = new { promotion = false, provisioning = false }
        }));
        var host = HostExecutionContext.Load(root, "context.json");
        var workspace = new Workspace(root, host);
        var worker = new SyntheticWorker(workspace, scenario == "revoked" ? () => File.Delete(workspace.Resolve(emotionTerms.Path)) : null);
        var service = new PerformanceService(workspace, host, Digest, null!, worker);

        if (scenario is "neutral" or "selected")
        {
            var output = await service.Execute("speech", requestFile.Path, cancellation);
            var envelope = JsonSerializer.SerializeToElement(output.Data, Workspace.Json);
            var receipt = envelope.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
            using var evidence = JsonDocument.Parse(File.ReadAllBytes(workspace.Resolve(receipt.Path)));
            var hasConditioning = evidence.RootElement.TryGetProperty("conditioning", out var recorded);
            check(worker.Calls == 1 && worker.Conditioning == chosen && hasConditioning == (scenario == "selected")
                && (!hasConditioning || recorded.GetProperty("terms").Deserialize<FileIdentity>(Workspace.Json) == emotionTerms)
                && !envelope.GetProperty("qualified").GetBoolean() && !Directory.Exists(workspace.Resolve("tools")),
                "offline " + scenario + " preserves exact selection evidence through an explicitly model-free worker");
            return;
        }

        try { _ = await service.Execute(request.Operation, requestFile.Path, cancellation); }
        catch (Exception error) when (error is InvalidOperationException or FileNotFoundException)
        {
            check(worker.Calls == (scenario == "revoked" ? 1 : 0) && worker.Completed == 0
                && !Directory.Exists(workspace.Resolve("state")) && !Directory.Exists(workspace.Resolve("media")),
                "conditioning " + scenario + " fails before inference, output, or attempt claims");
            return;
        }
        throw new InvalidOperationException("Expected conditioning fixture rejection: " + scenario);
    }

    sealed class SyntheticWorker(Workspace workspace, Action? beforeRead) : IPerformanceSpeech
    {
        public int Calls { get; private set; }
        public int Completed { get; private set; }
        public Audio2EmotionConditioning? Conditioning { get; private set; }

        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation) => Generate(input, static () => { }, reserve, cancellation);

        public async Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Action revalidate,
            Func<CancellationToken, Task> reserve, CancellationToken cancellation)
        {
            Calls++;
            Conditioning = input.Conditioning?.Selection;
            beforeRead?.Invoke();
            revalidate();
            await reserve(cancellation);
            Directory.CreateDirectory(workspace.ResolveWrite(input.Attempt));
            Completed++;
            var track = new Track("bubo-face-track/v1", "speech", input.Clock, []);
            return new Audio2FaceProjection(track, 1, new FrameRate(60, 1), 16_000, 0, 1600, []);
        }
    }
}
