using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Infrastructure;

/// <summary>Runs only the verified local regression worker under the shared owner.</summary>
public sealed class Audio2FaceSpeech(Workspace workspace, HostExecutionContext host) : IPerformanceSpeech
{
    static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public async Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation)
    {
        var install = input.Installation;
        var runner = new HostNativeProcess(host, new NativeProcess());
        if (host.MaxPrivateBytes is not null && !runner.SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("Selected Audio2Face memory ceiling cannot be enforced on this host.");
        var closure = AdmitInstallation(install, cancellation);
        if (Overlap(input.Attempt, install.ToolRoot))
            throw new InvalidOperationException("The private Audio2Face attempt overlaps the selected installation.");
        if (Overlap(input.Wav.Path, install.ToolRoot) || Overlap(input.Wav.Path, input.Attempt))
            throw new InvalidOperationException("Authorized audio overlaps the worker installation or attempt.");
        var directory = workspace.ResolveWrite(input.Attempt);
        if (Directory.Exists(directory)) throw new InvalidOperationException("The private Audio2Face attempt already exists.");
        var wavePath = workspace.Resolve(input.Wav.Path);
        DecodedWave decoded;
        using (var wave = new FileStream(wavePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (wave.Length > PcmWave.MaximumBytes || Convert.ToHexStringLower(SHA256.HashData(wave)) != input.Wav.Sha256)
                throw new InvalidOperationException("The exact WAV identity or size changed.");
            wave.Position = 0;
            decoded = PcmWave.Decode(wave, input.PlayableStart.Value, input.PlayableEnd.Value, cancellation);
            wave.Position = 0;
            if (Convert.ToHexStringLower(SHA256.HashData(wave)) != input.Wav.Sha256)
                throw new InvalidOperationException("The WAV input changed while decoding.");
        }
        if (decoded.Rate != input.Clock.Rate)
            throw new InvalidOperationException("Decoded WAV sample rate differs from the approved playable clock.");
        if (!decoded.Samples.Any(sample => Math.Abs(sample) > 0.00001f))
            throw new InvalidOperationException("The selected speech take is silent.");
        var pcm = PcmWave.Resample(decoded, install.SamplingRate, cancellation);
        Directory.CreateDirectory(directory);
        var pcmPath = input.Attempt + "/audio.pcm";
        using (var output = new FileStream(workspace.ResolveWrite(pcmPath), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Audio2FaceTrack.WritePcm(output, install.SamplingRate, pcm);
            output.Flush(flushToDisk: true);
        }
        var resultPath = input.Attempt + "/result.bin";
        var inputs = closure.Concat(new[] { input.InstallationRef, input.Terms, input.Wav, input.Authorization, input.Map,
            new FileIdentity(pcmPath, workspace.HashProjectFile(pcmPath)) })
            .Select(reference => new GpuInputIdentity(reference.Path, reference.Sha256)).ToArray();
        var worker = workspace.Resolve(install.Worker.Path);
        var binaryDirectory = Path.GetDirectoryName(worker)!;
        var environment = new Dictionary<string, string>
        {
            ["CUDA_VISIBLE_DEVICES"] = "0", ["CUDA_CACHE_DISABLE"] = "1",
            ["PATH"] = OperatingSystem.IsWindows() ? binaryDirectory + Path.PathSeparator + Environment.SystemDirectory : "/usr/bin:/bin",
            ["LD_LIBRARY_PATH"] = OperatingSystem.IsLinux() ? binaryDirectory : "",
            ["LD_PRELOAD"] = "", ["LD_AUDIT"] = "",
            ["TEMP"] = directory, ["TMP"] = directory, ["TMPDIR"] = directory
        };
        var spec = new GpuProcessSpec(worker, [workspace.Resolve(install.Model.Path), workspace.Resolve(pcmPath), workspace.ResolveWrite(resultPath)],
            directory, workspace.ResolveWrite(input.Attempt + "/worker.log"), host.TimeoutSeconds, host.MaxLogBytes,
            host.MaxPrivateBytes, environment, inputs, MaximumWaitSeconds: Math.Min(300, host.TimeoutSeconds));
        await runner.RunGpu(spec, cancellation, token =>
        {
            // The guardian has already rehashed the declared files under the lease.
            // Check the complete directory inventory again so new dependencies cannot join the launch.
            _ = AdmitInstallation(install, token, verifyBytes: false);
            return reserve(token);
        });
        _ = AdmitInstallation(install, cancellation);
        using var stream = File.OpenRead(workspace.Resolve(resultPath));
        return Audio2FaceTrack.Decode(stream, input.Clock, install.SamplingRate, pcm.Length, input.Mapping, cancellation);
    }

    public void VerifyExistingInstallation(SpeechInstallation installation, CancellationToken cancellation) =>
        _ = AdmitInstallation(installation, cancellation, requireMatchingPlatform: false);

    FileIdentity[] AdmitInstallation(SpeechInstallation install, CancellationToken cancellation, bool verifyBytes = true,
        bool requireMatchingPlatform = true)
    {
        var platform = OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsLinux() ? "linux-x64" : "";
        if (install.Target is not ("win-x64" or "linux-x64") || requireMatchingPlatform
            && (RuntimeInformation.ProcessArchitecture != Architecture.X64 || install.Target != platform))
            throw new PlatformNotSupportedException("Audio2Face regression supports an explicitly installed matching Windows or Linux x64 worker.");
        var toolRoot = workspace.Relative(install.ToolRoot);
        if (toolRoot != install.ToolRoot || !host.ToolRoots.Any(root => toolRoot.Equals(root, Comparison)
                || toolRoot.StartsWith(root + "/", Comparison))
            || new[] { host.StateRoot, host.StagingRoot, host.MediaStateRoot }.Any(root => Overlap(root, toolRoot)))
            throw new InvalidOperationException("Audio2Face installation must be inside its exact declared tool store and separate from mutable roots.");
        if (install.Files is null || install.Files.Length is < 4 or > 256)
            throw new InvalidOperationException("Audio2Face installation needs a complete finite dependency inventory.");
        var closure = new Dictionary<string, FileIdentity>(Comparer);
        var directories = new HashSet<string>(Comparer) { toolRoot };
        foreach (var entry in install.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry is null || !Mixer.IsDigest(entry.Sha256) || workspace.Relative(entry.Path) != entry.Path
                || !entry.Path.StartsWith(toolRoot + "/", Comparison) || !closure.TryAdd(entry.Path, entry))
                throw new InvalidOperationException("Audio2Face installation contains a duplicate or out-of-root inventory entry.");
            var parent = Path.GetDirectoryName(entry.Path)?.Replace('\\', '/');
            while (parent is not null && parent.StartsWith(toolRoot + "/", Comparison) && directories.Add(parent))
                parent = Path.GetDirectoryName(parent)?.Replace('\\', '/');
            var actual = new FileInfo(workspace.Resolve(entry.Path));
            if (!actual.Exists || actual.Length is < 1 or > 8L * 1024 * 1024 * 1024
                || verifyBytes && workspace.HashProjectFile(entry.Path) != entry.Sha256)
                throw new InvalidOperationException("Audio2Face dependency digest or size differs: " + entry.Path);
        }
        if (!closure.TryGetValue(install.Worker.Path, out var worker) || worker != install.Worker
            || !closure.TryGetValue(install.Model.Path, out var model) || model != install.Model
            || !install.Model.Path.EndsWith("/model.json", StringComparison.Ordinal)
            || Path.GetFileName(worker.Path) != (install.Target == "win-x64" ? "bubo-audio2face.exe" : "bubo-audio2face")
            || host.HashToolFile(workspace.Resolve(worker.Path)) != worker.Sha256)
            throw new InvalidOperationException("The registered worker executable or model configuration is missing from the exact installation.");

        foreach (var folder in directories)
        foreach (var entry in Directory.EnumerateFileSystemEntries(workspace.Resolve(folder)).Take(257))
        {
            var relative = workspace.Relative(entry);
            if (!directories.Contains(relative) && !closure.ContainsKey(relative))
                throw new InvalidOperationException("Unexpected file or directory in the Audio2Face installation: " + relative);
        }
        var sdkName = install.Target == "win-x64" ? "audio2x.dll" : "libaudio2x.so";
        var workerFolder = Path.GetDirectoryName(worker.Path)!.Replace('\\', '/');
        if (!closure.ContainsKey(workerFolder + "/" + sdkName))
            throw new InvalidOperationException("The pinned SDK library must be inventoried next to the worker executable.");
        if (verifyBytes) CheckRegressionModel(install.Model, closure);
        return install.Files;
    }

    void CheckRegressionModel(FileIdentity model, Dictionary<string, FileIdentity> closure)
    {
        var path = workspace.Resolve(model.Path);
        using var stream = File.OpenRead(path);
        if (stream.Length is < 2 or > 65_536) throw new InvalidOperationException("Invalid regression model descriptor size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != model.Sha256)
            throw new InvalidOperationException("Regression model descriptor changed.");
        var document = JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidOperationException("Missing regression model descriptor.");
        var folder = Path.GetDirectoryName(model.Path)!.Replace('\\', '/');
        void RequireFile(JsonNode? value)
        {
            var relative = value?.GetValue<string>();
            if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || relative.Contains(':')
                || relative.Split('/').Any(segment => segment is "" or "." or "..")
                || !closure.ContainsKey(folder + "/" + relative))
                throw new InvalidOperationException("A referenced regression model resource is outside the exact inventoried closure.");
        }
        foreach (var name in new[] { "networkInfoPath", "networkPath", "emotionDatabasePath", "modelConfigPath", "modelDataPath" })
            RequireFile(document[name]);
        foreach (var group in new[] { "skin", "tongue" })
        foreach (var key in new[] { "config", "data" })
            RequireFile(document["blendshapePaths"]?[group]?[key]);
    }

    static bool Overlap(string first, string second) => first.Equals(second, Comparison)
        || first.StartsWith(second + "/", Comparison) || second.StartsWith(first + "/", Comparison);
}
