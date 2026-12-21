using System.Runtime.InteropServices;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Infrastructure;

/// <summary>Executes the fixed, cache-only GNM worker under Bubo's shared native owner.</summary>
public sealed class GnmPerformanceWorker(Workspace workspace, HostExecutionContext host, AuditedResources resources) : IPerformanceGnm
{
    const string Bundle = "resources/model-to-performance/providers/gnm/";
    const int MaximumFiles = 32_768;
    const long Gib = 1024L * 1024 * 1024;
    static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public async Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The registered GNM Python and enforced committed-memory owner require Windows x64.");
        var runner = new HostNativeProcess(host, new NativeProcess());
        if (host.MaxPrivateBytes is null || !runner.SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("GNM requires a finite enforceable committed-memory ceiling.");
        var install = input.Installation;
        var toolRoot = Canonical(install.ToolRoot);
        if (!host.ToolRoots.Any(root => Within(toolRoot, root)) || new[] { input.Attempt, host.StateRoot, host.StagingRoot, host.MediaStateRoot }
                .Any(root => Within(root, toolRoot) || Within(toolRoot, root))
            || input.References.Any(reference => Within(reference.Path, toolRoot) || Within(reference.Path, input.Attempt)))
            throw new InvalidOperationException("GNM installation and exact inputs must be separate from mutable attempt and media roots.");
        var installation = VerifyInstallation(install, input.Operation, cancellation);
        var bundle = new[] { "bootstrap.py", "worker.py", "native.py", "track.py" }
            .ToDictionary(name => name, name => new GpuInputIdentity(resources.Resolve(Bundle + name), resources.Hash(Bundle + name)), StringComparer.Ordinal);
        var attempt = workspace.ResolveWrite(input.Attempt);
        if (Directory.Exists(attempt) || File.Exists(attempt)) throw new InvalidOperationException("GNM private attempt already exists.");
        Directory.CreateDirectory(attempt);
        var capture = input.Source.Capture;
        var models = new Dictionary<string, string>
        {
            ["headBasis"] = workspace.Resolve(install.Models.HeadBasis.Path), ["mapper"] = workspace.Resolve(install.Models.Mapper.Path)
        };
        var packet = new Dictionary<string, object>
        {
            ["schemaVersion"] = "bubo-gnm-worker-request/v2", ["operation"] = input.Operation,
            ["models"] = models, ["clock"] = input.Source.Clock, ["bindings"] = input.Source.Bindings,
            ["producer"] = input.Producer
        };
        if (capture is null)
        {
            models["decoder"] = workspace.Resolve(install.Models.Decoder!.Path);
            packet["pose"] = input.Source.Pose!;
        }
        else
        {
            models["glr"] = workspace.Resolve(install.Models.Glr!);
            models["gmr"] = workspace.Resolve(install.Models.Gmr!);
            packet["capture"] = new
            {
                rgb = workspace.Resolve(capture.Rgb.Path), timeline = workspace.Resolve(capture.Timeline.Path),
                capture.Accelerator, capture.Preset, capture.MinimumLandmarks, capture.CaptureEyes, capture.MaximumGapMs
            };
        }
        var request = input.Attempt + "/worker-request.json";
        using (var stream = new FileStream(workspace.ResolveWrite(request), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, packet, Workspace.Json);
            stream.Flush(flushToDisk: true);
        }
        var track = input.Attempt + "/worker-track.json";
        var evidence = input.Attempt + "/worker-evidence.json";
        var requestIdentity = new FileIdentity(request, workspace.HashProjectFile(request));
        var executable = workspace.Resolve(install.Python.Path);
        var args = new[] { "-I", "-B", "-S", bundle["bootstrap.py"].Path, install.PythonVersion, Path.GetDirectoryName(executable)!,
            workspace.Resolve(install.SitePackages),
            bundle["worker.py"].Path, workspace.Resolve(request), workspace.ResolveWrite(track), workspace.ResolveWrite(evidence),
            requestIdentity.Sha256 };
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = Path.GetDirectoryName(executable) + Path.PathSeparator + Environment.SystemDirectory,
            ["TEMP"] = attempt, ["TMP"] = attempt, ["TMPDIR"] = attempt,
            ["PYTHONPATH"] = "", ["PYTHONHOME"] = "", ["PYTHONUSERBASE"] = "", ["PYTHONSTARTUP"] = "",
            ["HF_HUB_OFFLINE"] = "1", ["TRANSFORMERS_OFFLINE"] = "1", ["HF_DATASETS_OFFLINE"] = "1",
            ["HF_HUB_DISABLE_TELEMETRY"] = "1", ["HF_HOME"] = Path.Combine(attempt, "hf"),
            ["XDG_CACHE_HOME"] = Path.Combine(attempt, "cache"), ["KERAS_HOME"] = Path.Combine(attempt, "keras"),
            ["JAX_ENABLE_COMPILATION_CACHE"] = "0", ["JAX_PLATFORMS"] = capture?.Accelerator == "gpu" ? "cuda" : "cpu",
            ["XLA_PYTHON_CLIENT_PREALLOCATE"] = "false", ["XLA_FLAGS"] = "",
            ["CUDA_VISIBLE_DEVICES"] = capture?.Accelerator == "gpu" ? "0" : "-1", ["CUDA_CACHE_DISABLE"] = "1",
            ["HTTP_PROXY"] = "", ["HTTPS_PROXY"] = "", ["ALL_PROXY"] = ""
        };
        var inputs = installation.Concat(input.References).Select(file => new GpuInputIdentity(file.Path, file.Sha256))
            .Concat(bundle.Values).Append(new GpuInputIdentity(request, requestIdentity.Sha256)).ToArray();
        var spec = new GpuProcessSpec(executable, args, attempt, workspace.ResolveWrite(input.Attempt + "/worker.log"),
            host.TimeoutSeconds, host.MaxLogBytes, host.MaxPrivateBytes, environment, inputs, MaximumWaitSeconds: Math.Min(300, host.TimeoutSeconds));
        await runner.RunGpu(spec, cancellation, async token =>
        {
            _ = VerifyInstallation(install, input.Operation, token);
            token.ThrowIfCancellationRequested();
            await reserve(token);
        });
        _ = VerifyInstallation(install, input.Operation, cancellation);
        foreach (var (name, expected) in bundle)
            if (resources.Hash(Bundle + name) != expected.Sha256)
                throw new InvalidOperationException("The audited GNM worker bundle changed during execution.");
        return new GnmWorkerResult(Output(track, 64 * 1024 * 1024), Output(evidence, 2 * 1024 * 1024), requestIdentity);
    }

    internal FileIdentity[] VerifyInstallation(GnmInstallation install, string operation, CancellationToken cancellation)
    {
        var root = install.ToolRoot;
        if (install.Files is null || install.Files.Length is < 12 or > MaximumFiles)
            throw new InvalidOperationException("GNM requires a bounded complete Python, weights and notices inventory.");
        var files = new Dictionary<string, FileIdentity>(Paths);
        var dirs = new HashSet<string>(Paths) { root };
        long bytes = 0;
        foreach (var file in install.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (file is null || !Mixer.IsDigest(file.Sha256) || Canonical(file.Path) == root || !Within(file.Path, root)
                || !files.TryAdd(file.Path, file))
                throw new InvalidOperationException("GNM installation contains a duplicate or out-of-root file.");
            for (var parent = Parent(file.Path); !Paths.Equals(parent, root) && dirs.Add(parent); parent = Parent(parent)) { }
            var info = new FileInfo(workspace.Resolve(file.Path));
            if (!info.Exists || info.Length > 8 * Gib || (bytes += info.Length) > 32 * Gib
                || workspace.HashProjectFile(file.Path) != file.Sha256)
                throw new InvalidOperationException("GNM installed closure differs from its exact inventory or size bound.");
        }
        foreach (var folder in dirs)
        foreach (var item in Directory.EnumerateFileSystemEntries(workspace.Resolve(folder)).Take(MaximumFiles + 1))
        {
            cancellation.ThrowIfCancellationRequested();
            var path = workspace.Relative(item);
            if (!files.ContainsKey(path) && !dirs.Contains(path))
                throw new InvalidOperationException("GNM installed closure contains an unexpected entry.");
        }
        void RequireFile(FileIdentity exact, string suffix)
        {
            if (exact is null || !exact.Path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                || !files.TryGetValue(Canonical(exact.Path), out var found) || exact != found
                || new FileInfo(workspace.Resolve(exact.Path)).Length < 1)
                throw new InvalidOperationException("GNM required executable, model or notice is missing from the verified closure.");
        }
        var pythonHome = Parent(install.Python.Path);
        RequireFile(install.Python, "/python.exe");
        if (host.HashToolFile(workspace.Resolve(install.Python.Path)) != install.Python.Sha256
            || !files.ContainsKey(pythonHome + "/python312.dll") || !Within(Canonical(install.SitePackages), pythonHome)
            || !files.ContainsKey(pythonHome + "/python312.zip") && !(files.ContainsKey(pythonHome + "/Lib/os.py")
                && files.ContainsKey(pythonHome + "/Lib/encodings/__init__.py"))
            || files.Keys.Any(file => Parent(file).Equals(pythonHome, StringComparison.OrdinalIgnoreCase) && file.EndsWith("._pth", StringComparison.OrdinalIgnoreCase))
            || !files.ContainsKey(install.SitePackages + "/gnm/gnm_specs.py") || !files.ContainsKey(install.SitePackages + "/numpy/__init__.py")
            || !files.ContainsKey(install.SitePackages + "/jax/__init__.py") || !files.ContainsKey(install.SitePackages + "/ai_edge_litert/__init__.py"))
            throw new InvalidOperationException("GNM requires the exact registered standalone Python and isolated dependency directory.");
        RequireFile(install.Notices, "");
        RequireFile(install.Models.HeadBasis, ".npz");
        RequireFile(install.Models.Mapper, ".tflite");
        if (!files.ContainsKey(Parent(install.Models.Mapper.Path) + "/metadata.json"))
            throw new InvalidOperationException("The GNM mapper metadata is missing from the exact closure.");
        if (operation == "poses")
        {
            if (install.Models.Decoder is null || install.Models.Glr is not null || install.Models.Gmr is not null)
                throw new InvalidOperationException("GNM Head requires one explicit local decoder.");
            RequireFile(install.Models.Decoder, ".npz");
        }
        else
        {
            if (install.Models.Decoder is not null || install.Models.Glr is null || install.Models.Gmr is null
                || Paths.Equals(install.Models.Glr, install.Models.Gmr))
                throw new InvalidOperationException("GNM Prediction requires distinct local GLR and GMR checkpoints.");
            foreach (var checkpoint in new[] { install.Models.Glr, install.Models.Gmr })
                if (!dirs.Contains(Canonical(checkpoint)) || !files.TryGetValue(checkpoint + "/metadata.json", out var metadata)
                    || metadata.Path != checkpoint + "/metadata.json" || !files.TryGetValue(checkpoint + "/model.tflite", out var weights)
                    || weights.Path != checkpoint + "/model.tflite" || new FileInfo(workspace.Resolve(weights.Path)).Length < 1
                    || files.Keys.Count(file => Paths.Equals(Parent(file), checkpoint) && file.EndsWith(".tflite", StringComparison.OrdinalIgnoreCase)) != 1)
                    throw new InvalidOperationException("Each GNM checkpoint needs exact metadata and a unique pinned TFLite weights file.");
        }
        return install.Files;
    }

    FileIdentity Output(string path, int maximum)
    {
        var file = new FileInfo(workspace.Resolve(path));
        if (!file.Exists || file.Length < 1 || file.Length > maximum) throw new InvalidOperationException("GNM worker output exceeded its bound or was missing.");
        return new FileIdentity(path, workspace.HashProjectFile(path));
    }

    string Canonical(string value) => !string.IsNullOrEmpty(value) && workspace.Relative(value) == value
        ? value : throw new InvalidOperationException("GNM needs canonical project-relative installation paths.");
    static string Parent(string value) => value[..Math.Max(0, value.LastIndexOf('/'))];
    static bool Within(string child, string root) => Paths.Equals(child, root) || child.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
}
