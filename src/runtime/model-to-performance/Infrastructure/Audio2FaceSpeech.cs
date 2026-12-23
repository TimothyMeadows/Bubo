using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Infrastructure;

/// <summary>Runs the explicitly selected and verified local Audio2Face worker under the shared owner.</summary>
public sealed class Audio2FaceSpeech(Workspace workspace, HostExecutionContext host) : IPerformanceSpeech
{
    static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal TimeProvider AuthorityTime { get; init; } = TimeProvider.System;
    internal Action<string>? ObserveLeasedInventoryEntry { get; init; }
    internal sealed record PreparedSpeech(HostNativeProcess Runner, FileIdentity[] Closure, string Directory,
        FileIdentity Pcm, int ProviderSampleCount, DecodedWave? PlayableAudio, HostExecutionContext? Scope = null,
        DateTimeOffset? Deadline = null);

    sealed record NativeSpeechAdmission(SpeechNativeInput Input, HostExecutionContext Scope, Action<CancellationToken> Verify,
        DateTimeOffset Deadline);

    public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation) => GenerateOwned(input, null, reserve, cancellation);

    public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation) => GenerateOwned(input, revalidate, reserve, cancellation);

    async Task<Audio2FaceProjection> GenerateOwned(SpeechNativeInput input, Action? additional,
        Func<CancellationToken, Task> reserve, CancellationToken cancellation)
    {
        var admission = AdmitSpeech(input, additional, cancellation);
        input = admission.Input;
        using var conditioningDeadline = input.Conditioning is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (conditioningDeadline is not null)
        {
            var remaining = admission.Deadline - AuthorityTime.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Audio2Emotion conditioning authorization expired.");
            if (remaining <= TimeSpan.FromMilliseconds(uint.MaxValue - 1)) conditioningDeadline.CancelAfter(remaining);
            cancellation = conditioningDeadline.Token;
        }
        var prepared = Prepare(admission, keepPlayableAudio: false, cancellation);
        var resultPath = input.Attempt + "/result.bin";
        await RunOwned(input, prepared, resultPath, incremental: false, reserve, cancellation, admission.Verify);
        using var stream = NativePerformanceDirectoryMover.OpenPhysicalReadFile(workspace.Resolve(resultPath), requireSingleLink: true);
        return DecodeOwnedCallbacks(stream, resultPath, input.Clock, input.Installation.SamplingRate,
            prepared.ProviderSampleCount, input.Mapping, cancellation, input.Installation.Cadence);
    }

    internal static Audio2FaceProjection DecodeOwnedCallbacks(Stream stream, string path, Clock clock, int rate,
        int sampleCount, Audio2FaceMap map, CancellationToken cancellation, FrameRate? cadence = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!stream.CanSeek || stream.Position != 0)
            throw new InvalidOperationException("Audio2Face callback output is missing, truncated or exceeds its byte ceiling.");
        var length = stream.Length;
        if (length is < 32 or > Audio2FaceTrack.MaximumOutputBytes)
            throw new InvalidOperationException("Audio2Face callback output is missing, truncated or exceeds its byte ceiling.");
        var bytes = new byte[(int)length];
        try
        {
            if (!ReadExactSnapshot(stream, bytes, cancellation))
                throw new InvalidOperationException("Audio2Face callback output length changed while reading its snapshot.");
            using var snapshot = new MemoryStream(bytes, writable: false);
            var projection = cadence is null ? Audio2FaceTrack.Decode(snapshot, clock, rate, sampleCount, map, cancellation)
                : Audio2FaceTrack.Decode(snapshot, clock, rate, sampleCount, map, cadence, cancellation);
            cancellation.ThrowIfCancellationRequested();
            return projection with { Callbacks = new FileIdentity(path, Convert.ToHexStringLower(SHA256.HashData(bytes))) };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation) => StartLiveCore(input, revalidate, reserve, cancellation, null);

    public Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken stopRequested, CancellationToken cancellation) => StartLiveCore(input, revalidate, reserve, cancellation,
            stopRequested);

    Audio2FaceLiveWorker StartLiveCore(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
        CancellationToken cancellation, CancellationToken? stopRequested)
    {
        if (input.Conditioning is not null)
            throw new InvalidOperationException("Internal Audio2Emotion conditioning is only available for offline speech.");
        if (input.Installation.Profile != "regression")
            throw new InvalidOperationException("Incremental speech requires the registered Audio2Face regression profile.");
        var admission = AdmitSpeech(input, revalidate, cancellation);
        input = admission.Input;
        var prepared = Prepare(admission, keepPlayableAudio: true, cancellation);
        try
        {
            var packetDirectory = input.Attempt + "/packets";
            var packets = new Audio2FacePacketCapture(workspace.ResolveWrite(packetDirectory));
            var completion = RunOwned(input, prepared, packetDirectory, incremental: true, reserve, cancellation, admission.Verify,
                stopRequested);
            return new Audio2FaceLiveWorker(prepared.PlayableAudio!, prepared.ProviderSampleCount, packetDirectory,
                completion, packets.Read, async (count, token) =>
            {
                await completion.WaitAsync(token);
                await packets.VerifyClosed(count, token);
            })
            {
                GuardianOutcome = stopRequested is null ? null : completion,
                VerifyStoppedPackets = stopRequested is null ? null : packets.VerifyStopped
            };
        }
        catch
        {
            Array.Clear(prepared.PlayableAudio!.Samples);
            throw;
        }
    }

    NativeSpeechAdmission AdmitSpeech(SpeechNativeInput input, Action? additional, CancellationToken cancellation)
    {
        _ = host.RegisteredReferenceByteLimit(input.Wav.Path, "input", input.Wav.Sha256, PcmWave.MaximumBytes);
        var scope = ScopeSpeech(input, cancellation);
        scope.RequireDeferredReference(input.Wav.Path, "input", input.Wav.Sha256);
        var scopedWorkspace = new Workspace(scope.Root, scope);
        var bound = input.BindRegisteredSelection(scopedWorkspace, cancellation);
        var authority = bound.BindAuthority(scopedWorkspace, cancellation, additional, out var deadline, out var conditioning, AuthorityTime);
        return new(bound with { Conditioning = conditioning }, scope, authority, deadline);
    }

    HostExecutionContext ScopeSpeech(SpeechNativeInput input, CancellationToken cancellation)
    {
        var rig = input.LiveAdmission is { } reference
            ? PerformanceAudioContext.ReadSpeechAdmissionRig(host, input, reference, cancellation) : null;
        return PerformanceAudioContext.EnsureWaveCustody(host, cancellation, NativePerformanceDirectoryMover.OpenSingleLinkInput,
            PerformanceAudioContext.SpeechMetadataBounds(input.InstallationRef, input.Map, input.Authorization, input.Terms,
                input.LiveAdmission, input.DispatchMetadata, rig, input.Conditioning?.Selection));
    }

    PreparedSpeech Prepare(NativeSpeechAdmission admission, bool keepPlayableAudio, CancellationToken cancellation)
    {
        var input = admission.Input;
        var scope = admission.Scope;
        void Revalidate() => admission.Verify(cancellation);
        var install = input.Installation;
        var runner = new HostNativeProcess(scope, new NativeProcess());
        if (scope.MaxPrivateBytes is not null && !runner.SupportsPrivateMemoryLimit)
            throw new PlatformNotSupportedException("Selected Audio2Face memory ceiling cannot be enforced on this host.");
        if (input.Conditioning is { } chosen && Overlap(install.ToolRoot, chosen.Installation.ToolRoot))
            throw new InvalidOperationException("Audio2Emotion conditioning requires its own closed tool directory.");
        var closure = AdmitInstallation(install, cancellation, incremental: keepPlayableAudio);
        if (input.Conditioning is not null)
            closure = [.. closure, .. VerifyConditioning(input, cancellation, Revalidate)];
        if (Overlap(input.Attempt, install.ToolRoot))
            throw new InvalidOperationException("The private Audio2Face attempt overlaps the selected installation.");
        if (Overlap(input.Wav.Path, install.ToolRoot) || Overlap(input.Wav.Path, input.Attempt))
            throw new InvalidOperationException("Authorized audio overlaps the worker installation or attempt.");
        var directory = workspace.ResolveWrite(input.Attempt);
        if (Directory.Exists(directory)) throw new InvalidOperationException("The private Audio2Face attempt already exists.");
        var maximumWave = scope.RegisteredReferenceByteLimit(input.Wav.Path, "input", input.Wav.Sha256, PcmWave.MaximumBytes);
        var decoded = ReadAuthorizedWave(() => scope.OpenRegisteredReference(input.Wav.Path, "input", input.Wav.Sha256, cancellation),
            input.Wav.Sha256, input.PlayableStart.Value, input.PlayableEnd.Value, scope.MaxPrivateBytes, cancellation, Revalidate, maximumWave);
        try
        {
            if (decoded.Rate != input.Clock.Rate || decoded.Samples.LongLength != input.Clock.Length.Value
                || keepPlayableAudio && decoded.Channels != 1)
                throw new InvalidOperationException("The decoded WAV differs from the approved playable clock or live mono layout.");
            if (!decoded.Samples.Any(sample => Math.Abs(sample) > 0.00001f))
                throw new InvalidOperationException("The selected speech take is silent.");
            Revalidate();
            var pcm = PcmWave.Resample(decoded, install.SamplingRate, cancellation, scope.MaxPrivateBytes);
            try
            {
                Revalidate();
                CreateAttemptDirectory(directory);
                var pcmPath = input.Attempt + "/audio.pcm";
                var recordedPcm = WriteOwnedPcm(workspace.ResolveWrite(pcmPath), pcmPath, install.SamplingRate, pcm, cancellation, Revalidate);
                if (!keepPlayableAudio) Array.Clear(decoded.Samples);
                return new PreparedSpeech(runner, closure, directory, recordedPcm, pcm.Length, keepPlayableAudio ? decoded : null,
                    scope, admission.Deadline);
            }
            finally { Array.Clear(pcm); }
        }
        catch
        {
            Array.Clear(decoded.Samples);
            throw;
        }
    }

    internal static DecodedWave DecodeOwnedWave(Stream wave, string sha256, long start, long end, long? memoryBudget,
        CancellationToken cancellation, Action? revalidate = null, long maximumWave = PcmWave.MaximumBytes) =>
        PcmWave.DecodeAuthenticated(wave, sha256, start, end, memoryBudget, cancellation, revalidate, maximumWave);

    internal static DecodedWave ReadAuthorizedWave(Func<Stream> open, string sha256, long start, long end,
        long? memoryBudget, CancellationToken cancellation, Action revalidate, long maximumWave = PcmWave.MaximumBytes)
    {
        cancellation.ThrowIfCancellationRequested();
        revalidate();
        using var wave = open();
        revalidate();
        if (wave.Length > maximumWave)
            throw new InvalidOperationException("The private WAV exceeds its registered byte limit.");
        return DecodeOwnedWave(wave, sha256, start, end, memoryBudget, cancellation, revalidate, maximumWave);
    }

    static bool ReadExactSnapshot(Stream input, byte[] bytes, CancellationToken cancellation)
    {
        for (var offset = 0; offset < bytes.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = Math.Min(65_536, bytes.Length - offset);
            input.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        return input.ReadByte() == -1;
    }

    internal static void CreateAttemptDirectory(string directory) => PrivateAttemptDirectory.Create(directory);

    internal static FileIdentity WriteOwnedPcm(string outputPath, string relative, int rate, float[] pcm,
        CancellationToken cancellation = default, Action? revalidate = null)
    {
        cancellation.ThrowIfCancellationRequested();
        revalidate?.Invoke();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var output = new FileStream(outputPath, options);
        using var hash = SHA256.Create();
        using var hashing = new CryptoStream(output, hash, CryptoStreamMode.Write, leaveOpen: true);
        using var buffered = new BufferedStream(hashing, 64 * 1024);
        cancellation.ThrowIfCancellationRequested();
        revalidate?.Invoke();
        Audio2FaceTrack.WritePcm(buffered, rate, pcm, cancellation);
        buffered.Flush();
        hashing.FlushFinalBlock();
        output.Flush(flushToDisk: true);
        return new FileIdentity(relative, Convert.ToHexStringLower(hash.Hash!));
    }

    async Task<GpuGuardianOutcome?> RunOwned(SpeechNativeInput input, PreparedSpeech prepared, string resultPath, bool incremental,
        Func<CancellationToken, Task> reserve, CancellationToken cancellation, Action<CancellationToken> verifyAuthority,
        CancellationToken? stopRequested = null)
    {
        using var crypto = BindLinuxCrypto(input.Installation.Worker, prepared.Closure, cancellation);
        var outcome = await LaunchOwned(input, prepared, resultPath, incremental, token =>
        {
            // The guardian has already rehashed the declared files under the lease.
            // Check the complete directory inventory again so new dependencies cannot join the launch.
            _ = AdmitInstallation(input.Installation, token, verifyBytes: false, observeEntry: ObserveLeasedInventoryEntry);
            if (input.Conditioning is not null)
                _ = VerifyConditioning(input, token, () => verifyAuthority(token), verifyBytes: false);
            verifyAuthority(token);
            return reserve(token);
        }, cancellation, crypto?.Identity, verifyAuthority, stopRequested);
        _ = AdmitInstallation(input.Installation, cancellation);
        if (input.Conditioning is not null) _ = VerifyConditioning(input, cancellation, () => verifyAuthority(cancellation));
        return outcome;
    }

    NativePerformanceDirectoryMover.Audio2FaceCryptoLease? BindLinuxCrypto(FileIdentity worker, FileIdentity[] dependencies,
        CancellationToken cancellation)
    {
        if (!OperatingSystem.IsLinux()) return null;
        using var executable = NativePerformanceDirectoryMover.OpenPhysicalReadFile(workspace.Resolve(worker.Path), requireSingleLink: true);
        if (!Audio2FaceElfDependencies.RequiresOpenSsl3(executable, worker.Sha256, requireElf: true, cancellation)) return null;
        var folder = Path.GetDirectoryName(worker.Path)!.Replace('\\', '/');
        var companion = dependencies.SingleOrDefault(entry => entry.Path == folder + "/libcrypto.so.3")
            ?? throw new InvalidOperationException("The OpenSSL 3 runtime library must be inventoried next to the Audio2Face worker.");
        return NativePerformanceDirectoryMover.HoldAudio2FaceCrypto(workspace.Resolve(companion.Path), companion.Sha256, cancellation);
    }

    internal async Task<GpuGuardianOutcome?> LaunchOwned(SpeechNativeInput input, PreparedSpeech prepared, string resultPath, bool incremental,
        Func<CancellationToken, Task> reserve, CancellationToken cancellation, string? linuxCryptoIdentity = null,
        Action<CancellationToken>? verifyAuthority = null, CancellationToken? stopRequested = null)
    {
        var install = input.Installation;
        var scoped = prepared.Scope ?? ScopeSpeech(input, cancellation);
        scoped.RequireDeferredReference(input.Wav.Path, "input", input.Wav.Sha256);
        var scopedWorkspace = new Workspace(scoped.Root, scoped);
        verifyAuthority ??= token => input.RevalidateAuthority(scopedWorkspace, token);
        var runner = prepared.Scope is not null || ReferenceEquals(scoped, host) ? prepared.Runner : new HostNativeProcess(scoped, new NativeProcess());
        async Task VerifyAndReserve(CancellationToken token)
        {
            void VerifyAuthority() => verifyAuthority(token);
            VerifyAuthority();
            scoped.VerifyBoundedReference(input.Wav.Path, "input", input.Wav.Sha256, PcmWave.MaximumBytes,
                token, minimumBytes: 44, beforeBody: VerifyAuthority);
            VerifyAuthority();
            await reserve(token);
            VerifyAuthority();
        }
        IEnumerable<FileIdentity> references = prepared.Closure.Concat(
            [input.InstallationRef, input.Terms, input.Authorization, input.Map, prepared.Pcm]);
        if (input.Conditioning is { } selected)
            references = references.Concat([selected.Selection.Installation, selected.Selection.Terms]);
        var inputs = references.Select(reference => new GpuInputIdentity(reference.Path, reference.Sha256)).ToArray();
        var worker = workspace.Resolve(install.Worker.Path);
        var binaryDirectory = Path.GetDirectoryName(worker)!;
        var environment = new Dictionary<string, string>
        {
            ["CUDA_VISIBLE_DEVICES"] = "0", ["CUDA_CACHE_DISABLE"] = "1",
            ["PATH"] = OperatingSystem.IsWindows() ? binaryDirectory + Path.PathSeparator + Environment.SystemDirectory : "/usr/bin:/bin",
            ["LD_LIBRARY_PATH"] = OperatingSystem.IsLinux() ? binaryDirectory : "",
            ["LD_PRELOAD"] = "", ["LD_AUDIT"] = "",
            ["TEMP"] = prepared.Directory, ["TMP"] = prepared.Directory, ["TMPDIR"] = prepared.Directory
        };
        if (OperatingSystem.IsLinux()) environment["BUBO_AUDIO2FACE_LIBCRYPTO_IDENTITY"] = linuxCryptoIdentity ?? "";
        // Preserve the three-argument offline ABI. Earlier workers ignore this
        // binding and rebuilt workers verify it against the owned PCM bytes.
        if (!incremental) environment["BUBO_AUDIO2FACE_PCM_SHA256"] = prepared.Pcm.Sha256;
        var model = workspace.Resolve(install.Model.Path);
        var pcm = workspace.Resolve(prepared.Pcm.Path);
        var result = workspace.ResolveWrite(resultPath);
        string[] arguments = (incremental, install.IdentityIndex) switch
        {
            (true, null) => ["--stream", model, pcm, result, "--pcm-sha256", prepared.Pcm.Sha256],
            (false, int identity) when install.Cadence is { } cadence => ["--diffusion", FormattableString.Invariant($"{identity}"),
                FormattableString.Invariant($"{cadence.Numerator}"), FormattableString.Invariant($"{cadence.Denominator}"),
                model, pcm, result, "--pcm-sha256", prepared.Pcm.Sha256],
            (false, null) => [model, pcm, result],
            _ => throw new InvalidOperationException("Incremental Audio2Face requires the regression worker.")
        };
        if (input.Conditioning is { } conditioning)
        {
            if (incremental) throw new InvalidOperationException("Internal Audio2Emotion conditioning is only available for offline speech.");
            if (install.IdentityIndex is null) arguments = [.. arguments, "--pcm-sha256", prepared.Pcm.Sha256];
            arguments = [.. arguments, "--internal-audio2emotion-v2.2", workspace.Resolve(conditioning.Installation.Model.Path)];
        }
        var spec = new GpuProcessSpec(worker, arguments, prepared.Directory,
            workspace.ResolveWrite(input.Attempt + "/worker.log"), host.TimeoutSeconds, host.MaxLogBytes,
            host.MaxPrivateBytes, environment, inputs, MaximumWaitSeconds: Math.Min(300, host.TimeoutSeconds))
        {
            ParentVerifiedWave = new(input.Wav.Path, input.Wav.Sha256),
            AuthorityExpiresAt = prepared.Deadline
        };
        if (incremental && stopRequested is { } stop)
            return await runner.RunGpuWithCooperativeStop(spec, stop, cancellation, VerifyAndReserve);
        await runner.RunGpu(spec, cancellation, VerifyAndReserve);
        return null;
    }
    public void VerifyExistingInstallation(SpeechInstallation installation, CancellationToken cancellation) =>
        _ = AdmitInstallation(installation, cancellation, requireMatchingPlatform: false);

    internal FileIdentity[] VerifyConditioning(SpeechNativeInput input, CancellationToken cancellation, Action revalidate, bool verifyBytes = true)
    {
        var install = input.Conditioning!.Installation;
        var root = workspace.Relative(install.ToolRoot);
        if (root != install.ToolRoot || !host.ToolRoots.Any(tool => root.StartsWith(tool + "/", Comparison) || root.Equals(tool, Comparison))
            || new[] { input.Attempt, input.Wav.Path, host.StateRoot, host.StagingRoot, host.MediaStateRoot }
                .Any(other => Overlap(other, root)))
            throw new InvalidOperationException("Audio2Emotion conditioning requires its own closed tool directory.");
        var names = PerformanceService.ConditioningInventoryNames;
        if (install.Files is null || install.Files.Length != names.Length || install.Files.Any(item => item is null || !Mixer.IsDigest(item.Sha256)))
            throw new InvalidOperationException("Audio2Emotion conditioning needs its exact six-file installation.");
        var files = new Dictionary<string, FileIdentity>(StringComparer.Ordinal);
        foreach (var item in install.Files)
            if (!files.TryAdd(item.Path, item)) throw new InvalidOperationException("Audio2Emotion conditioning contains a duplicate file.");
        var custody = new NativeFileCustody.WaveReferenceGuard { PrivateWaves = NativeFileCustody.RegisteredPrivateWaves(host) };
        foreach (var name in names)
        {
            if (!files.TryGetValue(root + "/" + name, out var item))
                throw new InvalidOperationException("Audio2Emotion conditioning is missing an exact required file: " + name);
            cancellation.ThrowIfCancellationRequested();
            revalidate();
            if (!verifyBytes) continue;
            using var stream = NativeFileCustody.OpenDistinctDependency(workspace.Resolve(item.Path), custody, requireSingleLink: true);
            if (stream.Length is < 1 or > 8L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("Audio2Emotion conditioning file exceeds its byte bounds.");
            revalidate();
            if (Convert.ToHexStringLower(SHA256.HashDataAsync(stream, cancellation).AsTask().GetAwaiter().GetResult()) != item.Sha256)
                throw new InvalidOperationException("Audio2Emotion conditioning file changed: " + name);
        }
        if (Directory.EnumerateFileSystemEntries(workspace.Resolve(root)).Take(names.Length + 1)
            .Any(entry => !files.ContainsKey(workspace.Relative(entry))))
            throw new InvalidOperationException("Audio2Emotion conditioning contains an unexpected directory entry.");
        revalidate();
        if (!verifyBytes) return install.Files;
        using var model = NativeFileCustody.OpenDistinctDependency(workspace.Resolve(install.Model.Path), custody, requireSingleLink: true);
        if (model.Length is < 2 or > 65_536) throw new InvalidOperationException("Invalid Audio2Emotion model descriptor size.");
        revalidate();
        var bytes = new byte[(int)model.Length];
        if (!ReadExactSnapshot(model, bytes, cancellation) || Convert.ToHexStringLower(SHA256.HashData(bytes)) != install.Model.Sha256)
            throw new InvalidOperationException("The Audio2Emotion model descriptor changed.");
        ValidateConditioningDescriptor(bytes);
        return install.Files;
    }

    internal static void ValidateConditioningDescriptor(ReadOnlySpan<byte> bytes)
    {
        var document = JsonNode.Parse(bytes)?.AsObject();
        if (document is null || document.Count != 3 || document["networkInfoPath"]?.GetValue<string>() != "network_info.json"
            || document["networkPath"]?.GetValue<string>() != "network.trt"
            || document["modelConfigPath"]?.GetValue<string>() != "model_config.json")
            throw new InvalidOperationException("Audio2Emotion must use its local installed TensorRT plan and exact vendor configuration.");
    }

    FileIdentity[] AdmitInstallation(SpeechInstallation install, CancellationToken cancellation, bool verifyBytes = true,
        bool requireMatchingPlatform = true, bool incremental = false, Action<string>? observeEntry = null)
    {
        var platform = OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsLinux() ? "linux-x64" : "";
        if (install.Target is not ("win-x64" or "linux-x64") || requireMatchingPlatform
            && (RuntimeInformation.ProcessArchitecture != Architecture.X64 || install.Target != platform))
            throw new PlatformNotSupportedException("Audio2Face supports an explicitly installed matching Windows or Linux x64 worker.");
        var toolRoot = workspace.Relative(install.ToolRoot);
        if (toolRoot != install.ToolRoot || !host.ToolRoots.Any(root => toolRoot.Equals(root, Comparison)
                || toolRoot.StartsWith(root + "/", Comparison))
            || new[] { host.StateRoot, host.StagingRoot, host.MediaStateRoot }.Any(root => Overlap(root, toolRoot)))
            throw new InvalidOperationException("Audio2Face installation must be inside its exact declared tool store and separate from mutable roots.");
        if (install.Files is null || install.Files.Length is < 4 or > 256)
            throw new InvalidOperationException("Audio2Face installation needs a complete finite dependency inventory.");
        var closure = new Dictionary<string, FileIdentity>(Comparer);
        var custody = new NativeFileCustody.WaveReferenceGuard { PrivateWaves = NativeFileCustody.RegisteredPrivateWaves(host) };
        const long maximumDependencyBytes = 8L * 1024 * 1024 * 1024;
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
            var path = workspace.Resolve(entry.Path);
            using (var actual = NativeFileCustody.OpenDistinctDependency(path, custody))
            {
                if (actual.Length is < 1 or > maximumDependencyBytes
                    || verifyBytes && Convert.ToHexStringLower(SHA256.HashData(actual)) != entry.Sha256)
                    throw new InvalidOperationException("Audio2Face dependency digest or size differs: " + entry.Path);
            }
            observeEntry?.Invoke(entry.Path);
        }
        if (!closure.TryGetValue(install.Worker.Path, out var worker) || worker != install.Worker
            || !closure.TryGetValue(install.Model.Path, out var model) || model != install.Model
            || !install.Model.Path.EndsWith("/model.json", StringComparison.Ordinal)
            || Path.GetFileName(worker.Path) != (install.Target == "win-x64" ? "bubo-audio2face.exe" : "bubo-audio2face")
            || host.HashToolFile(workspace.Resolve(worker.Path), file => NativeFileCustody.OpenDistinctDependency(file, custody)) != worker.Sha256)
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
        if (install.Target == "linux-x64" && verifyBytes)
        {
            using var executable = NativePerformanceDirectoryMover.OpenPhysicalReadFile(workspace.Resolve(worker.Path), requireSingleLink: true);
            var usesCrypto = Audio2FaceElfDependencies.RequiresOpenSsl3(executable, worker.Sha256, requireMatchingPlatform, cancellation);
            var crypto = workerFolder + "/libcrypto.so.3";
            if ((usesCrypto || incremental) && (!closure.TryGetValue(crypto, out var entry) || entry.Path != crypto))
                throw new InvalidOperationException("The OpenSSL 3 runtime library must be inventoried next to the Audio2Face worker.");
            if (incremental && !usesCrypto)
                throw new InvalidOperationException("Select a Linux incremental Audio2Face worker with the inventoried OpenSSL 3 mapping guard.");
        }
        CheckRegressionModel(install.Model, closure, custody);
        return install.Files;
    }

    void CheckRegressionModel(FileIdentity model, Dictionary<string, FileIdentity> closure, NativeFileCustody.WaveReferenceGuard custody)
    {
        var path = workspace.Resolve(model.Path);
        using var stream = NativeFileCustody.OpenDistinctDependency(path, custody, requireSingleLink: true);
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
