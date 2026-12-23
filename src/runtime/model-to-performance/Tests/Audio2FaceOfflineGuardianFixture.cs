using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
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
    const string TaskId = "offline-pcm-guardian";
    const int Rate = 16_000;
    const int SampleCount = 65_536;
    const string Observation = "fixture-observation.json";
    const string DigestVariable = "BUBO_AUDIO2FACE_PCM_SHA256";
    const string DeadlineFixture = "BUBO_TEST_GUARDIAN_FINAL_ADMISSION";
    const string FinalAdmissionMarker = "final-guardian-admission.txt";
    const string RigLimitFixture = "BUBO_TEST_GUARDIAN_LIVE_RIG_LIMIT";
    const string LiveRigFile = "inputs/live-rig.json";
    const string RigReadMarker = "guardian-live-rig-observation.txt";
    const string LiveStopMode = "native-live-cooperative-stop";
    const int LiveStopSamples = 800;

    internal static Task<int> ServeGuardian(string[] arguments)
    {
        if (Environment.GetEnvironmentVariable(RigLimitFixture) == "1")
        {
            var rig = Path.GetFullPath(LiveRigFile);
            var marker = Path.GetFullPath(State + "/" + RigReadMarker);
            void Record(string observation) => File.AppendAllText(marker, observation + "\n");
            return GpuGuardian.Serve(arguments, path =>
            {
                if (path != rig) return File.OpenRead(path);
                var descriptor = new ObservedReference(path, read: () => Record("read"), eof: () => Record("eof"));
                try { Record("opened:" + descriptor.Length); return descriptor; }
                catch { descriptor.Dispose(); throw; }
            }, TimeProvider.System);
        }
        if (Environment.GetEnvironmentVariable(DeadlineFixture) != "1")
            return GpuGuardian.Serve(arguments);

        var clock = new AuthorityClock(DateTimeOffset.UtcNow);
        var policy = Path.GetFullPath("inputs/media.json");
        var scans = 0;
        return GpuGuardian.Serve(arguments, path =>
        {
            if (path != policy || ++scans != 5) return File.OpenRead(path);
            // The first four samples come from child load and explicit guardian
            // freshness. This fifth EOF is the final HostNativeProcess.Admit.
            return new ObservedReference(path, eof: () =>
            {
                File.WriteAllText(Path.GetFullPath(State + "/" + FinalAdmissionMarker), scans.ToString());
                clock.UtcNow = DateTimeOffset.UtcNow.AddHours(1);
            });
        }, clock);
    }

    internal static bool IsWorker => Path.GetFileNameWithoutExtension(Environment.ProcessPath) is Image or "bubo-audio2face";

    internal static int Worker(string[] arguments)
    {
        if (arguments is ["--stream", var streamModel, var streamPcm, var packets, "--pcm-sha256", var streamDigest])
            return StopWorker(streamModel, streamPcm, packets, streamDigest);
        var diffusion = arguments is ["--diffusion", "2", "30", "1", ..];
        var fields = diffusion ? arguments[4..] : arguments;
        var conditioned = fields is [_, _, _, "--pcm-sha256", _, "--internal-audio2emotion-v2.2", _];
        var valid = diffusion ? fields is [_, _, _, "--pcm-sha256", _] || conditioned : fields.Length == 3 || conditioned;
        if (!valid)
        {
            Console.Error.WriteLine("The offline fixture requires its selected exact offline argument form.");
            return 43;
        }
        var model = fields[0];
        var pcm = fields[1];
        var output = fields[2];
        using var descriptor = JsonDocument.Parse(File.ReadAllBytes(model));
        var mode = descriptor.RootElement.ValueKind == JsonValueKind.String
            ? descriptor.RootElement.GetString() : descriptor.RootElement.GetProperty("fixtureMode").GetString();
        var digest = Environment.GetEnvironmentVariable(DigestVariable);
        if (diffusion != (mode is "diffusion" or "diffusion-conditioned" or "public-diffusion-generate")
            || conditioned != (mode is "conditioned" or "diffusion-conditioned") || fields.Length > 3 && fields[4] != digest)
            return 44;
        if (conditioned)
        {
            using var selected = JsonDocument.Parse(File.ReadAllBytes(fields[6]));
            if (selected.RootElement.GetProperty("networkPath").GetString() != "network.trt"
                || File.ReadAllText(Path.Combine(Path.GetDirectoryName(fields[6])!, "network.trt")) != "synthetic local plan") return 44;
        }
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
        if (mode == "public-generate" || diffusion || conditioned)
        {
            var cadence = diffusion ? 30 : 60;
            var interval = (Rate + cadence - 1) / cadence;
            using var writer = new BinaryWriter(File.Create(output));
            writer.Write("BUBOA2F1"u8);
            foreach (var value in new[] { Rate, cadence, 1, 2, 1, 2 }) writer.Write(value);
            writer.Write((byte)0);
            writer.Write((byte)3);
            writer.Write("jaw"u8);
            writer.Write(-(long)interval);
            writer.Write(0L);
            writer.Write(0f);
            writer.Write(0L);
            writer.Write((long)interval);
            writer.Write(.5f);
        }
        else File.WriteAllText(output, "CPU callback placeholder");
        return 0;
    }

    static int StopWorker(string model, string pcm, string packets, string digest)
    {
        using var descriptor = JsonDocument.Parse(File.ReadAllBytes(model));
        if (descriptor.RootElement.GetProperty("fixtureMode").GetString() != LiveStopMode || Workspace.Hash(pcm) != digest)
            return 43;

        void Publish(string name, Action<BinaryWriter> write)
        {
            var final = Path.Combine(packets, name);
            var pending = final + ".pending";
            using (var writer = new BinaryWriter(File.Create(pending))) write(writer);
            File.Move(pending, final);
        }

        Directory.CreateDirectory(packets);
        Publish("open.bin", writer =>
        {
            writer.Write("BUBOAFS1"u8);
            foreach (var value in new[] { Rate, 60, 1, LiveStopSamples, 1 }) writer.Write(value);
            writer.Write((byte)0);
            writer.Write((byte)3);
            writer.Write("jaw"u8);
        });
        Publish("frames-00000000.bin", writer =>
        {
            writer.Write("BUBOAFB1"u8);
            writer.Write(0);
            writer.Write(533);
            writer.Write(2);
            writer.Write(0L);
            writer.Write(267L);
            writer.Write(0f);
            writer.Write(267L);
            writer.Write(533L);
            writer.Write(.5f);
        });
        var pid = Path.Combine(Environment.CurrentDirectory, "cooperative-worker-pid.bin");
        using (var writer = new BinaryWriter(File.Create(pid + ".pending"))) writer.Write(Environment.ProcessId);
        File.Move(pid + ".pending", pid);

        // This is the simulated solver's safe checkpoint. No more callbacks or
        // completion are emitted. Only the actual guardian can drive its stdin.
        var line = Console.ReadLine();
        if (line is not { Length: 70 } || line.Split(' ') is not ["stop", var job, var nonce]
            || !Guid.TryParseExact(job, "N", out _) || !Guid.TryParseExact(nonce, "N", out _)) return 43;
        Console.Write("stopped " + job + " " + nonce + "\n");
        Console.Out.Flush();
        return 42;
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
            foreach (var mode in new[] { "exact", "disagreement", "legacy", "conditioned", "diffusion", "diffusion-conditioned",
                "conditioned-plan-changed", "oversized-wav", "cancel-wav",
                "initial-withdrawal", "initial-eof-withdrawal", "leased-withdrawal", "leased-partial-withdrawal",
                "child-final-admission-expiry", "wave-as-grant", "wave-as-installation", "metadata-decode-alias",
                "metadata-decode-alternate-handle", "metadata-decode-single-link-wav", "metadata-decode-foreign-regular",
                "metadata-decode-unverifiable-wrapper", "metadata-independent-file", "public-speech-installation-descriptor",
                "public-speech-request-descriptor", "public-speech-decode-ceiling",
                "public-speech-reservation", "public-speech-reservation-mutated",
                "public-speech-reservation-incomplete-receipt", "public-speech-reservation-unavailable-claim",
                "public-speech-reservation-claim-changes-on-receipt-read", "public-speech-reservation-canceled",
                "guardian-dependency-alias", "guardian-dependency-distinct",
                "public-loader", "public-loader-oversized", "deferred-noop-oversized", "context-default-validator",
                "public-service", "public-service-hardlink",
                "guardian-meta-installation", "guardian-meta-map", "guardian-meta-authorization", "guardian-meta-terms", "guardian-meta-live-rig",
                "native-wrong-installation", "native-wrong-map", "native-expired-grant", "native-expired-terms" })
                await RunCase(Directory.CreateDirectory(Path.Combine(root.FullName, mode)).FullName, apphost, mode, check);
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                foreach (var mode in new[] { "public-generate", "public-diffusion-generate", "native-generate-refuse", "native-generate-cap",
                    "native-generate-prepare-withdrawal", "native-generate-prepare-expiry", "native-generate-lease-eof",
                    "native-generate-inventory-withdrawal", "native-generate-inventory-model", "native-generate-reservation-expiry" })
                    await RunCase(Directory.CreateDirectory(Path.Combine(root.FullName, mode)).FullName, apphost, mode, check);
                if (OperatingSystem.IsWindows())
                {
                    foreach (var mode in new[] { "native-live-refuse", "native-live-cap", "native-live-prepare-withdrawal",
                        "native-live-prepare-expiry", "native-live-lease-eof", "native-live-reservation-expiry" })
                        await RunCase(Directory.CreateDirectory(Path.Combine(root.FullName, mode)).FullName, apphost, mode, check);
                    await RunCase(Directory.CreateDirectory(Path.Combine(root.FullName, LiveStopMode)).FullName, apphost, LiveStopMode, check);
                }
                else Console.WriteLine("NOT RUN: live preparation CPU fixture requires the Windows x64 worker ABI.");
            }
            else Console.WriteLine("NOT RUN: full public Generate and StartLive CPU worker fixtures require an x64 apphost.");
        }
        finally { await DeleteFixture(root); }
    }

    internal static async Task RunCooperativeStop(Action<bool, string> check)
    {
        var apphost = Environment.ProcessPath;
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || apphost is null
            || Path.GetFileNameWithoutExtension(apphost).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("NOT RUN: cooperative CPU stream fixture requires a built Windows x64 apphost.");
            return;
        }
        var root = Directory.CreateTempSubdirectory("bubo-audio2face-cooperative-stop-");
        try { await RunCase(root.FullName, apphost, LiveStopMode, check); }
        finally { await DeleteFixture(root); }
    }

    static async Task DeleteFixture(DirectoryInfo root)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                root.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && retry < 20
                && error is (UnauthorizedAccessException or IOException))
            {
                // A retired process image can remain briefly unavailable for deletion on Windows.
                await Task.Delay(100);
            }
        }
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

        var publicGenerate = mode is "public-generate" or "public-diffusion-generate";
        var diffusion = mode is "diffusion" or "diffusion-conditioned" or "public-diffusion-generate";
        var conditioned = mode is "conditioned" or "diffusion-conditioned" or "conditioned-plan-changed";
        var nativePublic = mode.StartsWith("native-", StringComparison.Ordinal);
        var dependencyControl = mode is "guardian-dependency-alias" or "guardian-dependency-distinct";
        var decodeControl = mode is "metadata-decode-alias" or "metadata-decode-alternate-handle" or "metadata-decode-single-link-wav"
            or "metadata-decode-foreign-regular" or "metadata-decode-unverifiable-wrapper";
        var directDescriptorControl = mode is "public-speech-installation-descriptor" or "public-speech-request-descriptor";
        var directCapControl = mode == "public-speech-decode-ceiling";
        var independentControl = mode == "metadata-independent-file";
        var openRefusal = mode.EndsWith("-refuse", StringComparison.Ordinal);
        var growthCap = mode.EndsWith("-cap", StringComparison.Ordinal);
        var prepareWithdrawal = mode.EndsWith("-prepare-withdrawal", StringComparison.Ordinal);
        var prepareExpiry = mode.EndsWith("-prepare-expiry", StringComparison.Ordinal);
        var leaseEof = mode.EndsWith("-lease-eof", StringComparison.Ordinal);
        var reservationExpiry = mode.EndsWith("-reservation-expiry", StringComparison.Ordinal);
        var inventoryWithdrawal = mode.EndsWith("-inventory-withdrawal", StringComparison.Ordinal);
        var inventoryModelChange = mode == "native-generate-inventory-model";
        var stageControl = prepareWithdrawal || prepareExpiry || leaseEof || reservationExpiry || inventoryWithdrawal || inventoryModelChange;
        var nativeLive = mode.StartsWith("native-live-", StringComparison.Ordinal);
        var cooperativeLive = mode == LiveStopMode;
        var realPreparation = publicGenerate || nativePublic;
        var workerName = (realPreparation ? "bubo-audio2face" : Image) + (OperatingSystem.IsWindows() ? ".exe" : "");
        var tool = Directory.CreateDirectory(Path.Combine(root, ToolRoot));
        var dependencyPath = Path.Combine(tool.FullName, "ordinary-dependency.bin");
        if (dependencyControl) WriteWave(dependencyPath);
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
        var model = realPreparation ? Json(ToolRoot + "/model.json", new
        {
            fixtureMode = mode, networkInfoPath = "fixture.bin", networkPath = "fixture.bin", emotionDatabasePath = "fixture.bin",
            modelConfigPath = "fixture.bin", modelDataPath = "fixture.bin", blendshapePaths = new
            {
                skin = new { config = "fixture.bin", data = "fixture.bin" },
                tongue = new { config = "fixture.bin", data = "fixture.bin" }
            }
        }) : Json(ToolRoot + "/model.json", mode);
        if (realPreparation)
        {
            File.WriteAllText(Path.Combine(tool.FullName, OperatingSystem.IsWindows() ? "audio2x.dll" : "libaudio2x.so"), "inert CPU fixture");
            File.WriteAllText(Path.Combine(tool.FullName, "fixture.bin"), "inert fixture model");
        }
        var inventory = Directory.EnumerateFiles(tool.FullName).Order(StringComparer.Ordinal)
            .Select(file => Identity(ToolRoot + "/" + Path.GetFileName(file))).ToArray();
        var installation = new SpeechInstallation("bubo-audio2face-installation/v1", "1ca0f02535ed774f5dbcd724a31cd486368dc783",
            OperatingSystem.IsWindows() ? "win-x64" : "linux-x64", diffusion ? "diffusion" : "regression", "cpu-fixture",
            ToolRoot, worker, model, inventory, Rate)
        {
            IdentityIndex = diffusion ? 2 : null,
            Cadence = diffusion ? new(30, 1) : null
        };
        var installationRef = Json("inputs/installation.json", installation);
        var policy = Json("inputs/media.json", new { fixture = true });
        var clockControl = new AuthorityClock(DateTimeOffset.UtcNow);
        var expiry = clockControl.GetUtcNow().AddMinutes(5);
        var termsDeadline = expiry.AddMinutes(inventoryModelChange ? -1 : 1);
        var liveDeadline = nativeLive ? expiry.AddMinutes(-2) : (DateTimeOffset?)null;
        var expectedDeadline = liveDeadline ?? (termsDeadline < expiry ? termsDeadline : expiry);
        var terms = Json("inputs/terms.json", new SpeechTerms("bubo-audio2face-terms/v1", TaskId,
            "local-audio2face-inference", installationRef, installation.ModelId,
            mode == "native-expired-terms" ? DateTimeOffset.UnixEpoch : termsDeadline, true, 1));
        var sourcePath = Path.Combine(root, "inputs", "source.wav");
        WriteWave(sourcePath);
        var source = Identity("inputs/source.wav");
        var unrelatedPath = Path.Combine(root, "inputs", "unselected.wav");
        File.Copy(sourcePath, unrelatedPath);
        var unrelated = Identity("inputs/unselected.wav");
        var independent = new FileIdentity("inputs/independent.bin", source.Sha256);
        var independentPath = Path.GetFullPath(independent.Path, root);
        if (independentControl) File.Copy(sourcePath, independentPath);
        var authorization = Json("inputs/authorization.json", new InputAuthorization(
            "bubo-performance-input-authorization/v1", TaskId, "model-to-performance", "speech-analysis", source,
            mode == "native-expired-grant" ? DateTimeOffset.UnixEpoch : expiry, true));
        var mapping = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "jaw", "jaw", 0)]);
        var map = Json("inputs/map.json", mapping);
        var clock = new Clock(Rate, new Tick(cooperativeLive ? LiveStopSamples : 2));
        var speechSelection = new SpeechRequest(source, authorization, installationRef, terms, map, clock, new Tick(0), clock.Length);
        var liveRig = Json(LiveRigFile, new Rig("bubo-face-rig/v1", new string('e', 64),
            [new("jaw", "articulation", new("shapeKeyWeight", "Face", "Jaw"), 0, 0, 1)]));
        var liveAdmission = Json("inputs/live-admission.json", new Audio2FaceLiveAdmission("bubo-audio2face-live-admission/v1", TaskId,
            "model-to-performance-audio2face-live", true, expiry, speechSelection, liveRig));
        var request = Json("inputs/request.json", new
        {
            schemaVersion = "bubo-performance-request/v1", requestId = "guardian-wav", operation = "speech",
            speech = new SpeechRequest(source, mode == "wave-as-grant" ? source : authorization,
                mode == "wave-as-installation" ? source : installationRef, terms, map, clock, new Tick(0), new Tick(2))
        });
        var observedMetadataPath = Path.GetFullPath(mode == "public-speech-request-descriptor" ? request.Path : installationRef.Path, root);
        var originalMetadataLength = new FileInfo(observedMetadataPath).Length;
        object Reference(FileIdentity file, string kind) => new { file.Path, file.Sha256, kind };
        var references = new List<object> { Reference(policy, "policy"), Reference(installationRef, "input"), Reference(terms, "rights"),
            Reference(authorization, "rights"), Reference(source, "input"), Reference(unrelated, "input"), Reference(map, "input"),
            Reference(request, "input"), Reference(liveAdmission, "rights"), Reference(liveRig, "input") };
        (string Endpoint, BufferedPerformanceTicket Ticket, FileIdentity Open, FileIdentity Request)? liveStop = null;
        if (cooperativeLive)
        {
            var endpoint = BufferedPerformancePipe.CreateEndpoint();
            var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 1);
            var limits = new LivePerformanceLimits(Rate, 1, LiveStopSamples, 512, 8, 260, 267, 267, 267,
                LiveStopSamples, TimeSpan.FromSeconds(25), LiveUnderrun.HoldThenRelease);
            var open = Json("inputs/live-open.json", new Audio2FaceLiveOpen("bubo-audio2face-live-open/v1", true,
                ticket, speechSelection, liveRig, liveAdmission, limits));
            var stream = Json("inputs/live-request.json", new
            {
                schemaVersion = "bubo-performance-request/v1", requestId = "guardian-stream", operation = "stream",
                stream = new BufferedStreamRequest(true, open, endpoint) { Profile = "audio2face-3d-regression" }
            });
            references.Add(Reference(open, "input"));
            references.Add(Reference(stream, "input"));
            liveStop = (endpoint, ticket, open, stream);
        }
        if (independentControl) references.Add(Reference(independent, "input"));
        Audio2EmotionNativeInput? conditioning = null;
        Audio2EmotionTerms? conditioningTerms = null;
        if (conditioned)
        {
            const string separateRoot = "tools/conditioned";
            Directory.CreateDirectory(Path.Combine(root, separateRoot));
            FileIdentity FileBytes(string name, string contents)
            {
                File.WriteAllText(Path.Combine(root, separateRoot, name), contents);
                return Identity(separateRoot + "/" + name);
            }
            var conditioningModel = Json(separateRoot + "/model.json", new
                { networkInfoPath = "network_info.json", networkPath = "network.trt", modelConfigPath = "model_config.json" });
            var sourceNetwork = FileBytes("network.onnx", "synthetic CPU source network bytes");
            var license = FileBytes("LICENSE", "Synthetic fixture, no vendor model or license.");
            var selectedModel = new Audio2EmotionInstallation("bubo-audio2emotion-installation/v1", PerformanceService.ConditioningRelease,
                installation.SdkRevision, installation.Target, separateRoot, conditioningModel, sourceNetwork, license,
                [conditioningModel, sourceNetwork, license, FileBytes("network.trt", "synthetic local plan"),
                    Json(separateRoot + "/network_info.json", new { fixtureInputs = 2 }),
                    Json(separateRoot + "/model_config.json", new { fixture = true })]);
            var descriptor = Json("inputs/conditioning-installation.json", selectedModel);
            conditioningTerms = new Audio2EmotionTerms("bubo-audio2emotion-terms/v1", TaskId,
                "offline-audio2face-internal-conditioning", PerformanceService.ConditioningRelease,
                installationRef, descriptor, conditioningModel, sourceNetwork, license, source,
                speechSelection.PlayableStart, speechSelection.PlayableEnd, expiry, true);
            var selection = new Audio2EmotionConditioning(PerformanceService.ConditioningProfile,
                descriptor, Json("inputs/conditioning-terms.json", conditioningTerms));
            conditioning = new Audio2EmotionNativeInput(selection, selectedModel);
            references.Add(Reference(selection.Installation, "input"));
            references.Add(Reference(selection.Terms, "rights"));
        }
        var context = Json("context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = TaskId,
            roots = new { state = State, staging = "staging", mediaState = "media",
                tools = conditioning is null ? new[] { ToolRoot } : new[] { ToolRoot, conditioning.Installation.ToolRoot },
                inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default",
                    definitionSha256 = policy.Sha256, registrySha256 = policy.Sha256 }, libraries = Array.Empty<string>() },
            references,
            tools = new[] { new { path = Path.Combine(root, worker.Path), worker.Sha256, kind = "audio2face" } },
            budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = false }
        });
        if (liveStop is { } live)
        {
            await VerifyCooperativeLive(root, context, worker, source, live.Endpoint, live.Ticket, live.Open, live.Request, check);
            return;
        }
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var verifyingUnderGuardian = false;
        var guardedOpens = 0;
        var guardedReads = 0;
        var nativeOpens = 0;
        int[] stageReads = [0, 0], stageEof = [0, 0];
        GrowingWaveDescriptor? growing = null;
        var metadataGrowth = mode switch
        {
            "guardian-meta-installation" => (installationRef, 1_048_576),
            "guardian-meta-map" => (map, 262_144),
            "guardian-meta-authorization" => (authorization, 65_536),
            "guardian-meta-terms" => (terms, 65_536),
            "guardian-meta-live-rig" => (liveRig, 1_048_576),
            _ => ((FileIdentity?)null, 0)
        };
        var observeMetadataGrowth = false;
        var decodeArmed = false;
        var redirectedDecode = Path.Combine(root, "inputs", "different-metadata.bin");
        var decodeOpens = 0;
        var decodeHashReads = 0;
        var decodeAliasReads = 0;
        var decodeObserverCalls = 0;
        var armedWaveOpens = 0;
        var independentReads = 0;
        var initialEof = 0;
        var genericReadsAfterWaveEof = 0;
        var metadataEof = 0;
        var leasedFileClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? receiptAttempt = null;
        const string reservationPrefix = "public-speech-reservation-";
        var receiptScenario = mode.StartsWith(reservationPrefix, StringComparison.Ordinal) ? mode[reservationPrefix.Length..] : "";
        var receiptFixture = new ProviderReceiptFixture(() => receiptAttempt, receiptScenario);
        void WithdrawAuthorization() => File.WriteAllText(Path.Combine(root, authorization.Path), "{}");
        void WithdrawLiveAdmission() => File.WriteAllText(Path.Combine(root, liveAdmission.Path), "{}");
        var verification = new HostExecutionContext.ReferenceVerification(growthCap ? new FileInfo(sourcePath).Length : PcmWave.MaximumBytes, file =>
        {
            if (!file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                if ((directDescriptorControl || directCapControl) && decodeArmed && file == observedMetadataPath)
                {
                    var pass = ++decodeOpens;
                    void Observe()
                    {
                        if (pass == 1) decodeHashReads++;
                        else decodeAliasReads++;
                    }
                    if (pass == 1) return new ObservedReference(file, Observe, eof: Observe);
                    if (directDescriptorControl) return new ObservedReference(sourcePath, Observe, eof: Observe);
                    using (var growth = File.OpenWrite(file)) growth.SetLength(originalMetadataLength + 1);
                    return new ObservedReference(file, Observe, eof: Observe);
                }
                if (independentControl && file == independentPath)
                    return new ObservedReference(file, () => independentReads++);
                if (decodeControl && decodeArmed && file == Path.GetFullPath(installationRef.Path, root))
                {
                    var pass = ++decodeOpens;
                    void Observe()
                    {
                        if (pass == 1) decodeHashReads++;
                        else decodeAliasReads++;
                    }
                    if (pass != 1)
                    {
                        if (mode == "metadata-decode-unverifiable-wrapper")
                            return new ObservedWave(File.OpenRead(file), Observe, eof: Observe);
                        var opened = mode switch
                        {
                            "metadata-decode-alternate-handle" or "metadata-decode-foreign-regular" => redirectedDecode,
                            "metadata-decode-single-link-wav" => sourcePath,
                            _ => file,
                        };
                        return new ObservedReference(opened, Observe, eof: Observe);
                    }
                    return new ObservedReference(file, Observe, closed: () =>
                    {
                        if (mode is "metadata-decode-unverifiable-wrapper" or "metadata-decode-single-link-wav") return;
                        if (mode == "metadata-decode-foreign-regular")
                        {
                            File.Copy(file, redirectedDecode);
                            return;
                        }
                        var alias = mode == "metadata-decode-alternate-handle" ? redirectedDecode : file;
                        if (alias == file) File.Delete(file);
                        CreateHardLink(sourcePath, alias);
                    });
                }
                if (mode == "initial-eof-withdrawal" && initialEof != 0 && file == Path.GetFullPath(installationRef.Path, root))
                    genericReadsAfterWaveEof++;
                if (!observeMetadataGrowth || metadataGrowth.Item1 is not { } selected || file != Path.GetFullPath(selected.Path, root))
                    return receiptFixture.Open(file);
                return new ObservedReference(file, share: FileShare.ReadWrite, eof: () =>
                    {
                        if (++metadataEof != 3) return;
                        using var changed = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        changed.SetLength(metadataGrowth.Item2 + 1);
                    });
            }
            if (decodeArmed && (directDescriptorControl || directCapControl)) armedWaveOpens++;
            if (independentControl) throw new InvalidOperationException("The distinct non-WAV control must never open its deferred WAV.");
            if (file != sourcePath) throw new InvalidOperationException("An unselected WAV must never be opened.");
            if (nativePublic)
            {
                nativeOpens++;
                if (openRefusal) throw new InvalidOperationException("The registered WAV opener refused native preparation.");
                if (growthCap) return growing = new GrowingWaveDescriptor(file);
                if (stageControl)
                {
                    var pass = nativeOpens - 1;
                    return new ObservedReference(file, () =>
                    {
                        stageReads[pass]++;
                        if (pass != 0) return;
                        if (prepareWithdrawal)
                        {
                            if (nativeLive) WithdrawLiveAdmission();
                            else WithdrawAuthorization();
                        }
                        if (prepareExpiry) clockControl.UtcNow = expiry;
                    }, maximumRead: prepareWithdrawal || prepareExpiry ? 32 : int.MaxValue, observeAfterRead: true, eof: () =>
                    {
                        stageEof[pass]++;
                        if (leaseEof && pass == 1)
                        {
                            if (nativeLive) WithdrawLiveAdmission();
                            else WithdrawAuthorization();
                        }
                    });
                }
            }
            if (!verifyingUnderGuardian && mode is not ("initial-withdrawal" or "initial-eof-withdrawal" or "wave-as-grant" or "wave-as-installation"))
                return NativePerformanceDirectoryMover.OpenSingleLinkInput(file);
            guardedOpens++;
            if (mode is "initial-withdrawal" or "leased-withdrawal") WithdrawAuthorization();
            return new ObservedReference(file, () =>
            {
                guardedReads++;
                if (mode == "cancel-wav") safety.Cancel();
                if (mode == "leased-partial-withdrawal") WithdrawAuthorization();
            }, maximumRead: mode == "leased-partial-withdrawal" ? 32 : int.MaxValue, observeAfterRead: true,
                closed: () => { if (verifyingUnderGuardian) leasedFileClosed.TrySetResult(); },
                eof: () =>
                {
                    if (mode != "initial-eof-withdrawal") return;
                    initialEof++;
                    WithdrawAuthorization();
                });
        }, reference => reference.Kind == "input" && reference.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            MaximumVerifiedBytes = directCapControl ? reference => reference.Path == installationRef.Path ? originalMetadataLength : null : null,
            VerifyOpenedFile = mode == "metadata-decode-unverifiable-wrapper" || directDescriptorControl || directCapControl ? (file, _) =>
            {
                if (decodeArmed && file == observedMetadataPath) decodeObserverCalls++;
            } : null
        };
        if (mode == "context-default-validator")
        {
            var contextFile = Path.GetFullPath(context.Path, root);
            var opens = 0;
            var openedBeforeRead = true;
            var guarded = verification with { VerifyOpenedFile = (file, descriptor) =>
            {
                if (file != contextFile) return;
                opens++;
                openedBeforeRead &= descriptor.Position == 0;
            } };
            var direct = HostExecutionContext.Load(root, context.Path, guarded, safety.Token);
            var validatedOnLoad = opens > 0;
            var before = opens;
            direct.VerifyContextIdentity(safety.Token);
            var validatedOnRecheck = opens > before;
            before = opens;
            var deferred = direct.WithDeferredReferences(new HostExecutionContext.ReferenceVerification(
                PcmWave.MaximumBytes, File.OpenRead, static _ => false), safety.Token);
            var validatedOnDeferral = opens > before;
            before = opens;
            deferred.VerifyContextIdentity(safety.Token);
            check(openedBeforeRead && validatedOnLoad && validatedOnRecheck && validatedOnDeferral && opens > before,
                "the default context opener invokes the held-descriptor validator before body reads on load and deferred reopens");
            return;
        }
        var usePublicLoader = publicGenerate || mode is "public-loader" or "public-loader-oversized" or "public-service" or "public-service-hardlink";
        var host = usePublicLoader ? HostExecutionContext.Load(root, context.Path)
            : HostExecutionContext.Load(root, context.Path, verification, safety.Token);
        var workspace = new Workspace(root, host);
        var inventoryObservedAfterWav = false;
        var speech = new Audio2FaceSpeech(workspace, host)
        {
            AuthorityTime = stageControl ? clockControl : TimeProvider.System,
            ObserveLeasedInventoryEntry = inventoryWithdrawal || inventoryModelChange ? entry =>
            {
                if (entry != installation.Model.Path) return;
                inventoryObservedAfterWav = stageEof.SequenceEqual([1, 1]);
                if (inventoryWithdrawal) WithdrawAuthorization();
                else
                {
                    var descriptor = Path.GetFullPath(installation.Model.Path, root);
                    var bytes = File.ReadAllBytes(descriptor);
                    var offset = bytes.AsSpan().IndexOf("fixture.bin"u8);
                    if (offset < 0) throw new InvalidOperationException("The test model needs a known resource path.");
                    bytes[offset] = (byte)'F';
                    File.WriteAllBytes(descriptor, bytes);
                }
            } : null
        };
        Audio2FaceSpeech.PreparedSpeech Prepare(string attempt)
        {
            var directory = workspace.ResolveWrite(attempt);
            Audio2FaceSpeech.CreateAttemptDirectory(directory);
            var relative = attempt + "/audio.pcm";
            var pcm = Audio2FaceSpeech.WriteOwnedPcm(workspace.ResolveWrite(relative), relative, Rate, [.5f, -.25f]);
            return new(new HostNativeProcess(host, new NativeProcess()), inventory, directory, pcm, 2, null);
        }

        // Even a successful worker must never trigger a read of this registered
        // but unselected third-party input during any guardian freshness check.
        if (!dependencyControl)
            using (var file = File.OpenWrite(unrelatedPath)) file.SetLength(PcmWave.MaximumBytes + 1);
        if (mode is "public-service" or "public-service-hardlink")
        {
            var hardlink = mode == "public-service-hardlink";
            if (hardlink) CreateHardLink(sourcePath, Path.Combine(root, "inputs", "linked.wav"));
            var reachesAdapter = false;
            var fixture = new SourceGuardFixture((_, _, _) =>
            {
                reachesAdapter = true;
                throw new InvalidOperationException("Synthetic speech admission reached the adapter.");
            });
            var service = new PerformanceService(workspace, host, new string('a', 64), null!, fixture);
            var refusesHardlink = false;
            try { await service.Execute("speech", request.Path, safety.Token); }
            catch (InvalidOperationException error) when (error.Message == "Synthetic speech admission reached the adapter.") { }
            catch (IOException error) when (error.Message.Contains("single-link physical", StringComparison.Ordinal))
            { refusesHardlink = true; }
            check(hardlink ? refusesHardlink && !reachesAdapter : reachesAdapter,
                hardlink ? "the ordinary public speech loader rejects a multiply linked WAV before calling the provider"
                    : "the public speech service defers an oversized unselected WAV through application freshness");
            return;
        }
        if (mode is "initial-withdrawal" or "initial-eof-withdrawal" or "wave-as-grant" or "wave-as-installation")
        {
            var launches = 0;
            var fixture = new SourceGuardFixture((_, _, _) =>
            {
                launches++;
                throw new InvalidOperationException("Rejected input reached the speech adapter.");
            });
            var service = new PerformanceService(workspace, host, new string('a', 64), null!, fixture);
            var reason = mode is "initial-withdrawal" or "initial-eof-withdrawal" ? "Host reference hash changed" : "private WAV cannot be used";
            var rejected = false;
            try { await service.Execute("speech", request.Path, safety.Token); }
            catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { rejected = true; }
            if (mode == "initial-eof-withdrawal")
            {
                check(rejected && launches == 0 && guardedOpens == 1 && guardedReads > 0 && initialEof == 1
                    && genericReadsAfterWaveEof == 0 && !Directory.Exists(Path.Combine(root, State, "gpu-guardian")),
                    "speech rechecks withdrawn rights immediately after actual WAV EOF before generic freshness or adapter launch");
                return;
            }
            check(rejected && launches == 0 && guardedReads == 0 && guardedOpens == (mode == "initial-withdrawal" ? 1 : 0),
                "Offline admission rejects revoked authority after physical open and WAV metadata aliases before reading: " + mode);
            return;
        }
        if (mode is "oversized-wav" or "cancel-wav" or "leased-withdrawal" or "leased-partial-withdrawal")
        {
            string? attemptDirectory = null;
            var fixture = new SourceGuardFixture(async (input, reserve, token) =>
            {
                var prepared = Prepare(input.Attempt);
                attemptDirectory = prepared.Directory;
                // Application already authenticated the initial WAV. Replace its
                // size before the child process performs its first context load.
                if (mode == "oversized-wav")
                    using (var file = File.OpenWrite(sourcePath)) file.SetLength(PcmWave.MaximumBytes + 1);
                await speech.LaunchOwned(input, prepared, input.Attempt + "/result.bin", incremental: false, reserve, token,
                    verifyAuthority: leasedToken =>
                {
                    verifyingUnderGuardian = true;
                    input.RevalidateAuthority(workspace, leasedToken);
                });
                throw new InvalidOperationException("A rejected WAV must never reach the worker.");
            });
            var service = new PerformanceService(workspace, host, new string('a', 64), null!, fixture);
            var rejected = false;
            try { await service.Execute("speech", request.Path, safety.Token); }
            catch (InvalidOperationException error) when (mode == "oversized-wav"
                && error.Message.Contains("size is outside its verified byte bounds", StringComparison.Ordinal)) { rejected = true; }
            catch (InvalidOperationException error) when ((mode is "leased-withdrawal" or "leased-partial-withdrawal")
                && error.Message.Contains("Host reference hash changed", StringComparison.Ordinal)) { rejected = true; }
            catch (OperationCanceledException) when (mode == "cancel-wav" && safety.IsCancellationRequested) { rejected = true; }
            await leasedFileClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var (closed, job) = ReadGuardian(root);
            check(rejected && guardedOpens == 1 && guardedReads == (mode is "cancel-wav" or "leased-partial-withdrawal" ? 1 : 0)
                && closed.Id == job.Id && closed.Status == "failed" && closed.NativeRetired
                && job.Process.ParentVerifiedWave == new GpuInputIdentity(source.Path, source.Sha256)
                && job.Process.Inputs!.All(file => file.Path != source.Path && file.Path != unrelated.Path),
                "The real guardian delegates the exact WAV to one bounded leased physical check: " + mode);
            check(attemptDirectory is not null && !File.Exists(Path.Combine(attemptDirectory, Observation))
                && !File.Exists(Path.Combine(attemptDirectory, "worker.log"))
                && !Directory.Exists(workspace.Resolve("media/model-to-performance/audio2face/" + source.Sha256)),
                "A leased WAV rejection launches no worker and writes no attempt allowance or claim: " + mode);
            return;
        }

        const string attempt = State + "/attempt", result = attempt + "/result.bin";
        var input = new SpeechNativeInput(attempt, installation, installationRef, terms, source, authorization, map, mapping,
            clock, new Tick(0), new Tick(2), 1) { Conditioning = conditioning };
        if (mode == "public-speech-reservation" || mode.StartsWith(reservationPrefix, StringComparison.Ordinal))
        {
            var mutate = mode == "public-speech-reservation-mutated";
            var claims = workspace.Resolve("media/model-to-performance/audio2face/" + source.Sha256);
            string? attemptRoot = null;
            FileIdentity? originalClaim = null;
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(safety.Token);
            var enteredWorker = false;
            var reservationWorker = new SourceGuardFixture(async (speechInput, reserve, token) =>
            {
                enteredWorker = true;
                if (receiptScenario == "canceled") requestCancellation.Cancel();
                await reserve(receiptScenario == "canceled" ? CancellationToken.None : token);
                attemptRoot = workspace.ResolveWrite(speechInput.Attempt);
                receiptAttempt = attemptRoot;
                Directory.CreateDirectory(attemptRoot);
                var claim = Directory.GetFiles(claims, "claim-*.json").Single();
                originalClaim = Identity(Path.GetRelativePath(root, claim).Replace('\\', '/'));
                var callbacks = Json(speechInput.Attempt + "/fixture-worker-result.json", new { first = 0, end = 2 });
                if (mutate) File.AppendAllText(claim, "\n");
                return new Audio2FaceProjection(new Track("bubo-face-track/v1", "speech", clock,
                    [new("jaw", 0, [new(new Tick(0), .5)])]), 1, new FrameRate(60, 1), Rate, 0, 2, [])
                    { Callbacks = callbacks };
            });
            var service = new PerformanceService(workspace, host, new string('a', 64), null!, reservationWorker);
            if (receiptScenario == "canceled")
            {
                var canceled = false;
                try { _ = await service.Execute("speech", request.Path, requestCancellation.Token); }
                catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested) { canceled = true; }
                check(canceled && enteredWorker && !Directory.Exists(claims) && attemptRoot is null,
                    "a worker's independent cancellation token cannot charge a canceled speech execution");
            }
            else if (mutate)
            {
                var refused = false;
                try { _ = await service.Execute("speech", request.Path, safety.Token); }
                catch (InvalidOperationException error) when (originalClaim is not null
                    && error.Message.Contains("Performance reference digest changed: " + originalClaim.Path, StringComparison.Ordinal))
                { refused = true; }
                check(refused && originalClaim is not null && attemptRoot is not null
                    && Directory.GetFiles(claims, "claim-*.json").Length == 1
                    && Identity(originalClaim.Path).Sha256 != originalClaim.Sha256
                    && File.Exists(Path.Combine(attemptRoot, "fixture-worker-result.json"))
                    && !File.Exists(Path.Combine(attemptRoot, "speech-track.json"))
                    && !File.Exists(Path.Combine(attemptRoot, "receipt.json")),
                    "speech refuses a changed post-reservation claim after worker completion and preserves the charged attempt");
            }
            else if (receiptScenario is ProviderReceiptFixture.Incomplete or ProviderReceiptFixture.UnavailableClaim
                or ProviderReceiptFixture.ClaimChangesOnReceiptRead)
            {
                var refused = false;
                var changedClaim = receiptScenario == ProviderReceiptFixture.ClaimChangesOnReceiptRead;
                try { _ = await service.Execute("speech", request.Path, safety.Token); }
                catch (InvalidOperationException error) when (receiptScenario == ProviderReceiptFixture.Incomplete
                    && error.Message.Contains("Performance input byte budget exceeded", StringComparison.Ordinal)) { refused = true; }
                catch (InvalidOperationException error) when (changedClaim && originalClaim is not null
                    && error.Message.Contains("Performance reference digest changed: " + originalClaim.Path, StringComparison.Ordinal)) { refused = true; }
                catch (IOException error) when (receiptScenario == ProviderReceiptFixture.UnavailableClaim
                    && error.Message == ProviderReceiptFixture.ClaimFailure) { refused = true; }
                check(refused && originalClaim is not null && attemptRoot is not null && receiptFixture.PendingReads == 1
                    && receiptFixture.PublishedClaimReads == (changedClaim ? 2 : receiptScenario == ProviderReceiptFixture.UnavailableClaim ? 1 : 0)
                    && Directory.GetFiles(claims, "claim-*.json").Length == 1 && (Identity(originalClaim.Path) != originalClaim) == changedClaim
                    && File.Exists(Path.Combine(attemptRoot, "receipt.pending.json"))
                    && !File.Exists(Path.Combine(attemptRoot, "receipt.json")),
                    "speech refuses an incomplete receipt or unavailable published reservation and retains the exact charged attempt: " + receiptScenario);
            }
            else
            {
                var output = await service.Execute("speech", request.Path, safety.Token);
                using var payload = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(output.Data, Workspace.Json));
                var evidence = payload.RootElement.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
                using var receipt = JsonDocument.Parse(File.ReadAllBytes(workspace.Resolve(evidence.Path)));
                var retained = receipt.RootElement.GetProperty("claim").Deserialize<FileIdentity>(Workspace.Json);
                check(originalClaim is not null && originalClaim == retained && Identity(originalClaim.Path) == retained
                    && Identity(evidence.Path) == evidence && payload.RootElement.EnumerateObject().Count() == 5
                    && receiptFixture.PendingReads == 1 && receiptFixture.PublishedReads == 1 && receiptFixture.PublishedClaimReads == 2,
                    "speech binds the original reservation inside the exact receipt and keeps the five-field host result");
            }
            return;
        }
        if (directDescriptorControl || directCapControl)
        {
            decodeArmed = true;
            var service = new PerformanceService(workspace, host, new string('a', 64), null!, null!);
            var rejected = false;
            try { await service.Execute("speech", request.Path, safety.Token); }
            catch (IOException error) when (directDescriptorControl && error.Message.Contains("aliases a private WAV", StringComparison.Ordinal))
            { rejected = true; }
            catch (InvalidOperationException error) when (directCapControl && error.Message.Contains("Performance input byte budget exceeded", StringComparison.Ordinal))
            { rejected = true; }
            check(rejected && decodeOpens == 2 && decodeObserverCalls == 2 && decodeHashReads > 0 && decodeAliasReads == 0
                && armedWaveOpens == 0
                && new FileInfo(observedMetadataPath).Length == originalMetadataLength + (directCapControl ? 1 : 0)
                && !Directory.Exists(workspace.Resolve("media/model-to-performance/audio2face/" + source.Sha256)),
                "direct public speech guards the second metadata descriptor while preserving the observer and original hash pass: " + mode);
            return;
        }
        if (independentControl)
        {
            independentReads = 0;
            var scope = PerformanceAudioContext.EnsureWaveCustody(host, safety.Token);
            check(scope.HashReference(independent.Path, "input", safety.Token) == source.Sha256 && independentReads > 0
                && !Directory.Exists(workspace.Resolve(attempt)),
                "the registered independent single-link file remains readable despite its exact WAV bytes");
            return;
        }
        if (decodeControl)
        {
            var scope = PerformanceAudioContext.EnsureWaveCustody(host, safety.Token, metadata:
                PerformanceAudioContext.SpeechMetadataBounds(installationRef, map, authorization, terms));
            decodeArmed = true;
            var expectedDescriptorError = mode switch
            {
                "metadata-decode-unverifiable-wrapper" => "requires a held physical file descriptor",
                "metadata-decode-foreign-regular" => "differs from the selected physical file",
                _ => "aliases a private WAV",
            };
            var rejected = false;
            try { _ = input.BindRegisteredSelection(new Workspace(root, scope), safety.Token); }
            catch (IOException error) when (error.Message.Contains(expectedDescriptorError, StringComparison.Ordinal))
            { rejected = true; }
            var unchanged = mode == "metadata-decode-alias" || Workspace.Hash(workspace.Resolve(installationRef.Path)) == installationRef.Sha256;
            if (mode == "metadata-decode-single-link-wav")
                using (NativePerformanceDirectoryMover.OpenSingleLinkInput(sourcePath)) { }
            check(rejected && decodeOpens == 2 && decodeHashReads > 0 && decodeAliasReads == 0 && unchanged
                && (mode != "metadata-decode-unverifiable-wrapper" || decodeObserverCalls == 2)
                && !Directory.Exists(workspace.Resolve(attempt)),
                "native speech decoding checks the actual held metadata handle before any body read: " + mode);
            return;
        }
        if (dependencyControl)
        {
            var alias = mode == "guardian-dependency-alias";
            var prepared = Prepare(attempt);
            var separate = Path.Combine(root, "inputs", "independent-audio.bin");
            File.Copy(unrelatedPath, separate);
            var originalDigest = Workspace.Hash(dependencyPath);
            check(Workspace.Hash(unrelatedPath) == originalDigest && Workspace.Hash(separate) == originalDigest,
                "the real guardian fixture holds distinct equal-byte source and dependency identities before reservation");
            var dependencyReservations = 0;
            var rejected = false;
            try
            {
                await speech.LaunchOwned(input, prepared, result, incremental: false, _ =>
                {
                    dependencyReservations++;
                    File.Delete(dependencyPath);
                    CreateHardLink(alias ? unrelatedPath : separate, dependencyPath);
                    return Task.CompletedTask;
                }, safety.Token);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("aliases a private WAV", StringComparison.Ordinal))
            { rejected = true; }
            var (closed, job) = ReadGuardian(root);
            check(dependencyReservations == 1 && rejected == alias && closed.NativeRetired
                && closed.Status == (alias ? "failed" : "succeeded")
                && job.Process.Inputs!.Any(file => file.Path == ToolRoot + "/ordinary-dependency.bin" && file.Sha256 == originalDigest)
                && File.Exists(workspace.Resolve(attempt + "/" + Observation)) != alias
                && File.Exists(workspace.Resolve(result)) != alias,
                "actual guardian verifies ordinary dependencies after lease before native launch: " + mode);
            return;
        }
        if (mode == "child-final-admission-expiry")
        {
            var reserved = 0;
            var rejected = false;
            var prior = Environment.GetEnvironmentVariable(DeadlineFixture);
            Environment.SetEnvironmentVariable(DeadlineFixture, "1");
            try
            {
                await speech.LaunchOwned(input, Prepare(attempt) with { Deadline = expiry }, result, incremental: false,
                    _ => { reserved++; return Task.CompletedTask; }, safety.Token);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("GPU launch authority expired", StringComparison.Ordinal))
            { rejected = true; }
            finally { Environment.SetEnvironmentVariable(DeadlineFixture, prior); }
            var (closed, job) = ReadGuardian(root);
            var marker = Path.Combine(root, State, FinalAdmissionMarker);
            check(rejected && reserved == 1 && File.Exists(marker) && File.ReadAllText(marker) == "5"
                && job.Process.AuthorityExpiresAt == expiry && closed is { NativeRetired: true, Status: "failed" }
                && !File.Exists(workspace.Resolve(attempt + "/worker.log"))
                && !File.Exists(workspace.Resolve(attempt + "/" + Observation)),
                "the actual guardian checks the absolute deadline following final host admission before invoking a worker");
            return;
        }
        if (metadataGrowth.Item1 is { } grownMetadata)
        {
            var observeLiveRig = mode == "guardian-meta-live-rig";
            if (observeLiveRig) input = input with { LiveAdmission = liveAdmission };
            var admittedRig = input.LiveAdmission is { } admission
                ? PerformanceAudioContext.ReadSpeechAdmissionRig(host, input, admission, safety.Token) : null;
            var scope = PerformanceAudioContext.EnsureWaveCustody(host, safety.Token, metadata:
                PerformanceAudioContext.SpeechMetadataBounds(installationRef, map, authorization, terms, input.LiveAdmission,
                    input.DispatchMetadata, admittedRig));
            var prepared = Prepare(attempt) with
            { Scope = scope, Runner = new HostNativeProcess(scope, new NativeProcess()) };
            var rigPath = Path.Combine(root, LiveRigFile);
            var originalRigLength = observeLiveRig ? new FileInfo(rigPath).Length : 0;
            var reserved = 0;
            bool rejected = false;
            observeMetadataGrowth = !observeLiveRig;
            var previousRigProbe = Environment.GetEnvironmentVariable(RigLimitFixture);
            var guardError = observeLiveRig ? "GPU batch failed" : "GPU guardian refused ownership";
            try
            {
                if (observeLiveRig) Environment.SetEnvironmentVariable(RigLimitFixture, "1");
                await speech.LaunchOwned(input, prepared, result, incremental: false,
                    token =>
                    {
                        token.ThrowIfCancellationRequested();
                        reserved++;
                        if (observeLiveRig)
                        {
                            // The real guardian has verified the registered rig under its lease.
                            // Change its size before the child's final pre-start verification.
                            using var grown = new FileStream(rigPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                            grown.SetLength(metadataGrowth.Item2 + 1L);
                        }
                        return Task.CompletedTask;
                    }, safety.Token);
            }
            catch (InvalidOperationException error) when
                (error.Message.Contains(guardError + ": Host reference size is outside its verified byte bounds", StringComparison.Ordinal))
            { rejected = true; }
            finally
            {
                if (observeLiveRig) Environment.SetEnvironmentVariable(RigLimitFixture, previousRigProbe);
            }
            var (closed, job) = ReadGuardian(root);
            check(rejected && (observeLiveRig ? reserved == 1 : reserved == 0 && metadataEof == 3)
                && closed.NativeRetired && closed.Status == "failed"
                && job.Process.ReferenceLimits!.Any(bound => bound.Path == grownMetadata.Path && bound.Sha256 == grownMetadata.Sha256
                    && bound.MaximumBytes == metadataGrowth.Item2) && !File.Exists(workspace.Resolve(attempt + "/worker.log"))
                && !File.Exists(workspace.Resolve(attempt + "/" + Observation)),
                "the real guardian enforces the parent's exact retained size ceiling: " + mode);
            if (observeLiveRig)
            {
                var marker = Path.Combine(root, State, RigReadMarker);
                var observations = File.ReadAllLines(marker);
                var grownOpen = "opened:" + (metadataGrowth.Item2 + 1L);
                check(admittedRig == liveRig && new FileInfo(rigPath).Length == metadataGrowth.Item2 + 1L
                    && observations is [var first, "read", "eof", .., var last] && first == "opened:" + originalRigLength
                    && last == grownOpen && observations.Count(item => item == grownOpen) == 1,
                    "the guardian reads the admitted rig then rejects its oversized descriptor before any body or EOF read");
            }
            return;
        }
        if (nativePublic)
        {
            var nativeReservations = 0;
            async Task Reserve(CancellationToken token)
            {
                nativeReservations++;
                if (reservationExpiry)
                {
                    await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    clockControl.UtcNow = expiry;
                }
            }
            void CheckSupplementalAuthority()
            {
                if (nativeLive)
                    host.VerifyBoundedReference(liveAdmission.Path, "rights", liveAdmission.Sha256, 65_536, safety.Token);
            }
            var expectedRejection = mode switch
            {
                "native-wrong-installation" => "installation differs from its exact registered descriptor",
                "native-wrong-map" => "mapping differs from its exact registered descriptor",
                "native-expired-grant" or "native-expired-terms" => "authority or installation terms expired",
                _ when prepareExpiry || reservationExpiry => "authority or installation terms expired",
                _ when prepareWithdrawal || leaseEof || inventoryWithdrawal => "Host reference hash changed",
                _ when inventoryModelChange => "Regression model descriptor changed",
                _ when openRefusal => "registered WAV opener refused",
                _ => "exact WAV size",
            };
            if (mode == "native-wrong-installation")
                input = input with { Installation = installation with { SamplingRate = 24_000 } };
            if (mode == "native-wrong-map")
                input = input with { Mapping = mapping with { Bindings = [mapping.Bindings[0] with { Gain = .25 }] } };
            if (nativeLive) input = input with { LiveAdmission = liveAdmission, LaunchDeadline = liveDeadline };
            var rejected = false;
            try
            {
                if (nativeLive)
                    await speech.StartLive(input, CheckSupplementalAuthority, Reserve, safety.Token).Completion;
                else if (stageControl || mode is "native-wrong-installation" or "native-wrong-map")
                    await speech.Generate(input, Reserve, safety.Token);
                else
                    await speech.Generate(input, () => { }, Reserve, safety.Token);
            }
            catch (InvalidOperationException error) when (error.Message.Contains(expectedRejection, StringComparison.Ordinal))
            { rejected = true; }
            if (stageControl)
            {
                var leased = leaseEof || reservationExpiry || inventoryWithdrawal || inventoryModelChange;
                var actual = leased ? ReadGuardian(root) : default;
                var retired = !leased || actual.Outcome is { NativeRetired: true, Status: "failed" };
                check(rejected && retired && (!(inventoryWithdrawal || inventoryModelChange) || inventoryObservedAfterWav)
                    && nativeReservations == (reservationExpiry ? 1 : 0)
                    && nativeOpens == (leased ? 2 : 1) && (leased ? stageEof.SequenceEqual([1, 1])
                        : stageReads[0] == 1 && stageEof[0] == 0)
                    && !File.Exists(workspace.Resolve(attempt + "/worker.log"))
                    && !File.Exists(workspace.Resolve(attempt + "/" + Observation)),
                    "production speech stops protected reads or launch when authority changes at its actual boundary: " + mode);
                if (leased)
                    check(actual.Job!.Process.AuthorityExpiresAt == expectedDeadline,
                        "the original public native entry binds the earliest distinct protected deadline in the actual guardian job: " + mode);
                return;
            }
            check(rejected && nativeReservations == 0 && nativeOpens == (openRefusal || growthCap ? 1 : 0)
                && !Directory.Exists(workspace.Resolve(attempt)) && !Directory.Exists(Path.Combine(root, State, "gpu-guardian"))
                && (!growthCap || growing is { LengthChecks: 2, ReadAttempts: 0 }),
                "public speech provider independently enforces exact metadata and the registered preparation opener: " + mode);
            return;
        }
        if (publicGenerate)
        {
            var eligible = 0;
            IPerformanceSpeech original = speech;
            var projection = await original.Generate(input, token =>
            {
                token.ThrowIfCancellationRequested();
                eligible++;
                return Task.CompletedTask;
            }, safety.Token);
            var (closed, job) = ReadGuardian(root);
            check(eligible == 1 && closed.Status == "succeeded" && closed.NativeRetired
                && job.ContextSha256 == host.ContextSha256
                && (diffusion ? job.Process.Arguments is ["--diffusion", "2", "30", "1", _, _, _, "--pcm-sha256", _]
                    : job.Process.Arguments.Length == 3)
                && projection.FrameRate == new FrameRate(diffusion ? 30 : 60, 1)
                && projection.Track.Clock == clock && projection.Track.Channels.Single().Keys[^1].Value == .5
                && projection.Callbacks == Identity(result),
                "the original public loader and Generate run the selected CPU profile through the real guardian: " + mode);
            return;
        }
        var positive = Prepare(attempt);
        Action<CancellationToken>? verifyFixtureAuthority = null;
        if (conditioning is not null)
        {
            // The public application verifies the vendor ONNX digest separately.
            // This model-free process test exercises real staged dependency and guardian custody.
            var verifySpeechAuthority = (input with { Conditioning = null }).BindAuthority(workspace, safety.Token);
            void VerifyFixtureTerms(CancellationToken token)
            {
                verifySpeechAuthority(token);
                var descriptor = SpeechNativeInput.ReadMetadata<Audio2EmotionInstallation>(workspace, host,
                    conditioning.Selection.Installation, "input", 1_048_576, token);
                var consent = SpeechNativeInput.ReadMetadata<Audio2EmotionTerms>(workspace, host,
                    conditioning.Selection.Terms, "rights", 65_536, token);
                if ((descriptor with { Files = conditioning.Installation.Files }) != conditioning.Installation
                    || !descriptor.Files.SequenceEqual(conditioning.Installation.Files) || consent != conditioningTerms
                    || !consent.Authorized || consent.ExpiresAt <= DateTimeOffset.UtcNow)
                    throw new InvalidOperationException("Synthetic conditioning installation or authorization changed.");
            }
            verifyFixtureAuthority = VerifyFixtureTerms;
            var closedConditioning = speech.VerifyConditioning(input, safety.Token, () => VerifyFixtureTerms(safety.Token));
            check(closedConditioning.Length == 6 && closedConditioning.SequenceEqual(conditioning.Installation.Files),
                "the production closure verifier validates all six synthetic conditioning files: " + mode);
            positive = positive with { Closure = [.. positive.Closure, .. closedConditioning], Deadline = expiry };
        }
        var directory = positive.Directory;
        var pcm = positive.Pcm;
        var pcmPath = workspace.Resolve(pcm.Path);
        var reservations = 0;
        var successful = true;
        var changedPlan = mode == "conditioned-plan-changed";
        var oversized = mode is "public-loader-oversized" or "deferred-noop-oversized";
        if (oversized)
            using (var file = File.OpenWrite(sourcePath)) file.SetLength(PcmWave.MaximumBytes + 1);
        try
        {
            await speech.LaunchOwned(input, positive, result, incremental: false, token =>
            {
                if (Workspace.Hash(pcmPath) != pcm.Sha256) throw new InvalidOperationException("The fixture PCM changed before reservation.");
                if (changedPlan)
                    File.WriteAllText(workspace.Resolve(conditioning!.Installation.ToolRoot + "/network.trt"), "synthetic LOCAL plan");
                reservations++;
                return Task.CompletedTask;
            }, safety.Token, verifyAuthority: verifyFixtureAuthority);
        }
        catch (InvalidOperationException) when (mode == "disagreement") { successful = false; }
        catch (InvalidOperationException error) when (oversized
            && error.Message.Contains("size is outside its verified byte bounds", StringComparison.Ordinal)) { successful = false; }
        catch (InvalidOperationException error) when (changedPlan
            && error.Message.Contains("GPU input changed while waiting for ownership", StringComparison.Ordinal)) { successful = false; }

        var (outcome, execution) = ReadGuardian(root);
        if (usePublicLoader)
            check(execution.Root == host.Root && execution.ContextPath == host.ContextPath
                && execution.ContextSha256 == host.ContextSha256
                && execution.Process.ParentVerifiedWave == new GpuInputIdentity(source.Path, source.Sha256)
                && execution.Process.Inputs!.All(file => file.Path != source.Path),
                "the original public loader derives the audio policy for the same protected job and context: " + mode);
        if (oversized)
        {
            check(!successful && reservations == 0 && outcome.Status == "failed" && outcome.NativeRetired
                && !File.Exists(Path.Combine(directory, Observation)) && !File.Exists(Path.Combine(directory, "worker.log")),
                "the real guardian independently refuses an oversized WAV before a caller's reservation or worker: " + mode);
            return;
        }
        if (changedPlan)
        {
            var plan = conditioning!.Installation.Files.Single(file => file.Path.EndsWith("/network.trt", StringComparison.Ordinal));
            check(!successful && reservations == 1 && outcome.Status == "failed" && outcome.NativeRetired
                && execution.Process.Inputs!.Contains(new GpuInputIdentity(plan.Path, plan.Sha256))
                && Identity(plan.Path) != plan && !File.Exists(Path.Combine(directory, Observation))
                && !File.Exists(Path.Combine(directory, "worker.log")) && !File.Exists(workspace.Resolve(result)),
                "the real guardian rejects an ordinary local TensorRT plan edit after scoped verification and before starting a worker");
            return;
        }
        var observed = JsonSerializer.Deserialize<Observed>(File.ReadAllBytes(Path.Combine(directory, Observation)), Workspace.Json)!;
        var resultPath = workspace.ResolveWrite(result);
        string[] expected = [workspace.Resolve(model.Path), pcmPath, resultPath];
        if (diffusion) expected = ["--diffusion", "2", "30", "1", .. expected, "--pcm-sha256", pcm.Sha256];
        if (conditioning is not null)
        {
            if (!diffusion) expected = [.. expected, "--pcm-sha256", pcm.Sha256];
            expected = [.. expected, "--internal-audio2emotion-v2.2", workspace.Resolve(conditioning.Installation.Model.Path)];
            FileIdentity[] closed = [.. conditioning.Installation.Files, conditioning.Selection.Installation, conditioning.Selection.Terms];
            check(closed.All(identity => execution.Process.Inputs!.Any(item => item.Path == identity.Path && item.Sha256 == identity.Sha256)),
                "the real offline guardian binds every selected conditioning dependency and its installation and terms: " + mode);
        }
        check(reservations == 1 && observed.Arguments.SequenceEqual(expected) && execution.Process.Arguments.SequenceEqual(expected)
            && execution.Process.Environment?[DigestVariable] == pcm.Sha256 && observed.AdmittedSha256 == pcm.Sha256
            && observed.InitialSha256 == pcm.Sha256 && execution.Process.Inputs!.Any(item => item.Path == pcm.Path && item.Sha256 == pcm.Sha256)
            && execution.Process.ParentVerifiedWave == new GpuInputIdentity(source.Path, source.Sha256),
            "The real offline guardian delivers the selected paths and exact prepared PCM digest to the CPU worker: " + mode);
        check(outcome.NativeRetired && successful == (mode != "disagreement")
            && outcome.Status == (successful ? "succeeded" : "failed") && File.Exists(resultPath) == successful
            && (observed.ConsumedSha256 == pcm.Sha256) == (successful && mode != "legacy"),
            "The real offline guardian retires the exact, changed or legacy CPU worker with the expected outcome: " + mode);
        if (diffusion || conditioned)
        {
            using var packet = File.OpenRead(resultPath);
            var projection = Audio2FaceSpeech.DecodeOwnedCallbacks(packet, result, clock, Rate, 2, mapping, safety.Token, installation.Cadence);
            check(projection.Track.Clock == clock && projection.Callbacks == Identity(result)
                && projection.FrameRate == new FrameRate(diffusion ? 30 : 60, 1) && projection.Track.Channels.Single().Keys[^1].Value == .5,
                "the ordinary guardian's CPU callback bytes retain the assigned profile cadence and canonical track: " + mode);
        }
        if (mode == "disagreement")
            check(File.ReadAllText(Path.Combine(directory, "worker.log")).Contains("PCM differs from the admitted packet digest", StringComparison.Ordinal),
                "A PCM disagreement after actual guardian verification is refused by the worker");
        if (mode == "public-loader")
        {
            File.AppendAllText(workspace.Resolve(host.ContextPath), " ");
            var rejected = false;
            try
            {
                await speech.LaunchOwned(input, positive, result, incremental: false, _ => Task.CompletedTask, safety.Token);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("Host context hash changed", StringComparison.Ordinal))
            {
                rejected = true;
            }
            check(rejected && Directory.GetDirectories(Path.Combine(root, State, "gpu-guardian")).Length == 1,
                "the original loader refuses a changed context snapshot before a second guardian starts");
        }
    }

    static async Task VerifyCooperativeLive(string root, FileIdentity context, FileIdentity worker, FileIdentity source,
        string endpoint, BufferedPerformanceTicket ticket, FileIdentity open, FileIdentity request, Action<bool, string> check)
    {
        var host = HostExecutionContext.Load(root, context.Path);
        var workspace = new Workspace(root, host);
        var service = new PerformanceService(workspace, host, new string('a', 64), null!, new Audio2FaceSpeech(workspace, host));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        var serving = service.Execute("stream", request.Path, token);

        async Task<JsonElement> Send(string operation, FileIdentity? exactOpen = null, BufferedPerformanceTicket? active = null,
            long? sequence = null, Tick? position = null, int? frames = null)
        {
            var bytes = PerformanceJson.Encode(new { schemaVersion = "bubo-buffered-live-command/v1", operation,
                request = exactOpen, ticket = exactOpen is null ? active ?? ticket : null, sequence, position, frames }, indented: false);
            await pipe.WriteAsync(bytes, token);
            await pipe.WriteAsync("\n"u8.ToArray(), token);
            var line = await reader.ReadLineAsync(token);
            if (line is null)
            {
                await serving.WaitAsync(token);
                throw new EndOfStreamException("The cooperative CPU fixture did not answer " + operation + ".");
            }
            using var reply = JsonDocument.Parse(line);
            return reply.RootElement.Clone();
        }

        static bool Status(JsonElement reply, string expected) => reply.GetProperty("status").GetString() == expected;
        static FileIdentity Identity(string rootPath, string path) =>
            new(Path.GetRelativePath(rootPath, path).Replace('\\', '/'), Workspace.Hash(path));

        try
        {
            if (serving.IsCompleted) await serving;
            await pipe.ConnectAsync(token);
            check(Status(await Send("open", exactOpen: open), "accepted"), "the real live pipe opens the exact registered CPU request");
            check(Status(await Send("push-audio", sequence: 0, position: new Tick(0), frames: 512), "accepted"),
                "the real live pipe admits an incomplete range of the exact registered CPU take");
            var attempts = workspace.Resolve("state/audio2face/attempts");
            string? marker = null;
            while (marker is null)
            {
                if (Directory.Exists(attempts))
                    marker = Directory.GetFiles(attempts, "cooperative-worker-pid.bin", SearchOption.AllDirectories).SingleOrDefault();
                if (marker is not null) break;
                if (serving.IsCompleted)
                {
                    await serving;
                    throw new InvalidOperationException("The live CPU worker did not reach its stop checkpoint.");
                }
                await Task.Delay(10, token);
            }
            int pid;
            using (var binary = new BinaryReader(File.OpenRead(marker))) pid = binary.ReadInt32();
            using var child = Process.GetProcessById(pid);
            _ = child.Handle; // Keep the exact Windows process open for its actual exit code.
            var directory = Path.GetDirectoryName(marker)!;
            var attempt = Path.GetRelativePath(root, directory).Replace('\\', '/');
            var claimPath = Directory.GetFiles(workspace.Resolve("media/model-to-performance/audio2face/" + source.Sha256),
                "claim-*.json").Single();
            var claim = Identity(root, claimPath);
            using var claimDocument = JsonDocument.Parse(File.ReadAllBytes(claimPath));

            int handed;
            do
            {
                var audio = await Send("read-audio", frames: 512);
                handed = audio.GetProperty("data").GetProperty("frames").GetInt32();
                if (handed == 0) await Task.Delay(10, token);
            } while (handed == 0);
            var pose = (await Send("present", position: new Tick(267))).GetProperty("data");
            check(handed == 512 && pose.GetProperty("pose").GetString() == "Applied"
                && pose.GetProperty("values")[0].GetSingle() == .5f,
                "the staged CPU worker's actual partial packet reaches the protected audio and facial ports");
            check(Status(await Send("cancel", active: ticket with { Generation = 2 }), "stale") && !child.HasExited,
                "a foreign ticket does not retire the active managed worker");
            check(Status(await Send("cancel"), "accepted"), "the exact charged live ticket accepts cooperative stop");

            var execution = await serving.WaitAsync(token);
            await child.WaitForExitAsync(token);
            var result = JsonSerializer.SerializeToElement(execution.Data, Workspace.Json);
            var evidence = result.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(workspace.Resolve(evidence.Path)));
            var body = receipt.RootElement;
            var (retired, job) = ReadGuardian(root);
            var stop = body.GetProperty("nativeStop");
            check(result.GetProperty("terminal").GetString() == "canceled" && !result.GetProperty("qualified").GetBoolean()
                && Identity(root, workspace.Resolve(evidence.Path)) == evidence
                && body.GetProperty("terminal").GetString() == "canceled"
                && body.GetProperty("ticket").Deserialize<BufferedPerformanceTicket>(Workspace.Json) == ticket
                && body.GetProperty("progress").Deserialize<BufferedPerformanceProgress>(Workspace.Json)
                    == new BufferedPerformanceProgress(new Tick(512), new Tick(512), new Tick(267))
                && body.GetProperty("workerAttempt").GetString() == attempt
                && body.GetProperty("claim").Deserialize<FileIdentity>(Workspace.Json) == claim
                && Identity(root, claimPath) == claim && claimDocument.RootElement.GetProperty("attempt").GetString() == attempt,
                "the live stop receipt retains the exact charged attempt, ticket and incomplete playback progress");
            check(stop.GetProperty("disposition").GetString() == "cooperative" && stop.GetProperty("guardianJobId").GetString() == job.Id
                && retired.Id == job.Id && retired is { Status: "canceled", NativeRetired: true }
                && job.ClientPid == Environment.ProcessId && job.Process.CooperativeStop && job.Process.Executable == workspace.Resolve(worker.Path)
                && job.Process.ParentVerifiedWave == new GpuInputIdentity(source.Path, source.Sha256)
                && job.Process.WorkingDirectory == directory && job.ContextSha256 == context.Sha256
                && File.ReadAllText(Path.Combine(directory, "worker.log")).Contains("stopped " + job.Id, StringComparison.Ordinal)
                && child.ExitCode == 42 && !File.Exists(Path.Combine(directory, "packets", "complete.bin")),
                "the real guardian records the exact CPU worker acknowledgement, process exit and whole-job retirement without completion");
        }
        finally
        {
            if (!serving.IsCompleted)
            {
                timeout.Cancel();
                try { await serving.WaitAsync(TimeSpan.FromSeconds(20)); } catch (OperationCanceledException) { }
            }
        }
    }

    static (GpuGuardianOutcome Outcome, GpuGuardianJob Job) ReadGuardian(string root)
    {
        var guardian = Directory.GetDirectories(Path.Combine(root, State, "gpu-guardian")).Single();
        var outcome = JsonSerializer.Deserialize<GpuGuardianOutcome>(File.ReadAllBytes(Path.Combine(guardian, "result.json")), Workspace.Json)!;
        var job = JsonSerializer.Deserialize<GpuGuardianJob>(File.ReadAllBytes(Path.Combine(guardian, "job.json")), Workspace.Json)!;
        return (outcome, job);
    }

    static void WriteWave(string path)
    {
        using var file = new BinaryWriter(File.Create(path), Encoding.ASCII);
        file.Write("RIFF"u8);
        file.Write(36 + SampleCount * 2);
        file.Write("WAVEfmt "u8);
        file.Write(16);
        file.Write((short)1);
        file.Write((short)1);
        file.Write(Rate);
        file.Write(Rate * 2);
        file.Write((short)2);
        file.Write((short)16);
        file.Write("data"u8);
        file.Write(SampleCount * 2);
        file.Write((short)16_384);
        file.Write((short)-8_192);
        file.BaseStream.SetLength(44 + SampleCount * 2);
    }

    sealed class SourceGuardFixture(Func<SpeechNativeInput, Func<CancellationToken, Task>, CancellationToken,
        Task<Audio2FaceProjection>> launch) : IPerformanceSpeech
    {
        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input,
            Func<CancellationToken, Task> reserve, CancellationToken cancellation) => launch(input, reserve, cancellation);
    }

    internal static void CreateHardLink(string source, string link)
    {
        var created = OperatingSystem.IsWindows()
            ? CreateHardLinkWindows(link, source, IntPtr.Zero)
            : LinkLinux(source, link) == 0;
        if (!created) throw new IOException("The physical hard-link fixture could not link its owned WAV.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateHardLinkWindows(string link, string target, IntPtr reserved);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    static extern int LinkLinux(string target, string link);

    sealed class AuthorityClock(DateTimeOffset utcNow) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    sealed class ObservedReference(string path, Action? read = null, FileShare share = FileShare.Read,
        Action? closed = null, Action? eof = null, int maximumRead = int.MaxValue, bool observeAfterRead = false)
        : FileStream(path, FileMode.Open, FileAccess.Read, share)
    {
        bool reportedClosure;

        public override int Read(Span<byte> buffer)
        {
            if (!observeAfterRead) read?.Invoke();
            var count = base.Read(buffer[..Math.Min(buffer.Length, maximumRead)]);
            if (observeAfterRead) read?.Invoke();
            return count;
        }

        public override int ReadByte()
        {
            var value = base.ReadByte();
            eof?.Invoke();
            return value;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing || reportedClosure) return;
            reportedClosure = true;
            closed?.Invoke();
        }
    }

    sealed class ObservedWave(Stream physical, Action read, int maximumRead = int.MaxValue, Action? closed = null, Action? eof = null) : Stream
    {
        public override bool CanRead => physical.CanRead;
        public override bool CanSeek => physical.CanSeek;
        public override bool CanWrite => false;
        public override long Length => physical.Length;
        public override long Position { get => physical.Position; set => physical.Position = value; }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => physical.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = physical.Read(buffer[..Math.Min(buffer.Length, maximumRead)]);
            read();
            return count;
        }
        public override int ReadByte()
        {
            var value = physical.ReadByte();
            eof?.Invoke();
            return value;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                physical.Dispose();
                closed?.Invoke();
            }
            base.Dispose(disposing);
        }
    }

    sealed record Observed(string[] Arguments, string? AdmittedSha256, string InitialSha256, string ConsumedSha256);
}
