using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class Audio2FaceOfflineGuardianFixture
{
    const string Image = "audio2face-offline-guardian-fixture";
    const string ToolRoot = "tools/fixture";
    const string State = "state";
    const string Observation = "fixture-observation.json";
    const string DigestVariable = "BUBO_AUDIO2FACE_PCM_SHA256";

    internal static bool IsWorker => Path.GetFileNameWithoutExtension(Environment.ProcessPath) == Image;

    internal static int Worker(string[] arguments)
    {
        if (arguments is not [var model, var pcm, var output])
        {
            Console.Error.WriteLine("The offline fixture requires exactly MODEL PCM RESULT.");
            return 43;
        }
        var mode = JsonSerializer.Deserialize<string>(File.ReadAllBytes(model));
        var digest = Environment.GetEnvironmentVariable(DigestVariable);
        var before = Workspace.Hash(pcm);
        if (mode is "disagreement" or "legacy")
        {
            // This process starts only after the guardian has verified its inputs.
            // Substitute another valid PCM packet before the CPU fixture consumes it.
            File.Move(pcm, pcm + ".original");
            _ = Audio2FaceSpeech.WriteOwnedPcm(pcm, "audio.pcm", 16_000, [.875f, -.125f]);
        }
        var actual = Workspace.Hash(pcm);
        File.WriteAllBytes(Path.Combine(Environment.CurrentDirectory, Observation), JsonSerializer.SerializeToUtf8Bytes(
            new Observed(arguments, digest, before, actual), Workspace.Json));
        if (mode != "legacy" && (digest is null || actual != digest))
        {
            Console.Error.WriteLine("The CPU fixture PCM differs from the admitted packet digest.");
            return 42;
        }
        File.WriteAllText(output, "CPU callback placeholder");
        return 0;
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var apphost = Environment.ProcessPath;
        if (apphost is null || Path.GetFileNameWithoutExtension(apphost).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid")))
        {
            Console.WriteLine("NOT RUN: Offline PCM guardian custody requires a built apphost and a supported owned native process platform.");
            return;
        }
        var root = Directory.CreateTempSubdirectory("bubo-audio2face-offline-guardian-");
        try
        {
            foreach (var mode in new[] { "exact", "disagreement", "legacy" })
                await RunCase(Directory.CreateDirectory(Path.Combine(root.FullName, mode)).FullName, apphost, mode, check);
        }
        finally { root.Delete(recursive: true); }
    }

    static async Task RunCase(string root, string apphost, string mode, Action<bool, string> check)
    {
        FileIdentity Identity(string name) => new(name, Workspace.Hash(Path.Combine(root, name)));
        FileIdentity Json<T>(string name, T value)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Workspace.Json));
            return Identity(name);
        }

        var workerName = Image + (OperatingSystem.IsWindows() ? ".exe" : "");
        var tool = Directory.CreateDirectory(Path.Combine(root, ToolRoot));
        File.Copy(apphost, Path.Combine(tool.FullName, workerName));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(tool.FullName, workerName),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var member in Directory.EnumerateFiles(AppContext.BaseDirectory))
        {
            var name = Path.GetFileName(member);
            if (name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".deps.json", StringComparison.Ordinal)
                || name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal))
                File.Copy(member, Path.Combine(tool.FullName, name));
        }
        var worker = Identity(ToolRoot + "/" + workerName);
        var model = Json(ToolRoot + "/model.json", mode);
        var inventory = Directory.EnumerateFiles(tool.FullName).Order(StringComparer.Ordinal)
            .Select(file => Identity(ToolRoot + "/" + Path.GetFileName(file))).ToArray();
        var installation = new SpeechInstallation("bubo-audio2face-installation/v1", "1ca0f02535ed774f5dbcd724a31cd486368dc783",
            OperatingSystem.IsWindows() ? "win-x64" : "linux-x64", "regression", "cpu-fixture", ToolRoot, worker, model, inventory, 16_000);
        var installationRef = Json("inputs/installation.json", installation);
        var policy = Json("inputs/media.json", new { fixture = true });
        var terms = Json("inputs/terms.json", new { fixture = "terms" });
        var authorization = Json("inputs/authorization.json", new { fixture = "authority" });
        var source = Json("inputs/source.json", new { fixture = "already verified source" });
        var mapping = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "jaw", "jaw", 0)]);
        var map = Json("inputs/map.json", mapping);
        object Reference(FileIdentity file, string kind) => new { file.Path, file.Sha256, kind };
        var context = Json("context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "offline-pcm-guardian",
            roots = new { state = State, staging = "staging", mediaState = "media", tools = new[] { ToolRoot },
                inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default",
                    definitionSha256 = policy.Sha256, registrySha256 = policy.Sha256 }, libraries = Array.Empty<string>() },
            references = new[] { Reference(policy, "policy"), Reference(installationRef, "input"), Reference(terms, "rights"),
                Reference(authorization, "rights"), Reference(source, "input"), Reference(map, "input") },
            tools = new[] { new { path = Path.Combine(root, worker.Path), worker.Sha256, kind = "audio2face" } },
            budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = false }
        });
        var host = HostExecutionContext.Load(root, context.Path);
        var workspace = new Workspace(root, host);
        const string attempt = State + "/attempt", result = attempt + "/result.bin";
        var input = new SpeechNativeInput(attempt, installation, installationRef, terms, source, authorization, map, mapping,
            new Clock(16_000, new Tick(2)), new Tick(0), new Tick(2), 1);
        var directory = workspace.ResolveWrite(attempt);
        Audio2FaceSpeech.CreateAttemptDirectory(directory);
        var pcmPath = workspace.ResolveWrite(attempt + "/audio.pcm");
        var pcm = Audio2FaceSpeech.WriteOwnedPcm(pcmPath, attempt + "/audio.pcm", 16_000, [.5f, -.25f]);
        var prepared = new Audio2FaceSpeech.PreparedSpeech(new HostNativeProcess(host, new NativeProcess()), inventory, directory, pcm, 2, null);
        var speech = new Audio2FaceSpeech(workspace, host);
        var reservations = 0;
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var successful = true;
        try
        {
            await speech.LaunchOwned(input, prepared, result, incremental: false, token =>
            {
                token.ThrowIfCancellationRequested();
                if (Workspace.Hash(pcmPath) != pcm.Sha256) throw new InvalidOperationException("The fixture PCM changed before reservation.");
                reservations++;
                return Task.CompletedTask;
            }, safety.Token);
        }
        catch (InvalidOperationException) when (mode == "disagreement") { successful = false; }

        var guardian = Directory.GetDirectories(Path.Combine(root, State, "gpu-guardian")).Single();
        var outcome = JsonSerializer.Deserialize<GpuGuardianOutcome>(File.ReadAllBytes(Path.Combine(guardian, "result.json")), Workspace.Json)!;
        var execution = JsonSerializer.Deserialize<GpuGuardianJob>(File.ReadAllBytes(Path.Combine(guardian, "job.json")), Workspace.Json)!;
        var observed = JsonSerializer.Deserialize<Observed>(File.ReadAllBytes(Path.Combine(directory, Observation)), Workspace.Json)!;
        var resultPath = workspace.ResolveWrite(result);
        string[] expected = [workspace.Resolve(model.Path), pcmPath, resultPath];
        check(reservations == 1 && observed.Arguments.SequenceEqual(expected) && execution.Process.Arguments.SequenceEqual(expected)
            && execution.Process.Environment?[DigestVariable] == pcm.Sha256 && observed.AdmittedSha256 == pcm.Sha256
            && observed.InitialSha256 == pcm.Sha256 && execution.Process.Inputs!.Any(item => item.Path == pcm.Path && item.Sha256 == pcm.Sha256),
            "The real offline guardian delivers three positional paths and the exact prepared PCM digest to the CPU worker: " + mode);
        check(outcome.NativeRetired && successful == (mode != "disagreement")
            && outcome.Status == (successful ? "succeeded" : "failed") && File.Exists(resultPath) == successful
            && (observed.ConsumedSha256 == pcm.Sha256) == (mode == "exact"),
            "The real offline guardian retires the exact, changed or legacy CPU worker with the expected outcome: " + mode);
        if (mode == "disagreement")
            check(File.ReadAllText(Path.Combine(directory, "worker.log")).Contains("PCM differs from the admitted packet digest", StringComparison.Ordinal),
                "A PCM disagreement after actual guardian verification is refused by the worker");
    }

    sealed record Observed(string[] Arguments, string? AdmittedSha256, string InitialSha256, string ConsumedSha256);
}
