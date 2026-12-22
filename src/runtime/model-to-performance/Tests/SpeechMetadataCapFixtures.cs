using System.Diagnostics;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class SpeechMetadataCapFixtures
{
    const string HostPath = "inputs/context.json";
    static readonly string[] CommonRoles = ["dispatch", "installation", "map", "authorization", "terms"];

    internal static async Task Run(Action<bool, string> check, string? cli)
    {
        var parent = Directory.CreateTempSubdirectory("bubo-speech-metadata-caps-");
        try
        {
            foreach (var operation in new[] { "speech", "stream" })
            {
                var valid = Create(Path.Combine(parent.FullName, operation, "valid"), operation);
                string? selected = null;
                var reads = 0;
                Stream Observe(string path) => path == selected ? new ObservedMetadata(path, () => reads++) : File.OpenRead(path);
                var current = PerformanceAudioContext.Load(valid.Root, HostPath, operation, valid.Dispatch.Path,
                    _ => throw new InvalidOperationException("A metadata check may never open the protected WAV."), Observe, default);
                var roles = operation == "stream" ? CommonRoles.Concat(["open", "live", "rig"]) : CommonRoles;
                foreach (var role in roles)
                {
                    var item = valid.Metadata[role];
                    selected = Path.GetFullPath(item.Identity.Path, valid.Root);
                    var original = File.ReadAllBytes(selected);
                    try
                    {
                        File.WriteAllBytes(selected, Pad(original, item.Limit + 1));
                        reads = 0;
                        AssertBound(() => current.ValidateFresh(), () => reads, check, operation + " repeated " + role);
                    }
                    finally { File.WriteAllBytes(selected, original); }

                    var oversized = Create(Path.Combine(parent.FullName, operation, role), operation, role);
                    selected = Path.GetFullPath(oversized.Metadata[role].Identity.Path, oversized.Root);
                    reads = 0;
                    AssertBound(() => _ = PerformanceAudioContext.Load(oversized.Root, HostPath, operation, oversized.Dispatch.Path,
                        _ => throw new InvalidOperationException("A metadata check may never open the protected WAV."), Observe, default),
                        () => reads, check, operation + " startup " + role);
                    if (cli is not null) await CliBound(cli, oversized, operation, role, check);
                }
            }
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                await VerifyCrossExtensionAlias(parent.FullName, cli, check);
                VerifyDirectNativeRigBound(parent.FullName, check);
            }
        }
        finally { parent.Delete(recursive: true); }
    }

    static void VerifyDirectNativeRigBound(string parent, Action<bool, string> check)
    {
        const string rigBoundary = "The valid rig reached its held metadata read.";
        foreach (var oversized in new[] { false, true })
        {
            var fixture = Create(Path.Combine(parent, oversized ? "native-oversized-rig" : "native-valid-rig"),
                "stream", oversized ? "rig" : null);
            var selected = Path.GetFullPath(fixture.Metadata["rig"].Identity.Path, fixture.Root);
            var observe = false;
            var observedReads = 0;
            Stream Open(string path)
            {
                if (observe && path == selected) return new ObservedMetadata(path, () =>
                {
                    observedReads++;
                    if (!oversized) throw new IOException(rigBoundary);
                });
                return File.OpenRead(path);
            }
            var verification = new HostExecutionContext.ReferenceVerification(PcmWave.MaximumBytes, Open,
                item => item.Kind == "input" && item.Path.EndsWith(".wav", StringComparison.Ordinal));
            var host = HostExecutionContext.Load(fixture.Root, HostPath, verification, default);
            var workspace = new Workspace(fixture.Root, host);
            var decision = fixture.Metadata["live"].Identity;
            T Read<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(workspace.Resolve(file)), Workspace.Json)!;
            var selection = Read<Audio2FaceLiveAdmission>(decision.Path).Speech;
            var installation = Read<SpeechInstallation>(selection.Installation.Path);
            var map = Read<Audio2FaceMap>(selection.Map.Path);
            var input = new SpeechNativeInput("state/speech-fixture", installation, selection.Installation,
                selection.Terms, selection.Wav, selection.Authorization, selection.Map, map, selection.Clock,
                selection.PlayableStart, selection.PlayableEnd, 1) { LiveAdmission = decision };
            var native = new Audio2FaceSpeech(workspace, host);
            void Start() => _ = native.StartLive(input, static () => { }, static _ => Task.CompletedTask, default);
            observe = true;
            if (oversized)
                AssertBound(Start, () => observedReads, check, "direct native live rig derived from exact admission");
            else
            {
                var reachedRig = false;
                try { Start(); }
                catch (IOException error) when (error.Message == rigBoundary) { reachedRig = true; }
                check(reachedRig && observedReads == 1, "a valid direct native rig reaches the held descriptor observer after scoping");
            }
            check(!Directory.Exists(workspace.Resolve("state")), "direct native rig verification does not create an attempt or guardian");
        }
    }

    static async Task VerifyCrossExtensionAlias(string parent, string? cli, Action<bool, string> check)
    {
        const string alias = "inputs/registered-sample.bin";
        const string expected = "A registered metadata reference or native dependency aliases a private WAV.";
        var selected = Path.GetFullPath(alias, parent);
        var aliasReads = 0;
        var waveOpens = 0;
        var aliasOpens = 0;
        Stream Observe(string path)
        {
            if (path != selected) return File.OpenRead(path);
            aliasOpens++;
            return new ObservedMetadata(path, () => aliasReads++);
        }
        Stream OpenWave(string path)
        {
            waveOpens++;
            throw new InvalidOperationException("The protected WAV cannot open for a generic reference scan.");
        }
        HostExecutionContext Load(Fixture fixture) => PerformanceAudioContext.Load(fixture.Root, HostPath, "speech",
            fixture.Dispatch.Path, OpenWave, Observe, default);

        var standalone = Create(Path.Combine(parent, "same-bytes-independent"), "speech", addAlias: true, crossLinked: false);
        selected = Path.GetFullPath(alias, standalone.Root);
        var admitted = Load(standalone);
        check(aliasOpens == 1 && aliasReads > 0 && waveOpens == 0,
            "an unrelated registered hard link with the WAV's exact bytes retains its distinct readable physical identity");

        var linked = Create(Path.Combine(parent, "cross-extension"), "speech", addAlias: true, crossLinked: true);
        selected = Path.GetFullPath(alias, linked.Root);
        AssertAliasBoundary(() => _ = Load(linked), linked.Root, "startup");
        if (cli is not null) await CliBound(cli, linked, "speech", "cross-extension alias", check, expected);

        selected = Path.GetFullPath(alias, standalone.Root);
        File.Delete(selected);
        Audio2FaceOfflineGuardianFixture.CreateHardLink(Path.Combine(standalone.Root, "inputs/take.wav"), selected);
        AssertAliasBoundary(() => admitted.ValidateFresh(), standalone.Root, "repeated");

        var toolLinked = Create(Path.Combine(parent, "tool-wav-alias"), "speech", addAlias: true, crossLinked: true, toolAlias: true);
        check(RejectAlias(() => _ = Load(toolLinked)) && waveOpens == 0 && !Directory.Exists(Path.Combine(toolLinked.Root, "state")),
            "initial tool verification refuses a registered executable aliasing a private WAV");
        if (cli is not null) await CliBound(cli, toolLinked, "speech", "initial registered tool alias", check, expected);

        void AssertAliasBoundary(Action attempt, string root, string stage)
        {
            aliasOpens = aliasReads = 0;
            check(RejectAlias(attempt) && aliasOpens == 1 && aliasReads == 0 && waveOpens == 0
                && !Directory.Exists(Path.Combine(root, "state")),
                "a registered cross-extension WAV hard link is refused before any protected bytes are read: " + stage);
        }
        static bool RejectAlias(Action attempt)
        {
            try { attempt(); }
            catch (IOException error) when (error.Message == expected) { return true; }
            return false;
        }
    }

    static void AssertBound(Action action, Func<int> readCount, Action<bool, string> check, string boundary)
    {
        var rejected = false;
        try { action(); }
        catch (InvalidOperationException error) when (error.Message.Contains("size is outside its verified byte bounds", StringComparison.Ordinal))
        { rejected = true; }
        check(rejected && readCount() == 0, "selected speech metadata is bounded before any body read: " + boundary);
    }

    static async Task CliBound(string cli, Fixture fixture, string operation, string role, Action<bool, string> check,
        string expected = "size is outside its verified byte bounds")
    {
        var info = new ProcessStartInfo(Path.GetExtension(cli).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : cli)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (info.FileName == "dotnet") info.ArgumentList.Add(cli);
        foreach (var argument in new[] { "model-to-performance", operation, "--api-version", "2", "--root", fixture.Root,
            "--host-context", HostPath, "--request", fixture.Dispatch.Path }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start the protected speech CLI fixture.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            using var response = JsonDocument.Parse(await stdout);
            var detail = await stderr;
            check(process.ExitCode != 0 && response.RootElement.GetProperty("status").GetString() == "failed"
                && response.RootElement.GetProperty("error").GetString()!.Contains(expected, StringComparison.Ordinal)
                && detail.Contains(expected, StringComparison.Ordinal)
                && !Directory.Exists(Path.Combine(fixture.Root, "state")),
                "real CLI refuses the invalid protected metadata before publishing session or worker state: " + operation + " " + role);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    static Fixture Create(string root, string operation, string? oversized = null, bool addAlias = false,
        bool crossLinked = false, bool toolAlias = false)
    {
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var references = new List<object>();
        var tools = new List<object>();
        var metadata = new Dictionary<string, (FileIdentity, int)>();
        FileIdentity SaveBytes(string name, string kind, byte[] bytes)
        {
            var path = $"inputs/{name}";
            File.WriteAllBytes(Path.GetFullPath(path, root), bytes);
            var identity = new FileIdentity(path, PerformanceJson.Hash(bytes));
            references.Add(new { identity.Path, identity.Sha256, kind });
            return identity;
        }
        FileIdentity Save<T>(string name, string kind, T value, int limit = 0)
        {
            var document = PerformanceJson.Encode(value);
            var identity = SaveBytes(name + ".json", kind, oversized == name ? Pad(document, limit + 1) : document);
            if (limit > 0) metadata.Add(name, (identity, limit));
            return identity;
        }
        const string task = "guard-metadata";
        var expires = DateTimeOffset.UtcNow.AddMinutes(10);
        var wav = SaveBytes("take.wav", "input", [7, 4, 2]);
        if (addAlias)
        {
            var alias = toolAlias ? "tools/fixture-worker.bin" : "inputs/registered-sample.bin";
            var aliasPath = Path.GetFullPath(alias, root);
            Directory.CreateDirectory(Path.GetDirectoryName(aliasPath)!);
            var source = crossLinked ? Path.GetFullPath(wav.Path, root) : Path.Combine(root, "inputs", "independent.bin");
            if (!crossLinked) File.Copy(Path.GetFullPath(wav.Path, root), source);
            Audio2FaceOfflineGuardianFixture.CreateHardLink(source, aliasPath);
            if (toolAlias) tools.Add(new { Path = aliasPath, wav.Sha256, kind = "audio2face" });
            else references.Add(new { Path = alias, wav.Sha256, kind = "input" });
        }
        var policy = Save("media", "policy", new { fixture = true });
        var payload = new FileIdentity("tools/inert", new string('a', 64));
        var installation = Save("installation", "input", new SpeechInstallation("bubo-audio2face-installation/v1",
            "1ca0f02535ed774f5dbcd724a31cd486368dc783", "win-x64", "regression", "fixture", "tools",
            payload, payload, [payload], 16_000), 1_048_576);
        var map = Save("map", "input", new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "jaw", "jaw", 0)]), 262_144);
        var authorization = Save("authorization", "rights", new InputAuthorization("bubo-performance-input-authorization/v1",
            task, "model-to-performance", "speech-analysis", wav, expires, true), 65_536);
        var terms = Save("terms", "rights", new SpeechTerms("bubo-audio2face-terms/v1", task, "local-audio2face-inference",
            installation, "fixture", expires, true, 1), 65_536);
        var speech = new SpeechRequest(wav, authorization, installation, terms, map, new Clock(16_000, new Tick(20)), new Tick(0), new Tick(20));
        FileIdentity dispatch;
        if (operation == "speech")
            dispatch = Save("dispatch", "input", new PerformanceRequest("bubo-performance-request/v1", task, operation, Speech: speech), 65_536);
        else
        {
            var rig = Save("rig", "input", new Rig("bubo-face-rig/v1", new string('b', 64),
                [new("jaw", "articulation", new("shapeKeyWeight", "Face", "Jaw"), 0, 0, 1)]), 1_048_576);
            var admission = Save("live", "rights", new Audio2FaceLiveAdmission("bubo-audio2face-live-admission/v1", task,
                "model-to-performance-audio2face-live", true, expires, speech, rig), 65_536);
            var limits = new LivePerformanceLimits(16_000, 1, 64, 4, 4, 2, 2, 1, 2, 40,
                TimeSpan.FromSeconds(10), LiveUnderrun.HoldThenRelease);
            var open = Save("open", "input", new Audio2FaceLiveOpen("bubo-audio2face-live-open/v1", true,
                new(Guid.NewGuid(), 1), speech, rig, admission, limits), 65_536);
            dispatch = Save("dispatch", "input", new PerformanceRequest("bubo-performance-request/v1", task, operation,
                Stream: new BufferedStreamRequest(true, open, BufferedPerformancePipe.CreateEndpoint()) { Profile = "audio2face-3d-regression" }), 65_536);
        }
        File.WriteAllBytes(Path.GetFullPath(HostPath, root), PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
            roots = new { state = "state", staging = "staging", mediaState = "media-state", inputs = new[] { "inputs" },
                tools = new[] { "tools" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy, libraries = Array.Empty<string>(),
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = policy.Sha256, registrySha256 = policy.Sha256 } },
            references, tools, budgets = new { timeoutSeconds = 20, maxLogBytes = 65_536 },
            permissions = new { promotion = false, provisioning = false }
        }));
        return new(root, dispatch, metadata);
    }

    static byte[] Pad(byte[] document, int length)
    {
        var padded = new byte[length];
        document.CopyTo(padded, 0);
        padded.AsSpan(document.Length).Fill((byte)' ');
        return padded;
    }

    sealed class ObservedMetadata(string file, Action read) : FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(Span<byte> buffer)
        {
            read();
            return base.Read(buffer);
        }
        public override int ReadByte()
        {
            read();
            return base.ReadByte();
        }
    }

    sealed record Fixture(string Root, FileIdentity Dispatch, IReadOnlyDictionary<string, (FileIdentity Identity, int Limit)> Metadata);
}
