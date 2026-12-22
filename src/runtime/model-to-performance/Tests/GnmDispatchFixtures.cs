using System.Text.Json;
using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class GnmDispatchFixtures
{
    const string MediaState = ".hephaera/.cache/local-media/shared-state";
    const string ClosurePolicy = "inputs/guardian-closure-policy.json";
    const string ClosureReservation = "reservation-fixture.txt";
    internal const string ReservedClosureTask = "gnm-reserved-closure";
    const string FinalValidationReached = "final-validation-fixture.txt";
    const string FinalValidationRelease = "release-validation-fixture.txt";
    static readonly string Build = new('b', 64);
    static readonly Clock Clock = new(1_000, new Tick(100));
    static readonly GnmBinding[] Bindings = [new("eyes_closed_l", "blink.left", -0.2)];
    static readonly GnmPose Pose = new("WINK_LEFT", "123", [new(new Tick(0), 0), new(new Tick(50), 1), new(new Tick(100), 0)]);

    internal static async Task Run(Action<bool, string> check)
    {
        var parent = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".bubo", "gnm-dispatch-fixtures"));
        var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestWindowsFileStamp(check);
            await TestClosedInstallation(root, check);
            await TestGuardianLaunchClosure(root, check);
            var firstSource = Write(root, "inputs/source.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose));
            var first = new Worker(root);
            var output = await Dispatch(root, "fixture-a", firstSource, first);
            using var payload = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(output.Data, Workspace.Json));
            check(first.Launches == 1 && payload.RootElement.GetProperty("stage").GetString() == "inferred-track"
                && !payload.RootElement.GetProperty("qualified").GetBoolean(), "GNM owned pose transport publishes an explicitly unqualified canonical fixture");
            var receiptRef = payload.RootElement.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, receiptRef.Path)));
            var claimRef = receipt.RootElement.GetProperty("claim").Deserialize<FileIdentity>(Workspace.Json)!;
            var originalClaim = ClaimFiles(root, "gnm-head", firstSource).Single();
            check(payload.RootElement.EnumerateObject().Count() == 5
                && Workspace.Hash(Path.Combine(root, receiptRef.Path)) == receiptRef.Sha256
                && Path.GetRelativePath(root, originalClaim).Replace('\\', '/') == claimRef.Path
                && Workspace.Hash(originalClaim) == claimRef.Sha256,
                "GNM binds the original reservation inside the exact receipt and keeps the five-field host result");
            var differentTask = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-b", firstSource, differentTask), "allowance for this source is exhausted");
            check(differentTask.Launches == 0 && Claims(root, "gnm-head", firstSource) == 1, "GNM source allowance cannot reset across tasks");
            await Reject(() => Dispatch(root, "fixture-b", firstSource, differentTask, mediaState: MediaState + "-alternate"), "canonical shared media ledger");
            check(differentTask.Launches == 0, "GNM cannot select a new ledger root to reset a source allowance");
            var claimSource = Write(root, "inputs/changed-claim.json",
                new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "57" }));
            var changedClaim = new Worker(root, changeClaim: true);
            await Reject(() => Dispatch(root, "fixture-changed-claim", claimSource, changedClaim),
                $"Performance reference digest changed: {MediaState}/model-to-performance/gnm/gnm-head/{claimSource.Sha256}/claim-");
            var changedClaimPath = ClaimFiles(root, "gnm-head", claimSource).Single();
            check(changedClaim.Launches == 1 && changedClaim.Attempt is not null
                && changedClaim.OriginalClaimSha256 is { } claimDigest && claimDigest != Workspace.Hash(changedClaimPath)
                && File.Exists(Path.Combine(root, changedClaim.Attempt, "worker-evidence.json"))
                && !File.Exists(Path.Combine(root, changedClaim.Attempt, "receipt.json")),
                "GNM refuses a changed post-reservation claim after worker completion and preserves the charged attempt");
            await TestReceiptPublication(root, check);

            var alternate = Write(root, "inputs/alternate.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "456" }));
            var noProvider = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-legacy", alternate, noProvider, legacy: true), "No protected GNM worker is configured");
            check(noProvider.Launches == 0 && Claims(root, "gnm-head", alternate) == 0,
                "The original five-argument receiver requires explicit opt-in for GNM and never reserves an attempt");
            var expired = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-c", alternate, expired, expiresAt: DateTimeOffset.UnixEpoch), "Current GNM source authority");
            check(expired.Launches == 0 && Claims(root, "gnm-head", alternate) == 0, "GNM expired source authority fails before consuming an attempt");
            var unknown = Write(root, "inputs/unknown-label.json",
                new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Label = "UNKNOWN" }));
            var unsupported = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-label", unknown, unsupported), "declared label");
            check(unsupported.Launches == 0 && Claims(root, "gnm-head", unknown) == 0,
                "GNM rejects unsupported labels without starting a worker or charging the allowance");
            var largeClock = new Clock(1_000, new Tick(5_000));
            var manyKeys = Write(root, "inputs/too-many-keys.json", new GnmSource("bubo-gnm-source/v1", largeClock, Bindings,
                Pose with { Cue = Enumerable.Range(0, 4_097).Select(tick => new GnmCue(new Tick(tick), .5)).ToArray() }));
            await Reject(() => Dispatch(root, "fixture-cue-limit", manyKeys, unsupported), "ordered bounded cue");
            check(unsupported.Launches == 0 && Claims(root, "gnm-head", manyKeys) == 0,
                "GNM rejects more than the worker's 4096 cue keys without consuming an allowance");
            using var lostCallback = new CancellationTokenSource();
            var beforeStart = new Worker(root, callback: lostCallback);
            await RejectCancellation(() => Dispatch(root, "fixture-callback", alternate, beforeStart));
            check(beforeStart.Launches == 0 && Claims(root, "gnm-head", alternate) == 0,
                "A cancelled GPU admission callback consumes no GNM allowance");
            var badOutput = new Worker(root, wrongClock: true);
            await Reject(() => Dispatch(root, "fixture-c", alternate, badOutput), "track kind, clock or channel count");
            check(badOutput.Launches == 1 && Claims(root, "gnm-head", alternate) == 1 && !File.Exists(Path.Combine(root, badOutput.Attempt!, "receipt.json")),
                "GNM invalid worker output preserves the reserved attempt and emits no accepted receipt");
            foreach (var substitution in new[] { "mapper", "track" })
            {
                var substituted = Write(root, "inputs/substitute-" + substitution + ".json",
                    new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = substitution == "mapper" ? "52" : "53" }));
                var worker = new Worker(root, substitute: substitution, priorTrack: first.Attempt + "/worker-track.json");
                await Reject(() => Dispatch(root, "fixture-producer", substituted, worker), "exact authorized OpenXR producer");
                check(worker.Launches == 1 && Claims(root, "gnm-head", substituted) == 1
                    && !File.Exists(Path.Combine(root, worker.Attempt!, "receipt.json")),
                    "A compatible substituted GNM " + substitution + " cannot receive the authorized producer's success receipt");
            }
            foreach (var change in new[] { (Field: "cue", Seed: "54"), (Field: "model-path", Seed: "55"), (Field: "on-disk", Seed: "56") })
            {
                var originalRequest = Write(root, "inputs/request-" + change.Field + ".json",
                    new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = change.Seed }));
                var worker = new Worker(root, substitute: change.Field);
                await Reject(() => Dispatch(root, "fixture-request-pose", originalRequest, worker),
                    change.Field == "on-disk" ? "reference digest changed" : "complete authorized operation payload and model identities");
                check(worker.Launches == 1 && Claims(root, "gnm-head", originalRequest) == 1
                    && !File.Exists(Path.Combine(root, worker.Attempt!, "receipt.json")),
                    "Changing the GNM pose request's " + change.Field + " under the original producer emits no success receipt");
            }

            var interruption = Write(root, "inputs/interrupted.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "789" }));
            using var cancellation = new CancellationTokenSource();
            var cancelled = new Worker(root, cancel: cancellation);
            try { _ = await Dispatch(root, "fixture-c", interruption, cancelled, cancellation: cancellation.Token); }
            catch (OperationCanceledException) { }
            check(cancellation.IsCancellationRequested && Claims(root, "gnm-head", interruption) == 1
                && !File.Exists(Path.Combine(root, cancelled.Attempt!, "receipt.json")), "GNM cancellation leaves the owned claim and no accepted receipt");

            foreach (var sourceExpires in new[] { true, false })
            {
                var expiring = Write(root, "inputs/expiring-" + sourceExpires + ".json",
                    new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = sourceExpires ? "777" : "888" }));
                var interrupted = new Worker(root, waitForExpiry: true);
                var bound = DateTimeOffset.UtcNow.AddSeconds(2);
                using var testSafetyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                await RejectCancellation(() => Dispatch(root, "fixture-expiry", expiring, interrupted,
                    expiresAt: sourceExpires ? bound : null, termsExpireAt: sourceExpires ? null : bound,
                    cancellation: testSafetyTimeout.Token));
                check(!testSafetyTimeout.IsCancellationRequested && interrupted.Launches == 1 && Claims(root, "gnm-head", expiring) == 1
                    && !File.Exists(Path.Combine(root, interrupted.Attempt!, "receipt.json")),
                    "GNM active worker lifetime ends with the earlier source or terms expiry without a successful receipt");
            }

            var video = Write(root, "inputs/original.mp4", new { fixture = "not a decoded recording" });
            var rgb = Write(root, "inputs/prepared.npy", new { fixture = "RGB" });
            var timing = Write(root, "inputs/timeline.json", new { fixture = "presentation" });
            var capture = new GnmCapture(video, rgb, timing, "performer-a", "cpu", "edge_xxs", 450, true, 80);
            var otherVideo = Write(root, "inputs/capture-eyes.mp4", new { fixture = "another synthetic capture" });
            var eyesRequest = capture with { Original = otherVideo };
            var eyesSource = Write(root, "inputs/eyes-request.json",
                new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Capture: eyesRequest));
            var changedEyes = new Worker(root, substitute: "eyes");
            await Reject(() => Dispatch(root, "fixture-request-capture", eyesSource, changedEyes, eyesRequest),
                "complete authorized operation payload and model identities");
            check(changedEyes.Launches == 1 && Claims(root, "gnm-prediction", otherVideo) == 1
                && !File.Exists(Path.Combine(root, changedEyes.Attempt!, "receipt.json")),
                "Flipping captureEyes under the original GNM producer emits no success receipt");
            var prepared = Write(root, "inputs/capture.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Capture: capture));
            var captured = new Worker(root);
            await Reject(() => Dispatch(root, "fixture-d", prepared, captured, capture, performer: "performer-b"), "selected performer");
            check(captured.Launches == 0, "GNM capture must bind consent to the exact selected performer");
            var returned = await Dispatch(root, "fixture-d", prepared, captured, capture);
            using var capturePayload = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(returned.Data, Workspace.Json));
            var canonical = capturePayload.RootElement.GetProperty("track");
            var captureReference = new FileIdentity(canonical.GetProperty("path").GetString()!, canonical.GetProperty("sha256").GetString()!);
            var captureTrack = PerformanceJson.Load<Track>(new Workspace(root), captureReference).Value;
            using var captureDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, captureReference.Path)));
            var rawKeys = captureDocument.RootElement.GetProperty("channels")[0].GetProperty("keys");
            var keys = captureTrack.Channels[0].Keys;
            check(captureTrack.Channels[0].Neutral == -.2 && keys[0].Value == -.7 && keys[1].Value is null
                    && rawKeys[1].GetProperty("value").ValueKind == JsonValueKind.Null,
                "GNM canonical capture retains signed values and explicit missing keys through production serialization and strict reread");
            var signedRig = new Rig("bubo-face-rig/v1", Build, [new("blink.left", "upper-face",
                new("shapeKeyWeight", "Face", "Blink_L"), -.2, -1, 1)]);
            var recipe = new Recipe("bubo-performance-recipe/v1", "captured", new FileIdentity("inputs/rig.json", Build),
                Clock, new FrameRate(100, 1), [new(captureReference)]);
            var composed = Mixer.Compose(recipe, signedRig, [new(captureTrack, null)]).Channels[0].Keys;
            check(Math.Abs(composed.Single(key => key.Tick.Value == 50).Value + .7) < 1e-12
                && composed.Single(key => key.Tick.Value == 60).Value == -.2,
                "Composition uses the recorded signed value and restores neutral at the explicit missing sample");
            var otherCapture = capture with { Timeline = Write(root, "inputs/another-timeline.json", new { fixture = "edited presentation" }) };
            var reEdit = Write(root, "inputs/re-edit.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Capture: otherCapture));
            await Reject(() => Dispatch(root, "fixture-e", reEdit, new Worker(root), otherCapture), "allowance for this source is exhausted");
            check(Claims(root, "gnm-prediction", video) == 1, "GNM prepared capture edits do not reset the original video's allowance");
            await TestOwnedLifetime(root, check);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static async Task TestOwnedLifetime(string root, Action<bool, string> check)
    {
        var executable = Environment.ProcessPath;
        if (!new NativeProcess().SupportsPrivateMemoryLimit || executable is null
            || Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("NOT RUN: live GNM ownership fixture requires a built apphost and 64-bit Windows owned-job limits. No model runs here.");
            return;
        }

        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var queuedSource = Write(root, "inputs/queued.json",
            new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "323" }));
        var queued = new Worker(root, executable: executable);
        const string queueTask = "fixture-owned-queue";
        using (await GpuLease.Acquire(12, safety.Token))
        {
            var operation = Dispatch(root, queueTask, queuedSource, queued,
                termsExpireAt: DateTimeOffset.UtcNow.AddSeconds(4), cancellation: safety.Token);
            await GnmOwnedProcessFixture.WaitFor(() => GuardianFiles(queueTask, "job.json").Length == 1, operation, safety.Token);
            check(!operation.IsCompleted && queued.Owned?.Marker is { } marker && !File.Exists(marker)
                && Claims(root, "gnm-head", queuedSource) == 0, "The real GPU guardian queues GNM while another owner holds the lease");
            await RejectCancellation(() => operation);
            var result = GuardianResult(queueTask);
            check(!safety.IsCancellationRequested && result.Status == "failed" && result.NativeRetired
                && !File.Exists(queued.Owned!.Marker) && Claims(root, "gnm-head", queuedSource) == 0
                && !File.Exists(Path.Combine(root, queued.Owned.Attempt!, "receipt.json")),
                "Expiry in the real GPU queue retires ownership with zero reservations, no child and no successful GNM receipt");
        }

        var activeSource = Write(root, "inputs/owned-running.json",
            new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "432" }));
        var active = new Worker(root, executable: executable);
        const string activeTask = "fixture-owned-process";
        var running = Dispatch(root, activeTask, activeSource, active,
            expiresAt: DateTimeOffset.UtcNow.AddSeconds(6), cancellation: safety.Token);
        await GnmOwnedProcessFixture.WaitFor(() => active.Owned?.Marker is { } marker && File.Exists(marker), running, safety.Token);
        var identities = JsonSerializer.Deserialize<GnmOwnedProcessFixture.Identity[]>(File.ReadAllBytes(active.Owned!.Marker!))!;
        check(identities.Length == 2 && identities.All(GnmOwnedProcessFixture.Alive)
            && Claims(root, "gnm-head", activeSource) == 1, "The real guardian launches the model-free GNM worker and its child after one reservation");
        await RejectCancellation(() => running);
        var finished = GuardianResult(activeTask);
        using var available = await GpuLease.Acquire(4, safety.Token);
        check(!safety.IsCancellationRequested && finished.Status == "failed" && finished.NativeRetired
            && !identities.Any(GnmOwnedProcessFixture.Alive) && Claims(root, "gnm-head", activeSource) == 1
            && !File.Exists(Path.Combine(root, active.Owned.Attempt!, "receipt.json")),
            "Expiry kills both real processes before reusing GPU ownership and retains exactly one failed GNM claim");

        string[] GuardianFiles(string task, string name)
        {
            var directory = Path.Combine(root, ".hephaera/.cache/tasks", task, "performance-inference/gpu-guardian");
            return Directory.Exists(directory) ? Directory.GetFiles(directory, name, SearchOption.AllDirectories) : [];
        }
        GpuGuardianOutcome GuardianResult(string task) => JsonSerializer.Deserialize<GpuGuardianOutcome>(
            File.ReadAllBytes(GuardianFiles(task, "result.json").Single()), Workspace.Json)!;
    }

    static void TestWindowsFileStamp(Action<bool, string> check)
    {
        var legacy = new NativeFileCustody.WindowsFileInfo { VolumeSerial = 2, IndexLow = 42, SizeLow = 3 };
        var times = new NativeFileCustody.WindowsFileTimes { Changed = 7, Written = 6 };
        var id = new NativeFileCustody.WindowsFileId { VolumeSerial = 0x300000002, IndexLow = 42, IndexHigh = 8 };
        var actual = NativeFileCustody.WindowsFileStamp(legacy, times, id);
        id.IndexHigh++;
        var otherFile = NativeFileCustody.WindowsFileStamp(legacy, times, id);
        id.VolumeSerial = 0x400000002;
        var otherVolume = NativeFileCustody.WindowsFileStamp(legacy, times, id);
        check(actual.PhysicalId == (0x300000002UL, 42UL, 8UL) && actual.Size == 3 && actual.Changed == 7 && actual.Written == 6
            && actual != otherFile && otherFile != otherVolume,
            "Windows tool stamps distinguish full 128-bit file IDs and full 64-bit volume serials with identical legacy IDs");
        foreach (var unavailable in new NativeFileCustody.WindowsFileId?[] { null, default(NativeFileCustody.WindowsFileId) })
        {
            var refused = false;
            try { _ = NativeFileCustody.WindowsFileStamp(legacy, times, unavailable); }
            catch (IOException error) when (error.Message.Contains("full Windows physical file ID", StringComparison.Ordinal)) { refused = true; }
            check(refused, "Windows tool stamps fail closed without a supported full file ID");
        }
    }

    static async Task TestClosedInstallation(string root, Action<bool, string> check)
    {
        const string toolRoot = "local-tools/gnm-closure";
        const string runtime = toolRoot + "/runtime";
        const string site = runtime + "/Lib/site-packages";
        var files = new[] { runtime + "/python.exe", runtime + "/python312.dll", runtime + "/python312.zip",
            site + "/gnm/gnm_specs.py", site + "/numpy/__init__.py", site + "/jax/__init__.py", site + "/ai_edge_litert/__init__.py",
            toolRoot + "/NOTICE", toolRoot + "/head.npz", toolRoot + "/mapper.tflite", toolRoot + "/metadata.json", toolRoot + "/decoder.npz" }
            .Select(file => file == toolRoot + "/metadata.json" ? WriteMapperMetadata(root, file) : Write(root, file, new { fixture = true })).ToArray();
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
        var held = Path.Combine(root, site, "numpy", "__init__.py");
        var initialBytes = File.ReadAllBytes(held);
        foreach (var replacement in new[] { "missing", "directory", "regular-file" })
        {
            var changed = false;
            var original = Path.Combine(root, "original-numpy-fixture");
            var observed = new HashObservingWorkspace(root, host, file =>
            {
                if (file != files[^1].Path || changed) return;
                File.Move(held, original);
                if (replacement == "directory") Directory.CreateDirectory(held);
                // Keep bytes identical so this tests continuity of the physical
                // file that was hashed, independent of the content digest.
                if (replacement == "regular-file") File.WriteAllBytes(held, initialBytes);
                changed = true;
            });
            var missing = new GnmPerformanceWorker(observed, host, new AuditedResources(root, Build));
            try
            {
                var expected = replacement switch
                {
                    "directory" => "unexpected entry or entry kind",
                    "regular-file" => "verified physical identity or change time differs",
                    _ => "missing an expected entry"
                };
                InvalidOperationException? failure = null;
                try { _ = missing.VerifyInstallation(install, "poses", default); }
                catch (InvalidOperationException error) { failure = error; }
                check(changed && failure?.Message.Contains(expected, StringComparison.Ordinal) == true,
                    "GNM compares all previously hashed installation members against the final directory and entry kinds: " + expected);
            }
            finally
            {
                if (changed)
                {
                    if (Directory.Exists(held)) Directory.Delete(held);
                    if (File.Exists(held)) File.Delete(held);
                    File.Move(original, held);
                }
            }
        }
        await TestProductionReservationWiring(root, host, install, check);
        await TestProductionUnderRealOwner(root, install, policy, check);
        var guardian = new GpuProcessSpec(Path.Combine(root, files[0].Path), [], root, Path.Combine(root, "state/worker.log"),
            host.TimeoutSeconds, host.MaxLogBytes, host.MaxPrivateBytes,
            Inputs: [.. files.Select(file => new GpuInputIdentity(file.Path, file.Sha256)), new(policy.Path, policy.Sha256)])
        { ClosedToolRoot = toolRoot, AuthorityExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1) };
        check(GpuGuardian.VerifyClosedToolInputs(host, guardian, default)?.Entries.Count == files.Length,
            "The guardian verifies the complete registered tool tree and leaves private project references to their original guard");
        RejectGuardian(guardian with { Executable = Path.Combine(root, policy.Path) }, "declared tool root");
        await RegistrationChecks(root, install, policy, check);
        var extra = Write(root, site + "/unregistered.pth", new { fixture = true });
        RejectClosure("unexpected entry", "GNM rejects unexpected installation files before process admission");
        RejectGuardian(guardian, "unexpected entry");
        File.Delete(Path.Combine(root, extra.Path));
        var unlisted = Path.Combine(root, site, "unlisted-empty");
        Directory.CreateDirectory(unlisted);
        RejectGuardian(guardian, "unexpected entry");
        Directory.Delete(unlisted);
        check(GpuGuardian.VerifyClosedToolInputs(host, guardian, default)?.Entries.Count == files.Length,
            "Repeated guardian checks admit the unmodified exact tool closure after ordinary cleanup");
        var glr = toolRoot + "/glr";
        var gmr = toolRoot + "/gmr";
        var glrParameters = Write(root, glr + "/metadata.json", new { fixture = true });
        var gmrParameters = Write(root, gmr + "/metadata.json", new { fixture = true });
        var glrWeights = Write(root, glr + "/model.tflite", new { fixture = true });
        var gmrWeights = Write(root, gmr + "/different.tflite", new { fixture = true });
        var prediction = install with { Models = new GnmModels(files[8], files[9], Glr: glr, Gmr: gmr),
            Files = [..files, glrParameters, gmrParameters, glrWeights, gmrWeights] };
        RejectClosure("unique pinned TFLite", "GNM capture rejects a uniquely named but noncanonical checkpoint model", prediction, "capture");
        File.Delete(Path.Combine(root, gmrWeights.Path));
        var canonical = Write(root, gmr + "/model.tflite", new { fixture = true });
        prediction.Files[^1] = canonical;
        check(worker.VerifyInstallation(prediction, "capture", default).Length == prediction.Files.Length,
            "GNM accepts exact installed GLR and GMR model.tflite filenames with metadata");
        foreach (var entry in prediction.Files[files.Length..]) File.Delete(Path.Combine(root, entry.Path));
        Directory.Delete(Path.Combine(root, glr));
        Directory.Delete(Path.Combine(root, gmr));
        _ = Write(root, files[8].Path, new { fixture = "changed model bytes" });
        RejectClosure("exact inventory", "GNM rejects changed registered model bytes before process admission");
        RejectGuardian(guardian, "exact inventory");

        void RejectClosure(string expected, string message, GnmInstallation? selection = null, string operation = "poses")
        {
            try { _ = worker.VerifyInstallation(selection ?? install, operation, default); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
            {
                check(true, message);
                return;
            }
            throw new InvalidOperationException("Expected GNM closure rejection: " + expected);
        }

        void RejectGuardian(GpuProcessSpec spec, string expected)
        {
            try { _ = GpuGuardian.VerifyClosedToolInputs(host, spec, default); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
            {
                check(true, "Guardian launch refuses an inexact GNM closure: " + expected);
                return;
            }
            throw new InvalidOperationException("Expected guardian GNM closure rejection: " + expected);
        }
    }

    static async Task TestProductionReservationWiring(string root, HostExecutionContext host, GnmInstallation installation, Action<bool, string> check)
    {
        var resourceRoot = Path.Combine(root, "guardian-bundle-fixture");
        var scripts = new[] { "bootstrap.py", "worker.py", "native.py", "track.py" }.ToDictionary(
            name => "resources/model-to-performance/providers/gnm/" + name,
            name => Write(resourceRoot, "resources/model-to-performance/providers/gnm/" + name, new { fixture = name }).Sha256);
        var catalog = Write(resourceRoot, "resources/catalog.json", new { schemaVersion = 1, files = scripts });
        var clock = new ReservationClock();
        var workspace = new HashObservingWorkspace(root, host, file =>
        {
            if (file == installation.Models.HeadBasis.Path) clock.SlowValidation();
        });
        var worker = new GnmPerformanceWorker(workspace, host, new AuditedResources(resourceRoot, catalog.Sha256));
        const string attempt = "state/production-guardian-fixture";
        var selection = new GnmRequest("gnm-head", installation.Notices, installation.Notices, installation.Notices, installation.Notices);
        var producer = new GnmProducer("fixture", attempt, PerformanceService.GnmSourceRevision, "fixture", selection,
            new Dictionary<string, FileIdentity>(), []);
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        var input = new GnmNativeInput(attempt, "poses", selection, installation, new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose),
            [], producer, "{}"u8.ToArray(), expires);
        var runner = new ReservationProbe(host, clock, installation.ToolRoot, expires);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reservations = 0;
        var result = await worker.GenerateOwned(input, token =>
        {
            check(runner.InCallback && runner.OwnerToken == token && token.CanBeCanceled && token != safety.Token,
                "The provider reserves inside the owner's bounded callback with its distinct token");
            token.ThrowIfCancellationRequested();
            reservations++;
            return Task.CompletedTask;
        }, runner, safety.Token);
        check(reservations == 1 && runner.CallbackDuration == TimeSpan.Zero && clock.Elapsed == TimeSpan.FromSeconds(124),
            "Production GNM wiring leaves four controlled 31-second validations outside the original 30-second handshake");
        check(result.Track.Sha256 == Workspace.Hash(Path.Combine(root, result.Track.Path))
            && result.Evidence.Sha256 == Workspace.Hash(Path.Combine(root, result.Evidence.Path)),
            "The production worker still returns observed exact owned output identities after validation and retirement");
    }

    static async Task TestProductionUnderRealOwner(string root, GnmInstallation existing, FileIdentity policy,
        Action<bool, string> check)
    {
        var apphost = Environment.ProcessPath;
        if (apphost is null || Path.GetFileNameWithoutExtension(apphost).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Console.WriteLine("NOT RUN: production GNM reservation wiring requires a built Windows or Linux test apphost.");
            return;
        }
        const string tool = "local-tools/gnm-production-owner";
        const string state = "guardian-closure/production-owner";
        const string bundle = "guardian-bundle-fixture";
        var workspace = new Workspace(root);
        string Mapped(string path) => tool + path[existing.ToolRoot.Length..];
        FileIdentity Identity(string path) => new(path, workspace.HashProjectFile(path));
        foreach (var file in existing.Files)
        {
            var path = Path.Combine(root, Mapped(file.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(Path.Combine(root, file.Path), path);
        }
        var python = Path.Combine(root, Mapped(existing.Python.Path));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory))
        {
            var target = Path.Combine(Path.GetDirectoryName(python)!, Path.GetFileName(path));
            File.Copy(path, target);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(target, File.GetUnixFileMode(path));
        }
        File.Copy(apphost, python, overwrite: true);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(python, File.GetUnixFileMode(apphost));
        var installation = existing with
        {
            ToolRoot = tool, SitePackages = Mapped(existing.SitePackages), Python = Identity(Mapped(existing.Python.Path)),
            Notices = Identity(Mapped(existing.Notices.Path)),
            Models = new(Identity(Mapped(existing.Models.HeadBasis.Path)), Identity(Mapped(existing.Models.Mapper.Path)),
                Identity(Mapped(existing.Models.Decoder!.Path))),
            Files = Directory.EnumerateFiles(Path.Combine(root, tool), "*", SearchOption.AllDirectories)
                .Select(workspace.Relative).Select(Identity).ToArray()
        };
        var contextFile = Write(root, state + "/context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "gnm-production-owner",
            roots = new { state, staging = "staging/production-owner", tools = new[] { tool },
                inputs = new[] { "inputs", bundle }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default" }, libraries = Array.Empty<string>() },
            references = new[] { Reference(policy, "policy") },
            tools = new[] { new { path = python, installation.Python.Sha256, kind = "python" } },
            budgets = new { timeoutSeconds = 45, maxLogBytes = 32768 }
        });
        var host = HostExecutionContext.Load(root, contextFile.Path);
        var catalogue = Identity(bundle + "/resources/catalog.json");
        var worker = new GnmPerformanceWorker(new Workspace(root, host), host,
            new AuditedResources(Path.Combine(root, bundle), catalogue.Sha256));
        var selection = new GnmRequest("gnm-head", installation.Notices, installation.Notices, installation.Notices, installation.Notices);
        var attempt = state + "/attempt";
        var producer = new GnmProducer("fixture", attempt, PerformanceService.GnmSourceRevision, "fixture", selection,
            new Dictionary<string, FileIdentity>(), []);
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        var input = new GnmNativeInput(attempt, "poses", selection, installation, new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose),
            [], producer, "{}"u8.ToArray(), expires);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var reservations = 0;
        CancellationToken reserved = default;
        var guardianRoot = Path.Combine(root, state, "gpu-guardian");
        var result = await worker.GenerateOwned(input, token =>
        {
            var job = Directory.EnumerateFiles(guardianRoot, "job.json", SearchOption.AllDirectories).Single();
            using var document = JsonDocument.Parse(File.ReadAllBytes(job));
            var process = document.RootElement.GetProperty("process");
            check(token.CanBeCanceled && token != safety.Token && !token.IsCancellationRequested
                && process.GetProperty("closedToolRoot").GetString() == tool
                && process.GetProperty("authorityExpiresAt").GetDateTimeOffset() == expires
                && !File.Exists(Path.Combine(root, attempt, "worker-track.json")),
                "GenerateOwned executes its reservation inside the actual guardian, scoped to the exact job before launch");
            reserved = token;
            reservations++;
            return Task.CompletedTask;
        }, new HostNativeProcess(host, new NativeProcess()), safety.Token);
        var outcome = JsonSerializer.Deserialize<GpuGuardianOutcome>(File.ReadAllBytes(Directory.EnumerateFiles(
            guardianRoot, "result.json", SearchOption.AllDirectories).Single()), Workspace.Json)!;
        check(reservations == 1 && reserved.IsCancellationRequested && !safety.IsCancellationRequested
            && outcome.Status == "succeeded" && outcome.NativeRetired
            && File.ReadAllText(Path.Combine(root, result.Track.Path)) == "{\"fixture\":\"native owned\"}"
            && result.Track == Identity(result.Track.Path) && result.Evidence == Identity(result.Evidence.Path),
            "The actual guardian retires the scoped callback independently, owns the child, and returns its exact retained output");
        if (OperatingSystem.IsWindows())
            await TestProductionReservationClaim(root, installation, policy, bundle, catalogue, check);
        else
            Console.WriteLine("NOT RUN: the real GNM persisted-claim custody fixture requires Windows committed-memory enforcement.");
    }

    static async Task TestProductionReservationClaim(string root, GnmInstallation installation, FileIdentity policy,
        string bundle, FileIdentity catalogue, Action<bool, string> check)
    {
        const string task = ReservedClosureTask;
        const string state = ".hephaera/.cache/tasks/" + task + "/performance-inference";
        const string inputRoot = "inputs/" + task;
        const string reason = "The installed tool member's verified physical identity changed across reservation.";
        var expiry = DateTimeOffset.UtcNow.AddMinutes(2);
        var source = Write(root, inputRoot + "/source.json", new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = "3994" }));
        var selected = Write(root, inputRoot + "/installation.json", installation);
        var terms = Write(root, inputRoot + "/terms.json", new GnmTerms("bubo-gnm-terms/v1", task, "local-gnm-inference", "gnm-head",
            installation.ModelId, selected, MediaState, expiry, true, 1));
        var grant = Write(root, inputRoot + "/grant.json", new GnmAuthorization("bubo-gnm-source-authorization/v1", task,
            "model-to-performance", "gnm-pose", source, expiry, true));
        var request = Write(root, inputRoot + "/request.json", new PerformanceRequest("bubo-performance-request/v1", task, "poses",
            Gnm: new GnmRequest("gnm-head", selected, terms, source, grant)));
        var contextFile = Write(root, state + "/context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
            roots = new { state, staging = "staging/" + task, mediaState = MediaState, tools = new[] { installation.ToolRoot },
                inputs = new[] { "inputs", bundle }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64), registrySha256 = Build },
                libraries = Array.Empty<string>() },
            references = new[] { Reference(policy, "policy"), Reference(source, "input"), Reference(selected, "input"),
                Reference(terms, "rights"), Reference(grant, "rights"), Reference(request, "input") },
            tools = new[] { new { path = Path.Combine(root, installation.Python.Path), installation.Python.Sha256, kind = "python" } },
            budgets = new { timeoutSeconds = 45, maxLogBytes = 32768, maxPrivateBytes = 1_073_741_824 }
        });
        var host = HostExecutionContext.Load(root, contextFile.Path);
        var workspace = new Workspace(root, host);
        var audited = new AuditedResources(Path.Combine(root, bundle), catalogue.Sha256);
        var notice = Path.Combine(root, installation.Notices.Path);
        var displaced = Path.Combine(root, state, "original-tool-notice.txt");
        string? attempt = null;
        string? originalClaim = null;
        string? originalClaimSha = null;
        var replacement = new AfterGnmReservation(workspace, host, audited, input =>
        {
            attempt = input.Attempt;
            originalClaim = ClaimFiles(root, "gnm-head", source).Single();
            originalClaimSha = Workspace.Hash(originalClaim);
            using var document = JsonDocument.Parse(File.ReadAllBytes(originalClaim));
            var claim = document.RootElement;
            check(Path.GetFileName(originalClaim) == "claim-" + Path.GetFileName(input.Attempt) + ".json"
                && claim.GetProperty("task").GetString() == task && claim.GetProperty("attempt").GetString() == input.Attempt
                && claim.GetProperty("requestId").GetString() == task && claim.GetProperty("backend").GetString() == "gnm-head"
                && claim.GetProperty("runtimeBuildSha256").GetString() == Build
                && claim.GetProperty("source").Deserialize<FileIdentity>(Workspace.Json) == source
                && claim.GetProperty("original").Deserialize<FileIdentity>(Workspace.Json) == source
                && claim.GetProperty("authorization").Deserialize<FileIdentity>(Workspace.Json) == grant
                && claim.GetProperty("terms").Deserialize<FileIdentity>(Workspace.Json) == terms
                && claim.GetProperty("installation").Deserialize<FileIdentity>(Workspace.Json) == selected,
                "The actual GNM reservation commits one exact production claim before the file replacement");
            var stamp = NativeFileCustody.ReadFileStamp(notice);
            File.Move(notice, displaced);
            File.Copy(displaced, notice);
            check(Workspace.Hash(notice) == installation.Notices.Sha256 && NativeFileCustody.ReadFileStamp(notice).PhysicalId != stamp.PhysicalId,
                "The GNM callback replaces the tool notice with a distinct Windows file having the same authorized bytes");
        });
        var other = new Worker(root);
        var service = new PerformanceService(workspace, host, Build, other, other, replacement);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        try
        {
            check(ClaimFiles(root, "gnm-head", source).Length == 0, "The production GNM custody fixture begins with an unused allowance");
            await Reject(() => service.Execute("poses", request.Path, safety.Token), reason);
            var guardianRoot = Path.Combine(root, state, "gpu-guardian");
            var result = Directory.EnumerateFiles(guardianRoot, "result.json", SearchOption.AllDirectories).Single();
            var outcome = JsonSerializer.Deserialize<GpuGuardianOutcome>(File.ReadAllBytes(result), Workspace.Json)!;
            check(attempt is not null && originalClaim is not null
                && ClaimFiles(root, "gnm-head", source).SequenceEqual(new[] { originalClaim })
                && Workspace.Hash(originalClaim) == originalClaimSha
                && File.Exists(Path.Combine(root, attempt, "worker-request.json"))
                && !File.Exists(Path.Combine(root, attempt, "worker.log"))
                && !File.Exists(Path.Combine(root, attempt, "worker-track.json")) && !File.Exists(Path.Combine(root, attempt, "receipt.json"))
                && outcome.NativeRetired && outcome.Status == "failed" && outcome.Error == reason,
                "A real GNM same-byte substitution preserves its one original immutable claim, launches no worker and records the durable refusal");
        }
        finally
        {
            if (File.Exists(displaced))
            {
                File.Delete(notice);
                File.Move(displaced, notice);
            }
        }
    }

    sealed class AfterGnmReservation(Workspace workspace, HostExecutionContext host, AuditedResources resources,
        Action<GnmNativeInput> afterReserve) : IPerformanceGnm
    {
        public Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
            => new GnmPerformanceWorker(workspace, host, resources).GenerateOwned(input, async token =>
            {
                await reserve(token);
                afterReserve(input);
            }, new HostNativeProcess(host, new NativeProcess()), cancellation);
    }

    sealed class HashObservingWorkspace(string root, HostExecutionContext host, Action<string> afterHash) : Workspace(root, host)
    {
        internal override (string Sha256, NativeFileCustody.FileStamp Stamp) HashClosedToolFile(
            string path, long maximumBytes, CancellationToken cancellation)
        {
            var snapshot = base.HashClosedToolFile(path, maximumBytes, cancellation);
            afterHash(path);
            return snapshot;
        }
    }

    sealed class ReservationClock : TimeProvider
    {
        public TimeSpan Elapsed { get; private set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed;
        public void SlowValidation() => Elapsed += TimeSpan.FromSeconds(31);
    }

    sealed class ReservationProbe(HostExecutionContext host, ReservationClock clock, string toolRoot, DateTimeOffset expires) : INativeProcess
    {
        public TimeSpan CallbackDuration { get; private set; }
        public bool InCallback { get; private set; }
        public CancellationToken OwnerToken { get; private set; }

        public Task Run(string executable, IEnumerable<string> args, string cwd, string log, int seconds,
            CancellationToken cancellation = default, long maximumLogBytes = 16_777_216, IReadOnlyDictionary<string, string>? environment = null)
            => throw new InvalidOperationException("GNM can only run under its guardian.");

        public async Task RunGpu(GpuProcessSpec spec, CancellationToken cancellation = default,
            Func<CancellationToken, Task>? beforeStart = null)
        {
            if (spec.ClosedToolRoot != toolRoot || spec.AuthorityExpiresAt != expires || beforeStart is null)
                throw new InvalidOperationException("GNM production did not pass the exact tool tree, authority and callback to the guardian.");
            var reserved = GpuGuardian.VerifyClosedToolInputs(host, spec, cancellation)!.Inventory;
            clock.SlowValidation();
            var start = clock.GetUtcNow();
            using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            owner.CancelAfter(TimeSpan.FromSeconds(Math.Min(30, host.TimeoutSeconds)));
            OwnerToken = owner.Token;
            InCallback = true;
            try { await beforeStart(OwnerToken); }
            finally { InCallback = false; }
            CallbackDuration = clock.GetUtcNow() - start;
            if (CallbackDuration >= TimeSpan.FromSeconds(30))
                throw new TimeoutException("GNM exceeded the guardian's 30-second reservation window.");
            _ = GpuGuardian.VerifyClosedToolInputs(host, spec, cancellation, reserved);
            clock.SlowValidation();
            foreach (var name in new[] { "worker-track.json", "worker-evidence.json" })
                File.WriteAllText(Path.Combine(spec.WorkingDirectory, name), "{}");
        }
    }

    internal static Task<int> ServeClosureGuardian(string[] arguments)
    {
        var contextOption = Array.IndexOf(arguments, "--host-context");
        if (contextOption < 0 || contextOption + 1 >= arguments.Length)
            return Audio2FaceOfflineGuardianFixture.ServeGuardian(arguments);
        var context = arguments[contextOption + 1];
        var state = Path.GetDirectoryName(context)?.Replace('\\', '/');
        if (state is not ("guardian-closure/cancel-in-final-validation" or "guardian-closure/expire-in-final-validation"))
            return Audio2FaceOfflineGuardianFixture.ServeGuardian(arguments);

        var policy = Path.GetFullPath(ClosurePolicy);
        var reservation = Path.GetFullPath(Path.Combine(state, ClosureReservation));
        var validation = Path.GetFullPath(Path.Combine(state, FinalValidationReached));
        var release = Path.GetFullPath(Path.Combine(state, FinalValidationRelease));
        var observed = 0;
        return GpuGuardian.Serve(arguments, path =>
        {
            if (path == policy && File.Exists(reservation) && Interlocked.Exchange(ref observed, 1) == 0)
            {
                File.WriteAllText(validation, "post-reservation registered policy validation");
                var waiting = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(release))
                {
                    if (waiting.Elapsed > TimeSpan.FromSeconds(18)) throw new TimeoutException("The fixture did not release the guarded policy read.");
                    Thread.Sleep(10);
                }
            }
            return File.OpenRead(path);
        }, TimeProvider.System);
    }

    static async Task TestGuardianLaunchClosure(string root, Action<bool, string> check)
    {
        var executable = Environment.ProcessPath;
        if (executable is null || Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Console.WriteLine("NOT RUN: GNM closed-tool guardian fixture requires a built Windows or Linux test apphost.");
            return;
        }
        const string toolRoot = "local-tools/guardian-closure";
        var toolDirectory = Path.Combine(root, toolRoot);
        Directory.CreateDirectory(toolDirectory);
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
        {
            var copy = Path.Combine(toolDirectory, Path.GetFileName(file));
            File.Copy(file, copy);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(copy, File.GetUnixFileMode(file));
        }
        var installed = Path.Combine(toolDirectory, Path.GetFileName(executable));
        var notice = Path.Combine(toolDirectory, "fixture-notice.txt");
        File.WriteAllText(notice, "original fixture notice");
        var inventory = Directory.EnumerateFiles(toolDirectory).Select(file => new GpuInputIdentity(
            Path.GetRelativePath(root, file).Replace('\\', '/'), Workspace.Hash(file))).ToArray();
        var installedSha = Workspace.Hash(installed);
        var noticeSha = Workspace.Hash(notice);
        var policy = Write(root, ClosurePolicy, new { fixture = true });
        foreach (var scenario in new[] { "exact", "extra-after-reservation", "changed-after-reservation", "replaced-after-reservation",
            "cancel-before-reservation", "expire-before-reservation", "cancel-in-final-validation", "expire-in-final-validation" })
        {
            var state = "guardian-closure/" + scenario;
            Directory.CreateDirectory(Path.Combine(root, state));
            var context = Write(root, state + "/context.json", new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "guardian-closure-fixture",
                roots = new { state, staging = "staging/guardian-closure", tools = new[] { toolRoot }, inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256,
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default" }, libraries = Array.Empty<string>() },
                references = new[] { Reference(policy, "policy") },
                tools = new[] { new { path = installed, sha256 = installedSha, kind = "fixture-process" } },
                budgets = new { timeoutSeconds = 45, maxLogBytes = 32_768 }
            });
            var host = HostExecutionContext.Load(root, context.Path);
            var marker = Path.Combine(root, state, "launched.txt");
            var displaced = Path.Combine(root, state, "fixture-notice-original.txt");
            var extra = Path.Combine(toolDirectory, "new-cache.py");
            var beforeReservation = scenario.EndsWith("-before-reservation", StringComparison.Ordinal);
            var finalValidation = scenario.EndsWith("-in-final-validation", StringComparison.Ordinal);
            var expire = scenario.StartsWith("expire-", StringComparison.Ordinal);
            var expires = DateTimeOffset.UtcNow.AddSeconds(expire ? 8 : 60);
            var validation = Path.Combine(root, state, FinalValidationReached);
            var spec = new GpuProcessSpec(installed, ["--gnm-closed-tool-fixture", marker], Path.Combine(root, state),
                Path.Combine(root, state, "worker.log"), host.TimeoutSeconds, host.MaxLogBytes, null,
                Inputs: inventory, MaximumWaitSeconds: 20)
            { ClosedToolRoot = toolRoot, AuthorityExpiresAt = expires };
            var reservations = 0;
            using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(safety.Token);
            Task Run() => new HostNativeProcess(host, new NativeProcess()).RunGpu(spec, interrupt.Token, token =>
            {
                token.ThrowIfCancellationRequested();
                reservations++;
                if (finalValidation) File.WriteAllText(Path.Combine(root, state, ClosureReservation), "reserved");
                if (scenario == "extra-after-reservation") File.WriteAllText(extra, "unlisted fixture cache");
                if (scenario == "changed-after-reservation") File.AppendAllText(notice, " changed");
                if (scenario == "replaced-after-reservation")
                {
                    var original = NativeFileCustody.ReadFileStamp(notice);
                    File.Move(notice, displaced);
                    File.Copy(displaced, notice);
                    var replacement = NativeFileCustody.ReadFileStamp(notice);
                    check(Workspace.Hash(notice) == noticeSha && replacement.PhysicalId != original.PhysicalId,
                        "The actual reservation replaces an ordinary closed member with exact bytes and a distinct file identity");
                }
                return Task.CompletedTask;
            });
            var guardianRoot = Path.Combine(root, state, "gpu-guardian");
            if (beforeReservation)
            {
                using var lease = await GpuLease.Acquire(10, safety.Token);
                var operation = Run();
                await GnmOwnedProcessFixture.WaitFor(() => Directory.Exists(guardianRoot)
                    && Directory.EnumerateFiles(guardianRoot, "job.json", SearchOption.AllDirectories).Any(), operation, safety.Token);
                if (!expire) interrupt.Cancel();
                await RequireInterruption(operation, "GPU guardian refused ownership: ");
                check(reservations == 0 && !File.Exists(marker), "Queued GNM cancellation or expiry leaves no reservation or worker: " + scenario);
            }
            else if (finalValidation)
            {
                var operation = Run();
                try
                {
                    await GnmOwnedProcessFixture.WaitFor(() => File.Exists(validation), operation, safety.Token);
                    check(reservations == 1 && !File.Exists(marker), "GNM reached exact post-reservation validation before launch: " + scenario);
                    if (expire)
                    {
                        var remaining = expires - DateTimeOffset.UtcNow;
                        if (remaining >= TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(100), safety.Token);
                    }
                    else interrupt.Cancel();
                }
                finally { File.WriteAllText(Path.Combine(root, state, FinalValidationRelease), "continue"); }
                await RequireInterruption(operation, "GPU batch failed: ");
                check(reservations == 1 && !File.Exists(marker), "GNM invalidation denies native launch after one original reservation: " + scenario);
            }
            else if (scenario == "exact")
            {
                await Run();
                check(reservations == 1 && File.ReadAllText(marker) == "launched", "The real guardian launches its exact closed CPU tool after reservation");
            }
            else
            {
                var expected = scenario switch
                {
                    "extra-after-reservation" => "unexpected entry",
                    "replaced-after-reservation" => "verified physical identity changed across reservation",
                    _ => "exact inventory"
                };
                InvalidOperationException? failure = null;
                try { await Run(); }
                catch (InvalidOperationException error) { failure = error; }
                check(failure?.Message.Contains(expected, StringComparison.Ordinal) == true,
                    "The real guardian observes the changed tool closure: " + scenario);
                check(reservations == 1 && !File.Exists(marker), "The real guardian rechecks the closed tool tree after reservation before native launch: " + scenario);
            }
            var result = Directory.EnumerateFiles(guardianRoot, "result.json", SearchOption.AllDirectories).Single();
            var outcome = JsonSerializer.Deserialize<GpuGuardianOutcome>(File.ReadAllBytes(result), Workspace.Json)!;
            check(outcome.NativeRetired && outcome.Status == (scenario == "exact" ? "succeeded" : "failed"),
                "The real guardian retains a retired, measured closure outcome: " + scenario);
            if (scenario == "replaced-after-reservation")
            {
                check(reservations == 1 && !File.Exists(marker)
                    && outcome.Error == "The installed tool member's verified physical identity changed across reservation."
                    && Workspace.Hash(notice) == noticeSha && Workspace.Hash(displaced) == noticeSha,
                    "The physical substitution is the durable refusal reason after one reservation and zero child launches");
                File.Delete(notice);
                File.Move(displaced, notice);
            }
            if (beforeReservation || finalValidation)
            {
                check(IsAuthorityInterruption(outcome.Error, expire) && !safety.IsCancellationRequested
                    && (expire ? !interrupt.IsCancellationRequested && DateTimeOffset.UtcNow >= expires
                        : interrupt.IsCancellationRequested && DateTimeOffset.UtcNow < expires)
                    && reservations == (beforeReservation ? 0 : 1),
                    "The durable outcome and charged reservations reflect the selected authority interruption: " + scenario);
                using var available = await GpuLease.Acquire(4, safety.Token);
                check(!safety.IsCancellationRequested, "The guardian relinquishes its lease after closed GNM authorization interruption: " + scenario);
            }
            File.Delete(extra);
            File.WriteAllText(notice, "original fixture notice");

            async Task RequireInterruption(Task operation, string failurePrefix)
            {
                try { await operation; }
                catch (OperationCanceledException) when (!expire && interrupt.IsCancellationRequested && !safety.IsCancellationRequested) { return; }
                catch (InvalidOperationException error) when (expire && error.Message.StartsWith(failurePrefix, StringComparison.Ordinal)
                    && IsAuthorityInterruption(error.Message[failurePrefix.Length..], expire)) { return; }
                throw new InvalidOperationException("The interrupted guardian unexpectedly ran its tool.");
            }
        }

        static bool IsAuthorityInterruption(string? error, bool expired) =>
            expired ? error == "GPU launch authority expired" : error is "The operation was canceled." or "A task was canceled.";
    }

    static async Task RegistrationChecks(string root, GnmInstallation installation, FileIdentity policy, Action<bool, string> check)
    {
        const string task = "registration-fixture";
        const string state = ".hephaera/.cache/tasks/" + task + "/performance-inference";
        var selected = Write(root, "inputs/registration-installation.json", installation);
        var terms = new GnmTerms("bubo-gnm-terms/v1", task, "local-gnm-inference", "gnm-head", installation.ModelId,
            selected, MediaState, DateTimeOffset.UtcNow.AddDays(1), true, 1);
        var granted = Write(root, "inputs/registration-terms.json", terms);
        var selection = new PerformanceRegistrationRequest("gnm-head", selected, granted);

        async Task<PerformanceExecution<object>> Dispatch(string operation, bool execute = false, bool allowed = false,
            PerformanceRegistrationRequest? inputs = null, CancellationToken cancellation = default)
        {
            var request = Write(root, "inputs/registration-request.json", new PerformanceRequest("bubo-performance-request/v1",
                "fixture-registration", operation, Registration: inputs ?? selection));
            var contextFile = Write(root, "registration-host.json", new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
                roots = new { state, staging = "staging/registration", mediaState = MediaState,
                    tools = new[] { installation.ToolRoot }, inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = Build, registrySha256 = Build },
                    libraries = Array.Empty<string>() },
                references = new[] { Reference(policy, "policy"), Reference(selected, "input"), Reference((inputs ?? selection).Terms, "rights"),
                    Reference(request, "input") },
                tools = new[] { new { path = Path.Combine(root, installation.Python.Path), installation.Python.Sha256, kind = "python" } },
                budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = allowed }
            });
            var host = Bubo.Host.HostExecutionContext.Load(root, contextFile.Path);
            var workspace = new Workspace(root, host);
            var worker = new GnmPerformanceWorker(workspace, host, new AuditedResources(root, Build));
            return await new PerformanceService(workspace, host, Build, null!, null!, worker)
                .Execute(operation, request.Path, cancellation, execute);
        }

        var result = await Dispatch("setup");
        var provisionPlan = await Dispatch("provision");
        check(JsonSerializer.SerializeToElement(result.Data, Workspace.Json).GetProperty("stage").GetString() == "registration-plan"
            && JsonSerializer.SerializeToElement(provisionPlan.Data, Workspace.Json).GetProperty("stage").GetString() == "registration-plan"
            && !Directory.Exists(Path.Combine(root, state)), "existing local registration planning is read-only and runs no model or executable");
        await Reject(() => Dispatch("provision", execute: true), "protected provisioning authority");
        await Reject(() => Dispatch("setup", execute: true, allowed: true), "valid only on the performance provision operation");
        var expired = Write(root, "inputs/registration-expired.json", terms with { ExpiresAt = DateTimeOffset.UnixEpoch });
        await Reject(() => Dispatch("provision", execute: true, allowed: true, inputs: selection with { Terms = expired }), "Current GNM model terms");
        var unaccepted = Write(root, "inputs/registration-unaccepted.json", terms with { Authorized = false });
        await Reject(() => Dispatch("provision", execute: true, allowed: true, inputs: selection with { Terms = unaccepted }), "Current GNM model terms");
        var unexpected = Write(root, installation.ToolRoot + "/extra.pth", new { fixture = "not in the registered tool closure" });
        await Reject(() => Dispatch("provision", execute: true, allowed: true), "unexpected entry");
        File.Delete(Path.Combine(root, unexpected.Path));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await RejectCancellation(() => Dispatch("provision", execute: true, allowed: true, cancellation: cancelled.Token));
        check(!Directory.Exists(Path.Combine(root, state)), "unapproved, expired, tampered or canceled provisioning cannot record eligibility");

        var recorded = await Dispatch("provision", execute: true, allowed: true);
        var receiptValue = JsonSerializer.SerializeToElement(recorded.Data, Workspace.Json).GetProperty("receipt");
        var receipt = receiptValue.Deserialize<FileIdentity>(Workspace.Json)!;
        var evidence = PerformanceJson.Load<JsonElement>(new Workspace(root), receipt).Value;
        var inventory = evidence.GetProperty("inventory");
        check(receipt.Path.StartsWith(state + "/provider-registrations/gnm-head/", StringComparison.Ordinal)
            && Workspace.Hash(Path.Combine(root, receipt.Path)) == receipt.Sha256
            && inventory.GetProperty("installation").Deserialize<FileIdentity>(Workspace.Json) == selected
            && inventory.GetProperty("terms").Deserialize<FileIdentity>(Workspace.Json) == granted
            && inventory.GetProperty("closedBytesVerified").GetBoolean()
            && !inventory.GetProperty("smokeTested").GetBoolean() && !inventory.GetProperty("qualified").GetBoolean(),
            "explicit offline provisioning records byte verification and exact terms without claiming smoke or native qualification");
        await Reject(() => Dispatch("provision", execute: true, allowed: true), "already been recorded");
        check(Workspace.Hash(Path.Combine(root, receipt.Path)) == receipt.Sha256,
            "local provider registration cannot overwrite the original immutable receipt");
    }

    static int Claims(string root, string backend, FileIdentity source) => ClaimFiles(root, backend, source).Length;

    static string[] ClaimFiles(string root, string backend, FileIdentity source)
    {
        var folder = Path.Combine(root, MediaState, "model-to-performance", "gnm", backend, source.Sha256);
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "claim-*.json") : [];
    }

    static async Task Reject(Func<Task<PerformanceExecution<object>>> run, string expected)
    {
        try { _ = await run(); }
        catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected GNM rejection: " + expected);
    }

    static async Task RejectCancellation(Func<Task<PerformanceExecution<object>>> run)
    {
        try { _ = await run(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected GNM lifetime cancellation.");
    }

    static async Task TestReceiptPublication(string root, Action<bool, string> check)
    {
        foreach (var (scenario, seed) in new[] { ("complete-receipt", "280"), (ProviderReceiptFixture.Incomplete, "281"),
            (ProviderReceiptFixture.UnavailableClaim, "282"), (ProviderReceiptFixture.ClaimChangesOnReceiptRead, "283") })
        {
            var source = Write(root, "inputs/gnm-" + scenario + ".json",
                new GnmSource("bubo-gnm-source/v1", Clock, Bindings, Pose with { Seed = seed }));
            var worker = new Worker(root);
            string? AttemptDirectory() => worker.Attempt is { } path ? Path.GetFullPath(path, root) : null;
            var receiptFixture = new ProviderReceiptFixture(AttemptDirectory, scenario);
            string? originalClaim = null;
            Stream Open(string path)
            {
                if (Path.GetFileName(path).StartsWith("claim-", StringComparison.Ordinal)) originalClaim ??= Workspace.Hash(path);
                return receiptFixture.Open(path);
            }
            PerformanceExecution<object>? output = null;
            var refused = false;
            var changedClaim = scenario == ProviderReceiptFixture.ClaimChangesOnReceiptRead;
            try { output = await Dispatch(root, "gnm-" + scenario, source, worker, openFile: Open); }
            catch (InvalidOperationException error) when (scenario == ProviderReceiptFixture.Incomplete
                && error.Message.Contains("Performance input byte budget exceeded", StringComparison.Ordinal)) { refused = true; }
            catch (InvalidOperationException error) when (changedClaim
                && error.Message.Contains("Performance reference digest changed:", StringComparison.Ordinal)) { refused = true; }
            catch (IOException error) when (scenario == ProviderReceiptFixture.UnavailableClaim
                && error.Message == ProviderReceiptFixture.ClaimFailure) { refused = true; }
            var attempt = AttemptDirectory()!;
            var published = Path.Combine(attempt, "receipt.json");
            var charges = ClaimFiles(root, "gnm-head", source);
            check(worker.Launches == 1 && receiptFixture.PendingReads == 1 && originalClaim is not null && charges.Length == 1
                && (Workspace.Hash(charges[0]) != originalClaim) == changedClaim,
                "GNM reads the staged receipt and retains its charged attempt: " + scenario);
            if (output is not null && scenario == "complete-receipt")
            {
                using var payload = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(output.Data, Workspace.Json));
                var evidence = payload.RootElement.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
                check(receiptFixture.PublishedReads == 1 && receiptFixture.PublishedClaimReads == 2
                    && Workspace.Hash(published) == evidence.Sha256 && payload.RootElement.EnumerateObject().Count() == 5,
                    "GNM verifies the final receipt and charge before returning the existing host result");
            }
            else
            {
                check(refused && output is null && !File.Exists(published) && File.Exists(Path.Combine(attempt, "receipt.pending.json"))
                    && receiptFixture.PublishedClaimReads == (changedClaim ? 2 : scenario == ProviderReceiptFixture.UnavailableClaim ? 1 : 0),
                    "GNM keeps incomplete publication private and preserves the original validation failure: " + scenario);
            }
        }
    }

    static async Task<PerformanceExecution<object>> Dispatch(string root, string task, FileIdentity source, Worker worker,
        GnmCapture? capture = null, string? performer = null, DateTimeOffset? expiresAt = null, CancellationToken cancellation = default,
        string mediaState = MediaState, DateTimeOffset? termsExpireAt = null, bool legacy = false, Func<string, Stream>? openFile = null)
    {
        var backend = capture is null ? "gnm-head" : "gnm-prediction";
        var operation = capture is null ? "poses" : "capture";
        var deadline = DateTimeOffset.UtcNow.AddDays(1);
        var metadata = Write(root, "inputs/policy.json", new { fixture = true });
        const string modelRoot = "inputs/model";
        var head = Write(root, modelRoot + "/head.npz", new { fixture = "head" });
        var mapper = Write(root, modelRoot + "/mapper.tflite", new { fixture = "mapper" });
        var mapperMetadata = WriteMapperMetadata(root, modelRoot + "/metadata.json");
        FileIdentity[] modelFiles = [head, mapper, mapperMetadata];
        GnmModels models;
        if (capture is not null)
        {
            var glr = modelRoot + "/glr";
            var gmr = modelRoot + "/gmr";
            models = new GnmModels(head, mapper, Glr: glr, Gmr: gmr);
            modelFiles = [..modelFiles, ..new[] { glr, gmr }.SelectMany(rootPath => new[] { "metadata.json", "model.tflite" }
                .Select(name => Write(root, rootPath + "/" + name, new { fixture = rootPath + "/" + name })))];
        }
        else
        {
            var decoder = Write(root, modelRoot + "/decoder.npz", new { fixture = "decoder" });
            models = new GnmModels(head, mapper, decoder);
            modelFiles = [..modelFiles, decoder];
        }
        var installation = Write(root, "inputs/install.json", new GnmInstallation("bubo-gnm-installation/v1", PerformanceService.GnmSourceRevision,
            "win-x64", backend, "fixture-model", "3.12.1", modelRoot, metadata, modelRoot + "/site", metadata,
            models, modelFiles, capture?.Preset));
        var terms = Write(root, "inputs/terms.json", new GnmTerms("bubo-gnm-terms/v1", task, "local-gnm-inference", backend,
            "fixture-model", installation, mediaState, termsExpireAt ?? deadline, true, 1));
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
        var tools = worker.Executable is { } executable
            ? new object[] { new { path = executable, sha256 = Workspace.Hash(executable), kind = "fixture-process" } } : [];
        var contextFile = Write(root, "context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
            roots = new { state = ".hephaera/.cache/tasks/" + task + "/performance-inference", staging = "staging/" + task,
                mediaState, inputs = new[] { "inputs" }, tools = Array.Empty<string>(), outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = metadata.Sha256, media = metadata,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64), registrySha256 = Build },
                libraries = Array.Empty<string>() },
            references, tools, budgets = new { timeoutSeconds = 30, maxLogBytes = 32768, maxPrivateBytes = 1_073_741_824 }
        });
        var host = openFile is null ? HostExecutionContext.Load(root, contextFile.Path)
            : HostExecutionContext.Load(root, contextFile.Path, new HostExecutionContext.ReferenceVerification(long.MaxValue,
                openFile, static _ => false), cancellation);
        var workspace = new Workspace(root, host);
        var service = legacy ? new PerformanceService(workspace, host, Build, worker, worker)
            : new PerformanceService(workspace, host, Build, worker, worker, worker.Receiver(host));
        return await service.Execute(operation, request.Path, cancellation);
    }

    static object Reference(FileIdentity identity, string kind) => new { identity.Path, identity.Sha256, kind };
    static readonly string[] OpenxrNames = ["eyes_closed_l", ..Enumerable.Range(1, 67).Select(i => "fixture_" + i)];
    static FileIdentity WriteMapperMetadata(string root, string path) => Write(root, path, new
    {
        gnm_shape_version = "V4_0", gnm_shape_variant = "HEAD", input_dimension = 383, output_dimension = 68,
        input_expression_names = Enumerable.Range(0, 383).Select(i => "input_" + i).ToArray(),
        output_expression_names = OpenxrNames
    });

    static FileIdentity Write<T>(string root, string relative, T value)
    {
        var file = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, PerformanceJson.Encode(value));
        return new FileIdentity(relative, Workspace.Hash(file));
    }

    private sealed class Worker(string root, bool wrongClock = false, CancellationTokenSource? cancel = null,
        CancellationTokenSource? callback = null, bool waitForExpiry = false, string? executable = null, string? substitute = null,
        string? priorTrack = null, bool changeClaim = false)
        : IPerformanceAuthoring, IPerformanceSpeech, IPerformanceGnm
    {
        public int Launches { get; private set; }
        public string? Attempt { get; private set; }
        public string? OriginalClaimSha256 { get; private set; }
        internal string? Executable => executable;
        internal GnmOwnedProcessFixture? Owned { get; private set; }
        internal IPerformanceGnm Receiver(HostExecutionContext host)
            => executable is null ? this : Owned = new GnmOwnedProcessFixture(host, executable);
        public string VerifyBundle() => throw new InvalidOperationException("The GNM fixture never runs Blender.");
        public Task Run(string executable, string jobPath, string logPath, CancellationToken cancellation) => throw new InvalidOperationException("The GNM fixture never runs Blender.");
        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
            => throw new InvalidOperationException("The GNM fixture never runs Audio2Face.");

        public async Task<GnmWorkerResult> Generate(GnmNativeInput input, Func<CancellationToken, Task> reserve, CancellationToken cancellation)
        {
            callback?.Cancel();
            await reserve(callback?.Token ?? cancellation);
            Launches++;
            Attempt = input.Attempt;
            cancel?.Cancel();
            cancellation.ThrowIfCancellationRequested();
            if (waitForExpiry) await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            var values = input.Operation == "poses" ? new TrackKey[] { new(new Tick(50), substitute == "track" ? .2 : .7) }
                : [new(new Tick(50), -.7), new(new Tick(60), null)];
            var track = new Track("bubo-face-track/v1", input.Operation == "poses" ? "authored" : "capture",
                wrongClock ? new Clock(Clock.Rate, new Tick(99)) : Clock, [new("blink.left", input.Source.Bindings[0].Neutral, values)]);
            var trackRef = Write(root, input.Attempt + "/worker-track.json", track);
            var requestPath = input.Attempt + "/worker-request.json";
            var fullRequest = Path.Combine(root, requestPath);
            File.WriteAllBytes(fullRequest, input.WorkerRequestBytes.ToArray());
            var request = new FileIdentity(requestPath, Workspace.Hash(fullRequest));
            if (substitute is "cue" or "eyes" or "model-path" or "on-disk")
            {
                var changedRequest = JsonNode.Parse(input.WorkerRequestBytes.Span)!;
                if (substitute == "eyes") changedRequest["capture"]!["captureEyes"] = false;
                else if (substitute == "model-path")
                    changedRequest["models"]!["mapper"] = Path.Combine(root, "inputs/model/other.tflite");
                else changedRequest["pose"]!["cue"]![1]!["value"] = .2;
                var changedIdentity = Write(root, requestPath, changedRequest);
                if (substitute != "on-disk") request = changedIdentity;
            }
            var observedProducer = input.Producer;
            if (substitute == "mapper")
            {
                var files = new Dictionary<string, FileIdentity>(input.Producer.Files, StringComparer.Ordinal)
                { ["mapper"] = new FileIdentity(input.Producer.Files["mapper"].Path, new string('f', 64)) };
                observedProducer = input.Producer with { Files = files };
            }
            var evidence = new { sourceRevision = PerformanceService.GnmSourceRevision, label = input.Source.Pose?.Label,
                seed = input.Source.Pose?.Seed, preset = input.Source.Capture?.Preset,
                accelerator = input.Source.Capture?.Accelerator, capturesAudio = false, producer = observedProducer,
                openxrNames = input.Producer.OpenxrNames, workerRequestSha256 = request.Sha256, workerTrackSha256 = trackRef.Sha256 };
            if (substitute == "track")
            {
                var copied = Path.Combine(root, trackRef.Path);
                File.Copy(Path.Combine(root, priorTrack!), copied, overwrite: true);
                trackRef = trackRef with { Sha256 = Workspace.Hash(copied) };
            }
            var result = new GnmWorkerResult(trackRef, Write(root, input.Attempt + "/worker-evidence.json", evidence), request);
            if (changeClaim)
            {
                var claim = ClaimFiles(root, "gnm-head", input.Request.Source).Single();
                OriginalClaimSha256 = Workspace.Hash(claim);
                File.AppendAllText(claim, "\n");
            }
            return result;
        }
    }
}
