using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class RigPublicationTests
{
    internal static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        const string task = "rig-cancellation";
        const string directory = ".hephaera/.cache/tasks/" + task + "/model-to-performance/actor/take";
        var root = Path.Combine(Environment.CurrentDirectory, ".bubo", "rig-publication", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var fixture = new Workspace(root);
        var references = new List<object>();
        FileIdentity Identity(string path) => new(path, fixture.HashProjectFile(path));
        FileIdentity Register(FileIdentity identity, string kind = "input")
        {
            references.Add(new { identity.Path, identity.Sha256, kind });
            return identity;
        }
        FileIdentity Save<T>(string path, T value, string kind = "input")
        {
            fixture.Save(path, value);
            return Register(Identity(path), kind);
        }

        var style = Save("inputs/style.json", new { fixture = "rig-publication" }, "policy");
        var rigFingerprint = new string('c', 64);
        var rig = Save("inputs/rig.json", new Rig("bubo-face-rig/v1", rigFingerprint,
            [new("wink", "upper-face", new Target("shapeKeyWeight", "Face", "Wink"), 0, 0, 1)]));
        var clock = new Clock(24_000, new Tick(400));
        var track = Save("inputs/track.json", new Track("bubo-face-track/v1", "authored", clock,
            [new("wink", 0, [new(new Tick(0), 0), new(new Tick(400), .2)])]));
        var recipe = Save("inputs/recipe.json", new Recipe("bubo-performance-recipe/v1", "directed", rig, clock,
            new FrameRate(60, 1), [new SourceBinding(track)]));
        File.WriteAllText(fixture.Resolve("inputs/actor.blend"), "Immutable source used only by the simulated inspection port.");
        var source = Register(Identity("inputs/actor.blend"));
        var rights = Save("inputs/rights.json", new InputAuthorization("bubo-performance-input-authorization/v1",
            task, "model-to-performance", "rig-authoring", source, DateTimeOffset.UtcNow.AddHours(1), true), "rights");
        var executable = fixture.Resolve("fake-blender.exe");
        File.WriteAllText(executable, "Simulated process identity only.");

        using var cancellation = new CancellationTokenSource();
        var authoring = new FixtureAuthoring(fixture, rigFingerprint, calls =>
        {
            if (calls == 2) cancellation.Cancel();
        });
        PerformanceService Service(IPerformanceAuthoring runner)
        {
            const string path = "host.json";
            fixture.Save(path, new
            {
                schemaVersion = "bubo-host-context/v1", task, projectRoot = root,
                roots = new { state = directory, staging = "staging", tools = Array.Empty<string>(), inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                policy = new
                {
                    pipeline = "BLENDER", styleSha256 = style.Sha256, libraries = Array.Empty<string>(),
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64), registrySha256 = new string('b', 64) }
                },
                references, tools = new[] { new { path = executable, sha256 = fixture.HashFile(executable), kind = "blender" } },
                budgets = new { timeoutSeconds = 30, maxLogBytes = 65_536 }, permissions = new { promotion = false, provisioning = false }
            });
            var context = HostExecutionContext.Load(root, path);
            var providers = new RejectProviders();
            return new PerformanceService(new Workspace(root, context), context, new string('e', 64), runner, providers, providers);
        }

        var init = Save("inputs/init.json", new PerformanceRequest("bubo-performance-request/v1", "fixture-init", "init",
            Recipe: recipe, Output: directory));
        _ = Service(authoring).Execute("init", init.Path, cancellation.Token).GetAwaiter().GetResult();
        var manifest = Register(Identity(directory + "/manifest.json"));
        var prepare = Save("inputs/prepare.json", new PerformanceRequest("bubo-performance-request/v1", "fixture-rig", "prepare-rig",
            Manifest: manifest, Source: source, Blender: executable, Authorization: rights));
        var service = Service(authoring);
        reject(() => service.Execute("prepare-rig", prepare.Path, cancellation.Token).GetAwaiter().GetResult(),
            "late bundle verification cancellation stops rig receipt publication");
        check(authoring.VerificationCalls == 2 && cancellation.IsCancellationRequested
            && !File.Exists(fixture.Resolve(directory + "/rig-receipt.json"))
            && Directory.EnumerateFiles(fixture.Resolve("staging"), "inspection.json", SearchOption.AllDirectories).Any(),
            "a canceled final rig publication retains the private attempt without a successful receipt");

        var readyRig = new FixtureAuthoring(fixture, rigFingerprint);
        _ = Service(readyRig).Execute("prepare-rig", prepare.Path, default).GetAwaiter().GetResult();
        var prepared = fixture.Load<JsonObject>(directory + "/rig-receipt.json");
        var fingerprint = prepared["inspection"]!["sha256"]!.GetValue<string>();
        const string reviewer = "fixture-reviewer";
        var review = Save("inputs/rig-review.json", new
        {
            kind = "rig", fingerprint, decision = "approved", human = false, reviewer, reason = "Synthetic receipt race fixture.",
            modelReview = new
            {
                schemaVersion = "hephaera-model-review/v1", subject = "rig/" + fingerprint,
                summary = "Fixture review of the exact rig receipt.", verdict = "pass", findings = Array.Empty<string>(),
                reviewer = new { id = reviewer, mode = "higher-effort", model = "fixture", effort = "high" },
                workers = new[] { new { id = "fixture-worker", model = "fixture", effort = "medium" } }
            }
        }, "review");
        var compose = Save("inputs/compose.json", new PerformanceRequest("bubo-performance-request/v1", "fixture-compose", "compose",
            Manifest: manifest));
        _ = Service(readyRig).Execute("compose", compose.Path, default).GetAwaiter().GetResult();
        var savedBake = Save(directory + "/bake-receipt.json", new { fixture = "protected receipt to withdraw before rereading" });
        var repeat = Save("inputs/repeat-bake.json", new PerformanceRequest("bubo-performance-request/v1", "fixture-repeat", "bake",
            Manifest: manifest, Source: source, Blender: executable, Authorization: rights, RigReview: review, BakeReceipt: savedBake));
        var receiptPath = fixture.Resolve(savedBake.Path);
        var racing = new FixtureAuthoring(fixture, rigFingerprint, _ => File.Move(receiptPath, receiptPath + ".withdrawn"));
        service = Service(racing);
        var missingReceiptRejected = false;
        try { _ = service.Execute("bake", repeat.Path, default).GetAwaiter().GetResult(); }
        catch (InvalidOperationException error)
        {
            missingReceiptRejected = error.Message.Contains("exact registered bake receipt is missing", StringComparison.Ordinal);
        }
        check(missingReceiptRejected && racing.VerificationCalls == 1 && racing.Launches == 0
            && !Directory.EnumerateDirectories(fixture.Resolve("staging"), "bake-*").Any(),
            "a protected repeat rejects a receipt withdrawn during rig verification before starting Blender");

        File.Move(receiptPath + ".withdrawn", receiptPath);
        var omitted = Save("inputs/bake-without-receipt.json", new PerformanceRequest("bubo-performance-request/v1", "fixture-omitted", "bake",
            Manifest: manifest, Source: source, Blender: executable, Authorization: rights, RigReview: review));
        var omittedRacing = new FixtureAuthoring(fixture, rigFingerprint, _ => File.Move(receiptPath, receiptPath + ".withdrawn"));
        service = Service(omittedRacing);
        var omittedReceiptRejected = false;
        try { _ = service.Execute("bake", omitted.Path, default).GetAwaiter().GetResult(); }
        catch (InvalidOperationException error)
        {
            omittedReceiptRejected = error.Message.Contains("exact original bake receipt", StringComparison.Ordinal);
        }
        check(omittedReceiptRejected && omittedRacing.VerificationCalls == 1 && omittedRacing.Launches == 0
            && !Directory.EnumerateDirectories(fixture.Resolve("staging"), "bake-*").Any(),
            "a previously observed receipt is required even if it was omitted from the request and withdrawn during rig verification");
    }

    sealed class FixtureAuthoring(Workspace workspace, string rigFingerprint, Action<int>? onVerification = null)
        : IPerformanceAuthoring
    {
        internal int VerificationCalls { get; private set; }
        internal int Launches { get; private set; }

        public string VerifyBundle()
        {
            VerificationCalls++;
            onVerification?.Invoke(VerificationCalls);
            return new string('d', 64);
        }

        public Task Run(string executable, string jobPath, string logPath, CancellationToken token)
        {
            Launches++;
            var job = JsonNode.Parse(File.ReadAllText(workspace.Resolve(jobPath)))!.AsObject();
            if (job["operation"]!.GetValue<string>() != "inspect")
                throw new InvalidOperationException("Unexpected Blender launch in the protected receipt fixture.");
            var output = job["outputDir"]!.GetValue<string>() + "/inspection.json";
            workspace.Save(output, new
            {
                schemaVersion = "bubo-performance-blender-inspection/v1", blenderVersion = "4.5.18 LTS",
                rigFingerprint, input = job["input"], targets = new[]
                {
                    new { kind = "shapeKeyWeight", @object = "Face", name = "Wink", min = 0, max = 1, neutral = 0, shared = false, relative = true }
                }
            });
            return Task.CompletedTask;
        }
    }

    sealed class RejectProviders : IPerformanceSpeech, IPerformanceGnm
    {
        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation) => throw new InvalidOperationException("No speech process is supplied by this fixture.");

        public Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation) => throw new InvalidOperationException("No GNM process is supplied by this fixture.");
    }
}
