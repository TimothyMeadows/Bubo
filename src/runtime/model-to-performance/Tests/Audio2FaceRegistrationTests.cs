using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class Audio2FaceRegistrationTests
{
    const string ToolRoot = "local-tools/fixture";
    const string State = "state";
    const string Staging = "staging";
    const string Media = "media";
    const string TaskId = "audio2face-registration";
    const string RegressionBackend = "audio2face-3d-regression";
    static readonly string Build = new('b', 64);

    internal static async Task Run(Action<bool, string> check)
    {
        var parent = Path.GetFullPath(Path.Combine(".bubo", "areg"));
        var root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await VerifyRegistration(root, check);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static async Task VerifyRegistration(string root, Action<bool, string> check)
    {
        FileIdentity Write(string path, byte[] bytes)
        {
            var destination = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, bytes);
            return new FileIdentity(path, Workspace.Hash(destination));
        }

        FileIdentity Json<T>(string path, T value) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value, Workspace.Json));

        var worker = Write(ToolRoot + "/bubo-audio2face.exe", "inert test worker"u8.ToArray());
        byte[] fakeLibrary = [0x4d, 0x5a, 0, 0xff];
        var library = Write(ToolRoot + "/audio2x.dll", fakeLibrary);
        var sdkText = "Synthetic SDK license fixture\n"u8.ToArray();
        var modelText = "Synthetic model license fixture\n"u8.ToArray();
        var sdk = Write(ToolRoot + "/notices/sdk-license.txt", sdkText);
        var model = Write(ToolRoot + "/notices/model-license.txt", modelText);
        var solver = Write(ToolRoot + "/solver.bin", [0]);
        var blendshapes = new { config = "solver.bin", data = "solver.bin" };
        var descriptor = Json(ToolRoot + "/model.json", new
        {
            networkInfoPath = "solver.bin", networkPath = "solver.bin", emotionDatabasePath = "solver.bin",
            modelConfigPath = "solver.bin", modelDataPath = "solver.bin", blendshapePaths = new { skin = blendshapes, tongue = blendshapes }
        });
        var install = new SpeechInstallation("bubo-audio2face-installation/v1", "1ca0f02535ed774f5dbcd724a31cd486368dc783",
            "win-x64", "regression", "fixture", ToolRoot, worker, descriptor, [worker, library, sdk, model, solver, descriptor], 16_000);
        var policy = Json("inputs/media.json", new { fixture = true });
        object Reference(FileIdentity reference, string kind) => new { path = reference.Path, reference.Sha256, kind };

        async Task<PerformanceExecution<object>> Dispatch(FileIdentity[]? notices, SpeechInstallation? selected = null,
            string state = State, string staging = Staging, string media = Media,
            string operation = "provision", string? backend = RegressionBackend)
        {
            var installation = Json("inputs/installation.json", selected ?? install);
            var terms = Json("inputs/terms.json", new SpeechTerms("bubo-audio2face-terms/v1", TaskId,
                "local-audio2face-inference", installation, install.ModelId, DateTimeOffset.UtcNow.AddDays(1), true, 1));
            var registration = backend is null ? null : new PerformanceRegistrationRequest(backend, installation, terms, notices);
            var request = Write("inputs/request.json", PerformanceJson.Encode(new PerformanceRequest("bubo-performance-request/v1",
                "audio2face-fixture", operation, Registration: registration)));
            var context = Json("context.json", new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = TaskId,
                roots = new { state, staging, mediaState = media, tools = new[] { ToolRoot }, inputs = new[] { "inputs" },
                    outputs = Array.Empty<string>() },
                policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = Build, registrySha256 = Build },
                    libraries = Array.Empty<string>() },
                references = new[] { Reference(policy, "policy"), Reference(installation, "input"), Reference(terms, "rights"),
                    Reference(request, "input") },
                tools = new[] { new { path = Path.Combine(root, worker.Path), worker.Sha256, kind = "audio2face" } },
                budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = true }
            });
            var host = HostExecutionContext.Load(root, context.Path);
            var workspace = new Workspace(root, host);
            return await new PerformanceService(workspace, host, Build, null!, new Audio2FaceSpeech(workspace, host))
                .Execute(operation, request.Path, default, execute: operation == "provision");
        }

        async Task Reject(Func<Task<PerformanceExecution<object>>> action, string expected, string message)
        {
            try { _ = await action(); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
            {
                check(true, message);
                return;
            }
            throw new InvalidOperationException("Expected Audio2Face registration rejection: " + message);
        }

        const string requiresBoth = "requires the exact SDK and model license notices";
        await Reject(() => Dispatch(null), requiresBoth, "Audio2Face registration rejects missing SDK and model notices");
        await Reject(() => Dispatch([sdk]), requiresBoth, "Audio2Face registration rejects a missing model notice");
        await Reject(() => Dispatch([model]), requiresBoth, "Audio2Face registration rejects a missing SDK notice");
        await Reject(() => Dispatch([library, model]), requiresBoth, "Audio2Face registration rejects an SDK binary substituted for its notice");
        await Reject(() => Dispatch([sdk with { Sha256 = library.Sha256 }, model]), "selected checked inventory",
            "Audio2Face notice identities must bind exact inventory bytes");

        const string overlap = "separate from mutable roots";
        foreach (var other in new[] { "local-tools", ToolRoot + "/nested" })
        {
            await Reject(() => Dispatch([sdk, model], state: other), overlap, "Audio2Face tool and task state roots must be disjoint: " + other);
            await Reject(() => Dispatch([sdk, model], staging: other), overlap, "Audio2Face tool and staging roots must be disjoint: " + other);
            await Reject(() => Dispatch([sdk, model], media: other), overlap, "Audio2Face tool and media roots must be disjoint: " + other);
        }

        var renamedBinary = Write(sdk.Path, fakeLibrary);
        var changedInstall = install with { Files = install.Files.Select(file => file == sdk ? renamedBinary : file).ToArray() };
        await Reject(() => Dispatch([renamedBinary, model], changedInstall), "bounded UTF-8 text",
            "Audio2Face registration rejects binary content even at the selected SDK notice path with a matching inventory digest");
        var descriptorNotice = Write(sdk.Path, File.ReadAllBytes(Path.Combine(root, descriptor.Path)));
        var overlapping = install with { Files = install.Files.Select(file => file == sdk ? descriptorNotice : file).ToArray() };
        const string separateRoles = "model and worker files cannot serve as license notices";
        await Reject(() => Dispatch([descriptorNotice, model], overlapping with { Model = descriptorNotice }), separateRoles,
            "Audio2Face registration rejects a model descriptor declared at a reserved notice path");
        await Reject(() => Dispatch([descriptorNotice, model], overlapping), separateRoles,
            "Audio2Face registration rejects an exact copy of its selected model descriptor as a notice");
        var workerNotice = Write(sdk.Path, File.ReadAllBytes(Path.Combine(root, worker.Path)));
        var copiedWorker = install with { Files = install.Files.Select(file => file == sdk ? workerNotice : file).ToArray() };
        await Reject(() => Dispatch([workerNotice, model], copiedWorker), separateRoles,
            "Audio2Face registration rejects an exact copy of its selected worker as a notice");
        _ = Write(sdk.Path, sdkText);
        var duplicateNotice = Write(model.Path, sdkText);
        var duplicateInstall = install with { Files = install.Files.Select(file => file == model ? duplicateNotice : file).ToArray() };
        await Reject(() => Dispatch([sdk, duplicateNotice], duplicateInstall), "license notices require distinct content",
            "Audio2Face registration rejects identical valid UTF-8 notices at both canonical license roles");
        _ = Write(model.Path, modelText);
        check(!Directory.Exists(Path.Combine(root, State)), "Rejected Audio2Face registrations never create a receipt or task state");

        var discovery = await Dispatch(null, operation: "setup", backend: null);
        var diagnostics = JsonSerializer.SerializeToElement(discovery.Data, Workspace.Json);
        const string DiffusionBackend = "audio2face-3d-diffusion";
        var audioBackends = diagnostics.GetProperty("nativeProviders").EnumerateArray()
            .Select(provider => provider.GetProperty("id").GetString()!)
            .Where(id => id.StartsWith("audio2face", StringComparison.Ordinal)).ToArray();
        check(audioBackends.SequenceEqual([RegressionBackend, DiffusionBackend])
            && diagnostics.GetProperty("capabilities").GetProperty("backends").EnumerateArray()
                .Count(provider => audioBackends.Contains(provider.GetProperty("id").GetString())) == 2,
            "Audio2Face setup diagnostics and CLI capabilities advertise separate regression and diffusion profiles");
        var diffusion = install with { Profile = "diffusion", IdentityIndex = 1, Cadence = new(30, 1) };
        await Reject(() => Dispatch([model, sdk], diffusion, backend: RegressionBackend), "for this profile",
            "a diffusion installation cannot enter through the existing regression registration");
        await Reject(() => Dispatch([model, sdk], diffusion with { Cadence = null }, backend: DiffusionBackend),
            "identity and exact provider cadence", "diffusion must declare a provider cadence before installation verification");
        var diffusionPlan = await Dispatch([model, sdk], diffusion, operation: "setup", backend: DiffusionBackend);
        check(JsonSerializer.SerializeToElement(diffusionPlan.Data, Workspace.Json).GetProperty("inventory").GetProperty("backend").GetString()
            == DiffusionBackend, "an explicitly selected diffusion installation gets its own dry-run inventory");
        var result = await Dispatch([model, sdk], backend: RegressionBackend);
        var packet = JsonSerializer.SerializeToElement(result.Data, Workspace.Json);
        var inventory = packet.GetProperty("inventory");
        var receipt = packet.GetProperty("receipt").Deserialize<FileIdentity>(Workspace.Json)!;
        check(packet.GetProperty("stage").GetString() == "installation-registered"
            && inventory.GetProperty("backend").GetString() == RegressionBackend
            && inventory.GetProperty("notices").Deserialize<FileIdentity[]>(Workspace.Json)!.SequenceEqual([model, sdk])
            && !inventory.GetProperty("smokeTested").GetBoolean() && !inventory.GetProperty("qualified").GetBoolean()
            && Workspace.Hash(Path.Combine(root, receipt.Path)) == receipt.Sha256,
            "Audio2Face records exact SDK and model notice identities without launching the synthetic worker");
    }
}
