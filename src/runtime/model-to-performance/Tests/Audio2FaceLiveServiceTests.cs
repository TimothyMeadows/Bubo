using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class Audio2FaceLiveServiceTests
{
    const string TaskId = "inferred-stream-fixture";
    const string Profile = "audio2face-3d-regression";
    const int Rate = 24_000;
    const int ProviderRate = 16_000;
    const int Duration = 2_400;
    const int Block = 800;
    const int Trim = 3;
    const string OutcomeCollisionMarker = "Existing outcome fixture file.";
    static readonly string Build = new('a', 64);
    static readonly string RigFingerprint = new('d', 64);
    static readonly string GuardianJobId = new('9', 32);
    static readonly BufferedPerformanceTicket Ticket = new(Guid.Parse("73a70198-cff9-4b14-b7db-d6a811fa8767"), 7);
    static readonly Clock Clock = new(Rate, new Tick(Duration));
    static readonly float[] Playable = Enumerable.Range(0, Duration).Select(index => ((index % 31) - 15) / 32f).ToArray();

    public static async Task Run(Action<bool, string> check)
    {
        var root = Directory.CreateDirectory(Path.Combine(".bubo", "live-service", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await RawEndpoint(check);
            foreach (var scenario in new[] { "profile", "open", "scope", "play", "refill", "cancel", "eos", "terms", "admission", "oversize", "policy", "backpressure", "wave-too-large",
                "live-grant-at-open", "live-grant-after-byte", "speech-expiry-during-live-check", "rig-too-large", "cancel-reservation",
                "claim-closure", "claim-cancel", "claim-publication", "disconnect-unopened", "disconnect", "claim-disconnect", "interruption",
                "cooperative-cancel", "cooperative-fallback", "cooperative-claim-cancel", "cooperative-hard-cancel", "cooperative-before-launch",
                "cooperative-completed-packets",
                "backpressure-outcome-write", "interruption-outcome-write" })
                await Exercise(Path.Combine(root, scenario), scenario, check);
            CheckWaveAdmissionCancellation(Path.Combine(root, "wave-cancel"), check);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static async Task Exercise(string root, string scenario, Action<bool, string> check)
    {
        const string outcomeWriteSuffix = "-outcome-write";
        var failOutcomeWrite = scenario.EndsWith(outcomeWriteSuffix, StringComparison.Ordinal);
        if (failOutcomeWrite) scenario = scenario[..^outcomeWriteSuffix.Length];
        var endpoint = BufferedPerformancePipe.CreateEndpoint();
        var openedWaves = 0;
        var readWaves = 0;
        Action? afterWaveRead = null;
        string? liveAdmission = null;
        string? liveRig = null;
        var readRig = 0;
        var time = new AuthorityClock(DateTimeOffset.UtcNow);
        var speechExpiry = time.GetUtcNow().AddMinutes(1);
        var finalDecisionRead = false;
        void WithdrawLiveAdmission() => File.WriteAllText(liveAdmission!, "{}");
        var fixture = Prepare(root, endpoint, scenario, path =>
        {
            openedWaves++;
            var stream = new ObservedWave(path, () =>
            {
                readWaves++;
                if (scenario == "live-grant-after-byte") WithdrawLiveAdmission();
                Volatile.Read(ref afterWaveRead)?.Invoke();
            }, scenario == "live-grant-after-byte" ? 1 : int.MaxValue);
            if (scenario == "live-grant-at-open") WithdrawLiveAdmission();
            return stream;
        }, openMetadata: path =>
        {
            if (scenario == "speech-expiry-during-live-check" && openedWaves != 0 && path == liveAdmission)
                return new ObservedWave(path, () => { finalDecisionRead = true; time.UtcNow = speechExpiry; });
            if (scenario == "rig-too-large" && path == liveRig)
                return new ObservedWave(path, () => readRig++);
            return File.OpenRead(path);
        },
            sourceExpiry: speechExpiry);
        liveAdmission = fixture.Workspace.Resolve(fixture.Admission.Path);
        liveRig = fixture.Workspace.Resolve("inputs/rig.json");
        check(openedWaves == 0 && readWaves == 0, "host context loading defers protected WAV bodies until exact authorization");
        if (scenario == "wave-too-large")
        {
            using var file = File.OpenWrite(fixture.Workspace.Resolve(fixture.Speech.Wav.Path));
            file.SetLength(PcmWave.MaximumBytes + 1);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var hostStop = scenario is "interruption" or "cooperative-hard-cancel"
            ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        var replyWritten = new TaskCompletionSource<BufferedPipeOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopStatus = scenario switch
        {
            "cooperative-fallback" => "stop-timeout",
            "cooperative-before-launch" => "before-launch",
            "cooperative-completed-packets" => "completed-packets",
            _ when scenario.StartsWith("cooperative-", StringComparison.Ordinal) => "canceled",
            _ => null
        };
        var worker = new CallbackFixture(fixture.Workspace, malformedEnd: scenario == "eos",
            deferReservation: scenario == "cancel-reservation", stopStatus: stopStatus);
        var service = new PerformanceService(fixture.Workspace, fixture.Context, Build, null!, worker)
        {
            SpeechTime = scenario == "speech-expiry-during-live-check" ? time : TimeProvider.System,
            ObserveLiveTerminalReply = scenario == "claim-publication" ? outcome =>
            {
                replyWritten.TrySetResult(outcome);
                allowPublication.Task.WaitAsync(token).GetAwaiter().GetResult();
            } : null
        };
        var serving = service.Execute("stream", fixture.Request.Path, hostStop?.Token ?? token);

        async Task CheckFailedReservation(FileIdentity originalClaim, BufferedPerformanceProgress expected, int closedVerifications, string name)
        {
            await Reject(serving, "Performance reference digest changed: " + originalClaim.Path, token);
            var outcome = ReadOutcome(fixture.Workspace);
            var workerInput = worker.Input!;
            check(outcome.GetProperty("terminal").GetString() == "failed" && !outcome.TryGetProperty("claim", out _)
                && outcome.GetProperty("workerAttempt").GetString() == workerInput.Attempt && Progress(outcome) == expected
                && Claims(fixture.Workspace) == 1 && Reservation(fixture.Workspace, workerInput.Wav) != originalClaim
                && worker.Retired && worker.AudioCleared && worker.ClosedVerifications == closedVerifications, name);
        }

        try
        {
            if (scenario == "profile")
            {
                await Reject(serving, "declared local performance stream profile", token);
                check(worker.Calls == 0 && !Directory.Exists(fixture.Workspace.Resolve("state/audio2face/live")),
                    "protected stream rejects an unrecognized inference profile before starting a worker or opening a session");
                return;
            }

            using var client = new Client(endpoint, token);
            await client.Connect();
            check(worker.Calls == 0, "no inference worker starts merely by connecting to the protected local pipe");
            if (scenario == "disconnect-unopened")
            {
                client.Dispose();
                var result = await serving.WaitAsync(token);
                var data = JsonSerializer.SerializeToElement(result.Data, Workspace.Json);
                var outcome = ReadOutcome(fixture.Workspace);
                check(data.GetProperty("terminal").GetString() == "disconnected"
                    && outcome.GetProperty("terminal").GetString() == "disconnected"
                    && !outcome.TryGetProperty("claim", out _) && !outcome.TryGetProperty("workerAttempt", out _)
                    && Claims(fixture.Workspace) == 0 && worker.Calls == 0,
                    "EOF before opening playback preserves an uncharged disconnected outcome");
                return;
            }

            if (scenario is "open" or "scope" or "wave-too-large" or "live-grant-at-open" or "live-grant-after-byte"
                or "speech-expiry-during-live-check" or "rig-too-large")
            {
                var response = await client.Send("open", request: scenario == "open" ? fixture.AlternateOpen : fixture.Open);
                var expected = scenario switch
                {
                    "open" => "exact protected buffered open request",
                    "scope" => "current speech-analysis rights",
                    "live-grant-at-open" or "live-grant-after-byte" => "Host reference hash changed",
                    "speech-expiry-during-live-check" => "performance source authorization expired",
                    _ => "size is outside its verified byte bounds"
                };
                await Reject(serving, expected, token);
                var outcome = ReadOutcome(fixture.Workspace);
                check(response is null && worker.Calls == 0
                    && outcome.GetProperty("terminal").GetString() == "failed"
                    && (!outcome.TryGetProperty("workerAttempt", out var attempt) || attempt.ValueKind == JsonValueKind.Null)
                    && Claims(fixture.Workspace) == 0 && readWaves == (scenario == "live-grant-after-byte" ? 1 : 0)
                    && openedWaves == (scenario is "open" or "scope" or "rig-too-large" ? 0 : 1) && readRig == 0
                    && (scenario != "speech-expiry-during-live-check" || finalDecisionRead),
                    "rejected " + scenario + " closes the pipe without starting inference or consuming an allowance");
                return;
            }

            var open = await client.Require("open", request: fixture.Open);
            if (scenario == "cancel-reservation")
            {
                using var releaseRead = new ManualResetEventSlim();
                var hashingClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var hashes = 0;
                Volatile.Write(ref afterWaveRead, () =>
                {
                    if (Interlocked.Increment(ref hashes) != 1) return;
                    hashingClaim.TrySetResult();
                    releaseRead.Wait(token);
                });
                worker.AllowReservation();
                try
                {
                    await hashingClaim.Task.WaitAsync(token);
                    check(Status(await client.Require("cancel")) == "accepted", "the active actor can cancel while the claim's WAV is being hashed");
                }
                finally { releaseRead.Set(); }
                await worker.Stopping.WaitAsync(token);
                worker.AllowRetirement();
                var result = await serving.WaitAsync(token);
                AssertTerminal(result, fixture, worker, "canceled", 0, 0, 0, check);
                check(Claims(fixture.Workspace) == 0 && hashes == 1,
                    "a canceled reservation retires without accepting the rest of the WAV or publishing an attempt claim");
                return;
            }
            var info = Data(open).GetProperty("info");
            var input = worker.Input!;
            check(Status(open) == "accepted" && worker.Calls == 1 && worker.ProviderSamples == 1_600
                && info.GetProperty("rigFingerprint").GetString() == RigFingerprint
                && info.GetProperty("clock").Deserialize<Clock>(Workspace.Json) == Clock
                && info.GetProperty("ticket").Deserialize<BufferedPerformanceTicket>(Workspace.Json) == Ticket
                && info.GetProperty("channels").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["jaw"])
                && input.Wav == fixture.Speech.Wav && input.InstallationRef == fixture.Speech.Installation
                && input.Authorization == fixture.Speech.Authorization && input.Terms == fixture.Speech.Terms
                && input.Map == fixture.Speech.Map && input.Clock == Clock
                && input.PlayableStart == new Tick(Trim) && input.PlayableEnd == new Tick(Trim + Duration)
                && Claims(fixture.Workspace) == 1,
                "exact protected open reserves one inferred attempt and selects the approved take, interval, installation, mapping and rig");

            if (stopStatus == "before-launch")
            {
                check(Status(await client.Require("cancel")) == "accepted", "the owner can cancel before the admitted worker launches");
                await worker.Stopping.WaitAsync(token);
                worker.AllowRetirement();
                var result = await serving.WaitAsync(token);
                AssertTerminal(result, fixture, worker, "canceled", 0, 0, 0, check);
                check(!ReadOutcome(fixture.Workspace).TryGetProperty("nativeStop", out _),
                    "an accepted cancellation before native launch leaves no cooperative proof");
                return;
            }

            check(Samples(await client.Require("read-audio", frames: Block)).Length == 0,
                "provider packets cannot authorize audio before the game pushes samples");
            check(Status(await client.Require("push-audio", sequence: 0, position: 0, frames: Block)) == "accepted",
                "current actor queues the first block");
            var first = await client.ReadAudio();
            if (scenario != "refill")
            {
                var atStart = await client.Require("present", position: 0);
                var firstObserved = await client.Require("present", position: 401);
                check(first.SequenceEqual(Playable[..Block]) && Pose(atStart, "Applied", .15f)
                    && Pose(firstObserved, "Applied", .3f),
                    "the pipe plays the exact trimmed PCM and maps callback samples at master ticks across the negative preroll");
            }

            if (scenario == "interruption")
            {
                var issued = Reservation(fixture.Workspace, input.Wav);
                hostStop!.Cancel();
                await worker.Stopping.WaitAsync(token);
                check(!serving.IsCompleted && !worker.Retired, "host interruption waits for owned worker retirement");
                var occupied = failOutcomeWrite ? OccupyPrivateOutcome(fixture.Workspace) : null;
                worker.AllowRetirement();
                OperationCanceledException? interrupted = null;
                try { _ = await serving.WaitAsync(token); }
                catch (OperationCanceledException error) when (!token.IsCancellationRequested) { interrupted = error; }
                if (occupied is not null)
                {
                    check(interrupted is not null && PreservedOutcomeWriteFailure(interrupted, occupied)
                        && Reservation(fixture.Workspace, input.Wav) == issued && worker.Retired && worker.AudioCleared,
                        "outcome publication failure preserves interruption and attaches bounded storage diagnostics after retirement");
                    return;
                }
                var outcome = ReadOutcome(fixture.Workspace);
                check(interrupted is not null && outcome.GetProperty("terminal").GetString() == "interrupted"
                    && outcome.GetProperty("workerAttempt").GetString() == input.Attempt
                    && outcome.GetProperty("claim").Deserialize<FileIdentity>(Workspace.Json) == issued
                    && Reservation(fixture.Workspace, input.Wav) == issued
                    && Progress(outcome) == new BufferedPerformanceProgress(new Tick(Block), new Tick(Block), new Tick(401))
                    && worker.Retired && worker.AudioCleared,
                    "host interruption retains its original cancellation and exact charged reservation after retirement");
                return;
            }
            if (scenario is "cancel" or "claim-cancel" or "disconnect" or "claim-disconnect" || stopStatus is not null)
            {
                var disconnected = scenario is "disconnect" or "claim-disconnect";
                var changedClaim = scenario is "claim-cancel" or "cooperative-claim-cancel" ? worker.ChangeReservation() : null;
                if (disconnected) client.Dispose();
                else
                {
                    check(Status(await client.Require("cancel", ticket: Ticket with { Generation = Ticket.Generation - 1 })) == "stale",
                        "only the selected actor generation can cancel this line");
                    check(!worker.CooperativeStopRequested && !worker.HardStopRequested,
                        "a foreign ticket cannot signal either native stop path");
                    if (changedClaim is null)
                        check(Status(await client.Require("cancel")) == "accepted", "a charged active actor receives its cancellation acknowledgement promptly");
                    else
                    {
                        var replyWithheld = false;
                        try { replyWithheld = await client.Send("cancel") is null; }
                        catch (IOException) { replyWithheld = true; }
                        check(replyWithheld, "a changed charged reservation withholds the cancel acknowledgement");
                    }
                }
                await worker.Stopping.WaitAsync(token);
                check(!serving.IsCompleted && !worker.Retired,
                    "stream completion waits for its owned resources to retire after cancellation or EOF");
                if (stopStatus is not null)
                    check(changedClaim is null
                            ? worker.CooperativeStopRequested && !worker.HardStopRequested
                            : worker.HardStopRequested && !worker.CooperativeStopRequested,
                        "only the accepted ticket with an unchanged charged claim opens the cooperative stop window");
                if (scenario == "cooperative-hard-cancel")
                {
                    hostStop!.Cancel();
                    worker.AllowRetirement();
                    try { _ = await serving.WaitAsync(token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        var interrupted = ReadOutcome(fixture.Workspace);
                        check(interrupted.GetProperty("terminal").GetString() == "interrupted"
                            && !interrupted.TryGetProperty("nativeStop", out _) && worker.AudioCleared,
                            "hard cancellation during the stop window leaves no cooperative proof");
                        return;
                    }
                    check(false, "hard cancellation overrides an accepted cooperative stop");
                    return;
                }
                if (scenario == "claim-disconnect") changedClaim = worker.ChangeReservation(replaceFile: true);
                worker.AllowRetirement();
                if (changedClaim is not null)
                {
                    await CheckFailedReservation(changedClaim, new(new Tick(Block), new Tick(Block), new Tick(401)), 0,
                        disconnected ? "a charged EOF with a replaced reservation cannot publish a successful disconnected outcome"
                            : "cancel stops the worker promptly and preserves its changed charged reservation and failed outcome");
                    return;
                }
                if (stopStatus == "completed-packets")
                {
                    try { _ = await serving.WaitAsync(token); }
                    catch (IOException error) when (error.Message.Contains("contradicts cooperative stop", StringComparison.Ordinal))
                    {
                        var failedStop = ReadOutcome(fixture.Workspace);
                        check(failedStop.GetProperty("terminal").GetString() == "failed"
                            && !failedStop.TryGetProperty("nativeStop", out _) && worker.AudioCleared,
                            "completed callback packets prevent a cooperative claim after an accepted cancellation");
                        return;
                    }
                    check(false, "cooperative stop rejects contradictory callback completion");
                    return;
                }
                var terminal = await serving.WaitAsync(token);
                AssertTerminal(terminal, fixture, worker, disconnected ? "disconnected" : "canceled", Block, Block, 401, check);
                if (stopStatus is not null)
                {
                    var stop = ReadOutcome(fixture.Workspace).GetProperty("nativeStop");
                    check(stop.GetProperty("guardianJobId").GetString() == GuardianJobId
                        && stop.GetProperty("disposition").GetString() == (stopStatus == "canceled" ? "cooperative" : "forced-retirement"),
                        "the live outcome distinguishes actual cooperative proof from the bounded forced fallback");
                }
                return;
            }

            check(Status(await client.Require("push-audio", sequence: 1, position: Block, frames: Block)) == "accepted",
                "the current actor queues its next exact block");
            if (scenario == "backpressure")
            {
                var issued = Reservation(fixture.Workspace, input.Wav);
                worker.PublishPackets();
                await worker.ReadSecondPacket.WaitAsync(token);
                check(!worker.ReadFullWatermark.IsCompleted,
                    "the idle game leaves more completed callback frames than the negotiated queue can hold");
                worker.Fail();
                await worker.Stopping.WaitAsync(token);
                check(!serving.IsCompleted && !worker.Retired,
                    "the protected operation waits for retirement even when provider failure follows backpressure");
                var occupied = failOutcomeWrite ? OccupyPrivateOutcome(fixture.Workspace) : null;
                worker.AllowRetirement();
                // No new game command can drain the saturated callback queue before the pipe retires.
                check(await client.Ended(), "worker failure interrupts an idle pipe with a saturated callback queue");
                var providerFailure = await Reject(serving, "Synthetic provider failure under backpressure", token);
                if (occupied is not null)
                {
                    check(PreservedOutcomeWriteFailure(providerFailure, occupied)
                        && Reservation(fixture.Workspace, input.Wav) == issued && worker.Retired && worker.AudioCleared,
                        "outcome publication failure preserves the worker error and attaches bounded storage diagnostics after retirement");
                    return;
                }
                var outcome = ReadOutcome(fixture.Workspace);
                check(outcome.GetProperty("terminal").GetString() == "failed" && worker.Retired && worker.AudioCleared
                    && outcome.GetProperty("claim").Deserialize<FileIdentity>(Workspace.Json) == issued
                    && Reservation(fixture.Workspace, input.Wav) == issued
                    && Progress(outcome) == new BufferedPerformanceProgress(new Tick(2 * Block), new Tick(Block), new Tick(401)),
                    "worker failure under backpressure retains its exact charged reservation and progress after retirement");
                var attempt = Directory.EnumerateDirectories(fixture.Workspace.Resolve("state/audio2face/live")).Single();
                if (OperatingSystem.IsWindows())
                    PrivateAttemptAclFixtures.Check(attempt, check, "started.json", "outcome.json");
                else
                {
                    var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    check(File.GetUnixFileMode(Path.GetDirectoryName(attempt)!) != privateMode
                        && File.GetUnixFileMode(attempt) == privateMode,
                        "the live receipt has an owner-only attempt even under a shared Unix evidence parent");
                }
                return;
            }
            if (scenario is "terms" or "admission" or "oversize" or "policy")
            {
                await RevokeAuthority(scenario, client, serving, fixture, worker, token, check);
                return;
            }

            check(Samples(await client.Require("read-audio", frames: Block)).Length == 0
                && Status(await client.Require("close")) == "rejected",
                "a queued block and future provider packets cannot advance playback or close before the verified PCM watermark");
            check(Status(await client.Require("push-audio", sequence: 2, position: 2 * Block, frames: Block)) == "accepted"
                && Data(await client.Require("flush")).GetProperty("end").GetString() == "2400",
                "flushing declares the fully queued take without assigning facial coverage");

            worker.FinishPackets();
            worker.AllowRetirement();
            if (scenario == "eos")
            {
                check(await client.Ended(), "the pipe closes when the real callback decoder rejects the final packet");
                await Reject(serving, "does not match its observed packet counts", token);
                var outcome = ReadOutcome(fixture.Workspace);
                check(outcome.GetProperty("terminal").GetString() == "failed" && worker.Retired && worker.AudioCleared
                    && worker.ClosedVerifications == 1
                    && outcome.GetProperty("workerAttempt").GetString() == input.Attempt
                    && Progress(outcome) == new BufferedPerformanceProgress(new Tick(Duration), new Tick(Block), new Tick(401)),
                    "a malformed native EOS retains exact delivered progress and a retired failed attempt with no successful terminal");
                return;
            }

            var second = await client.ReadAudio();
            var midTwo = default(JsonElement);
            if (scenario == "refill")
            {
                midTwo = await client.Require("present", position: 1200);
                check(first.Length + second.Length == 1600 && Pose(midTwo, "Applied", .35f),
                    "the first presentation drains the three-slot queue and delivers the measured tick 1200 pose without an interim underrun");
            }
            var third = await client.ReadAudio();
            if (scenario != "refill")
            {
                var midOne = await client.Require("present", position: 800);
                check(Pose(midOne, "Applied", .5f), "the normal playback cursor presents the measured tick 800 pose");
                midTwo = await client.Require("present", position: 1200);
            }
            var midThree = await client.Require("present", position: 1601);
            var last = await client.Require("present", position: 2000);
            var end = await client.Require("present", position: Duration);
            check(first.Concat(second).Concat(third).SequenceEqual(Playable)
                && Pose(midTwo, "Applied", .35f)
                && Pose(midThree, "Applied", .25f) && Pose(last, "Applied", .2f)
                && Pose(end, "Ended", .1f),
                "every selected PCM sample and all provider face keys survive the pipe, with a neutral pose at the verified end");
            if (scenario == "claim-closure")
            {
                var originalClaim = worker.ChangeReservation();
                var replyWithheld = false;
                try { replyWithheld = await client.Send("close") is null; }
                catch (IOException) { replyWithheld = true; }
                check(replyWithheld, "changing the original reservation withholds the close acknowledgement");
                await CheckFailedReservation(originalClaim, new(new Tick(Duration), new Tick(Duration), new Tick(Duration)), 1,
                    "complete playback with a changed reservation leaves a charged failed attempt");
                return;
            }
            check(Status(await client.Require("close")) == "accepted" && await client.Ended(),
                "verified EOS and full presentation close the current user's pipe cleanly");
            if (scenario == "claim-publication")
            {
                var outcome = await replyWritten.Task.WaitAsync(token);
                check(outcome.Terminal == "closed" && !Directory.EnumerateFiles(fixture.Workspace.Resolve("state/audio2face/live"),
                    "outcome.json", SearchOption.AllDirectories).Any(), "the real close acknowledgement precedes publication");
                var originalClaim = worker.ChangeReservation(replaceFile: true);
                allowPublication.TrySetResult();
                await CheckFailedReservation(originalClaim, new(new Tick(Duration), new Tick(Duration), new Tick(Duration)), 1,
                    "a reservation replacement after the accepted close cannot publish successful evidence");
                return;
            }
            AssertTerminal(await serving.WaitAsync(token), fixture, worker, "closed", Duration, Duration, Duration, check);
        }
        finally
        {
            allowPublication.TrySetResult();
            worker.AllowRetirement();
            timeout.Cancel();
            try { await serving; }
            catch when (serving.IsCompleted) { }
        }
    }

    static async Task RawEndpoint(Action<bool, string> check)
    {
        const int masterRate = 16_000, providerRate = 48_000, masterSamples = 1_600, providerSamples = 4_800, block = 400;
        var clock = new Clock(masterRate, new Tick(masterSamples));
        var map = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "JawOpen", "jaw", .1)]);
        var fixtureFile = new FileIdentity("synthetic", Build);
        var installation = new SpeechInstallation("bubo-audio2face-installation/v1", "fixture", "fixture", "regression", "fixture",
            "fixture", fixtureFile, fixtureFile, [], providerRate);
        var input = new SpeechNativeInput("fixture", installation, fixtureFile, fixtureFile, fixtureFile, fixtureFile, fixtureFile,
            map, clock, new(0), clock.Length, 1);
        var limits = new LivePerformanceLimits(masterRate, 1, masterSamples, block, 16, 100, 200, 1, 2, masterSamples,
            TimeSpan.FromSeconds(10), LiveUnderrun.HoldThenRelease);
        foreach (var (firstSample, finalSample) in new[] { (0, providerSamples - 1), (0, providerSamples), (1, providerSamples), (800, providerSamples) })
        {
            using var retirement = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var publishEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var samples = Enumerable.Repeat(.25f, masterSamples).ToArray();
            var header = Bytes(writer =>
            {
                writer.Write("BUBOAFS1"u8);
                writer.Write(providerRate);
                writer.Write(60);
                writer.Write(1);
                writer.Write(providerSamples);
                writer.Write(1);
                writer.Write((byte)0);
                writer.Write((byte)7);
                writer.Write("JawOpen"u8);
            });
            var skippedFrames = firstSample / 800;
            var frameCount = 6 - skippedFrames;
            var callbacks = Bytes(writer =>
            {
                writer.Write("BUBOAFB1"u8);
                writer.Write(0);
                writer.Write(providerSamples);
                writer.Write(frameCount);
                for (var index = 0; index < frameCount; index++)
                {
                    writer.Write(index == 0 ? (long)firstSample : (index + skippedFrames) * 800L);
                    writer.Write(index == frameCount - 1 ? (long)finalSample : (index + skippedFrames + 1) * 800L);
                    writer.Write(.25f);
                }
            });
            var complete = Bytes(writer =>
            {
                writer.Write("BUBOAFC1"u8);
                writer.Write(1);
                writer.Write(frameCount);
                writer.Write(providerSamples);
            });
            async Task<byte[]?> Read(Audio2FacePacketKind kind, int sequence, CancellationToken token)
            {
                if (kind == Audio2FacePacketKind.Open) return header;
                if (kind == Audio2FacePacketKind.Frames) return sequence == 0 ? callbacks : null;
                await publishEnd.Task.WaitAsync(token);
                return complete;
            }
            var worker = new Audio2FaceLiveWorker(new DecodedWave(masterRate, 1, masterSamples, samples), providerSamples,
                "fixture", Task.CompletedTask, Read, (batches, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (batches != 1) throw new InvalidOperationException("The fixture returned a different packet count.");
                    return Task.CompletedTask;
                });
            var source = new Audio2FacePacketSource(worker, input, ["jaw"], [.1f], 16, retirement);
            if (firstSample > 0)
            {
                using var openPacket = new MemoryStream(header);
                var converter = Audio2FaceStreamDecoder.Open(openPacket, clock, providerRate, providerSamples, map);
                using var batchPacket = new MemoryStream(callbacks);
                var converted = converter.ReadBatch(batchPacket);
                check(converted.Frames[0].Tick == new Tick(Timeline.Convert(firstSample, providerRate, masterRate))
                    && converter.FirstCallback == firstSample
                    && (firstSample != 1 || converted.Frames[0].Tick == new Tick(0)),
                    "general callback conversion preserves the raw start even when positive sample one rounds to master zero");
                await Reject(source.Completion, "coverage from provider sample zero", timeout.Token);
                check(!publishEnd.Task.IsCompleted,
                    "live acceptance refuses the first packet without waiting for completion: provider sample " + firstSample);
                continue;
            }
            using var live = new InferredPerformanceTransport(Ticket, clock, RigFingerprint, ["jaw"], [.1f], samples, limits,
                DateTimeOffset.UtcNow.AddSeconds(5), source);
            for (var start = 0; start < masterSamples; start += block)
                _ = live.PushAudio(Ticket, start / block, new Tick(start), block);
            _ = live.Flush(Ticket);
            var audio = new float[block];
            var delivered = 0;
            for (var index = 0; index < 4; index++) delivered += live.ReadForPlayback(Ticket, audio);
            check(delivered == masterSamples - 1 && live.ReadForPlayback(Ticket, audio) == 0,
                "the last mastered PCM sample remains withheld until raw provider EOF is checked");
            check(Timeline.Convert(finalSample, providerRate, masterRate) == masterSamples,
                "4799 and 4800 provider samples round to the same 1600-tick playback endpoint");

            publishEnd.TrySetResult();
            if (finalSample < providerSamples)
            {
                await Reject(source.Completion, "approved playable endpoint", timeout.Token);
                try
                {
                    _ = live.ReadForPlayback(Ticket, audio);
                    check(false, "a shortened provider stream cannot make its final PCM sample available");
                }
                catch (IOException)
                {
                    check(live.Progress().HandedToPlayback == new Tick(masterSamples - 1) && !live.Close(Ticket),
                        "one provider sample short retires playback without delivering its final PCM or closing successfully");
                }
            }
            else
            {
                await source.Completion.WaitAsync(timeout.Token);
                check(live.ReadForPlayback(Ticket, audio) == 1 && audio[0] == .25f
                    && live.Present(Ticket, clock.Length, new float[1]) == LivePoseResult.Ended && live.Close(Ticket),
                    "an exactly covered raw EOF releases the final PCM sample and closes at its approved endpoint");
            }
        }
    }

    static async Task RevokeAuthority(string scenario, Client client, Task serving, Fixture fixture,
        CallbackFixture worker, CancellationToken token, Action<bool, string> check)
    {
        // The next callback packet is already validated and queued before authority is removed.
        worker.PublishPackets();
        await worker.ReadFullWatermark.WaitAsync(token);
        var workspace = fixture.Workspace;
        var revoked = scenario switch { "terms" => fixture.Speech.Terms, "policy" => fixture.Policy, _ => fixture.Admission };
        var file = workspace.Resolve(revoked.Path);
        var substitute = file + ".substitute";
        if (scenario == "oversize")
        {
            using var replacement = File.Create(substitute);
            replacement.SetLength(1L << 21);
        }
        if (scenario == "policy") File.WriteAllText(substitute, "{\"fixture\":\"withdrawn LOCAL policy\"}");
        check(workspace.HashProjectFile(revoked.Path) == revoked.Sha256,
            "the live fixture removes an exact current decision after its first private PCM reply");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (scenario is "oversize" or "policy") File.Move(substitute, file, overwrite: true);
                else File.Delete(file);
                break;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 32)
            {
                await Task.Delay(10, token);
            }
        }

        // A command checks terms, and an idle session must notice withdrawn admission on its own.
        var withheld = scenario == "admission" ? await client.Ended() : await client.NoAudioReply();
        await worker.Stopping.WaitAsync(token);
        check(withheld && !serving.IsCompleted && !worker.Retired,
            "removing the live " + scenario + " closes the pipe before another PCM reply and cancels the active owner");
        worker.AllowRetirement();
        var reason = scenario switch { "oversize" => "byte bound", "policy" => "Host reference hash changed", _ => "Host reference is missing" };
        try { await Reject(serving, reason, token); }
        catch (FileNotFoundException error) when (scenario is "terms" or "admission" && error.FileName == file) { }
        var outcome = ReadOutcome(workspace);
        check(outcome.GetProperty("terminal").GetString() == "failed"
            && Progress(outcome) == new BufferedPerformanceProgress(new Tick(2 * Block), new Tick(Block), new Tick(401))
            && outcome.GetProperty("workerAttempt").GetString() == worker.Input!.Attempt
            && worker.Retired && worker.AudioCleared && Claims(workspace) == 1,
            "removing the live " + scenario + " preserves the exact failed attempt and releases the owner and retained audio");
    }

    static async Task<InvalidOperationException> Reject(Task action, string message, CancellationToken token)
    {
        try { await action.WaitAsync(token); }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return error; }
        throw new InvalidOperationException("Expected protected stream rejection: " + message);
    }

    static void AssertTerminal(PerformanceExecution<object> result, Fixture fixture, CallbackFixture worker,
        string expected, int queued, int delivered, int presented, Action<bool, string> check)
    {
        var data = JsonSerializer.SerializeToElement(result.Data, Workspace.Json);
        var receipt = data.GetProperty("evidence").Deserialize<FileIdentity>(Workspace.Json)!;
        var outcome = ReadOutcome(fixture.Workspace);
        var started = outcome.GetProperty("started").Deserialize<FileIdentity>(Workspace.Json)!;
        using var start = JsonDocument.Parse(File.ReadAllBytes(fixture.Workspace.Resolve(started.Path)));
        var hasClaim = outcome.TryGetProperty("claim", out var retainedClaim);
        var bindingMatches = Claims(fixture.Workspace) switch
        {
            1 => hasClaim && retainedClaim.Deserialize<FileIdentity>(Workspace.Json) == Reservation(fixture.Workspace, fixture.Speech.Wav),
            0 => expected == "canceled" && !hasClaim,
            _ => false
        };
        check(result.RequestSha256 == fixture.Request.Sha256
            && data.GetProperty("stage").GetString() == "inferred-session-ended"
            && data.GetProperty("profile").GetString() == Profile
            && !data.GetProperty("qualified").GetBoolean() && !data.TryGetProperty("claim", out _) && bindingMatches
            && data.GetProperty("terminal").GetString() == expected && outcome.GetProperty("terminal").GetString() == expected
            && Progress(outcome) == new BufferedPerformanceProgress(new Tick(queued), new Tick(delivered), new Tick(presented))
            && outcome.GetProperty("workerAttempt").GetString() == worker.Input!.Attempt
            && fixture.Workspace.HashProjectFile(receipt.Path) == receipt.Sha256
            && fixture.Workspace.HashProjectFile(started.Path) == started.Sha256
            && start.RootElement.GetProperty("open").Deserialize<FileIdentity>(Workspace.Json) == fixture.Open
            && worker.Retired && worker.AudioCleared && worker.ClosedVerifications == (expected == "closed" ? 1 : 0),
            "the " + expected + " inferred fixture binds exact request and progress, retires owned work and leaves no model qualification");
    }

    static string OccupyPrivateOutcome(Workspace workspace)
    {
        var attempt = Directory.GetDirectories(workspace.Resolve("state/audio2face/live")).Single();
        var file = Path.Combine(attempt, "outcome.json");
        using var stream = new FileStream(file, FileMode.CreateNew);
        using var writer = new StreamWriter(stream);
        writer.Write(OutcomeCollisionMarker);
        return file;
    }

    static bool PreservedOutcomeWriteFailure(Exception original, string occupied) =>
        original.Data[PerformanceService.LiveOutcomeWriteDiagnostic] is string { Length: > 0 and <= 512 } diagnostic
            && diagnostic.StartsWith("IOException", StringComparison.Ordinal)
            && File.ReadAllText(occupied) == OutcomeCollisionMarker;

    static JsonElement ReadOutcome(Workspace workspace)
    {
        var path = Directory.EnumerateFiles(workspace.Resolve("state/audio2face/live"), "outcome.json", SearchOption.AllDirectories).Single();
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    static int Claims(Workspace workspace)
    {
        var folder = workspace.Resolve("media/model-to-performance/audio2face");
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "claim-*.json", SearchOption.AllDirectories).Count() : 0;
    }

    static FileIdentity Reservation(Workspace workspace, FileIdentity wav)
    {
        var folder = workspace.Resolve("media/model-to-performance/audio2face/" + wav.Sha256);
        var claim = Directory.GetFiles(folder, "claim-*.json").Single();
        return new FileIdentity(Path.GetRelativePath(workspace.Root, claim).Replace('\\', '/'), Workspace.Hash(claim));
    }

    static BufferedPerformanceProgress? Progress(JsonElement data) =>
        data.GetProperty("progress").Deserialize<BufferedPerformanceProgress>(Workspace.Json);
    static string? Status(JsonElement response) => response.GetProperty("status").GetString();
    static JsonElement Data(JsonElement response) => response.GetProperty("data");
    static float[] Samples(JsonElement response) => Data(response).GetProperty("samples").EnumerateArray().Select(sample => sample.GetSingle()).ToArray();
    static bool Pose(JsonElement response, string pose, float value) => Status(response) == "accepted"
        && Data(response).GetProperty("pose").GetString() == pose
        && Math.Abs(Data(response).GetProperty("values")[0].GetSingle() - value) < 1e-6f;

    sealed record Fixture(Workspace Workspace, HostExecutionContext Context, FileIdentity Request, FileIdentity Open,
        FileIdentity AlternateOpen, FileIdentity Admission, SpeechRequest Speech, FileIdentity Policy);

    static Fixture Prepare(string root, string endpoint, string scenario, Func<string, Stream> openWave,
        Func<string, Stream>? openMetadata = null, DateTimeOffset? sourceExpiry = null)
    {
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var workspace = new Workspace(root);
        var references = new List<object>();
        FileIdentity SaveBytes(string path, string kind, byte[] bytes)
        {
            File.WriteAllBytes(workspace.Resolve(path), bytes);
            var identity = new FileIdentity(path, workspace.HashProjectFile(path));
            references.Add(new { path, identity.Sha256, kind });
            return identity;
        }
        FileIdentity Save<T>(string name, string kind, T record) =>
            SaveBytes("inputs/" + name + ".json", kind, PerformanceJson.Encode(record));

        var policy = Save("media", "policy", new { fixture = "synthetic CPU callback packets" });
        var wav = SaveBytes("inputs/line.wav", "input", Wave());
        var expiry = DateTimeOffset.UtcNow.AddMinutes(3);
        var authorization = Save("authorization", "rights", new InputAuthorization(
            "bubo-performance-input-authorization/v1", TaskId, "model-to-performance",
            scenario == "scope" ? "speech-animation" : "speech-analysis", wav, sourceExpiry ?? expiry, true));
        var payload = new FileIdentity("local-tools/inert", Build);
        var installation = Save("installation", "input", new SpeechInstallation("bubo-audio2face-installation/v1",
            "1ca0f02535ed774f5dbcd724a31cd486368dc783", "fixture", "regression", "test-model", "local-tools",
            payload, payload, [], ProviderRate));
        var terms = Save("terms", "rights", new SpeechTerms("bubo-audio2face-terms/v1", TaskId,
            "local-audio2face-inference", installation, "test-model", expiry, true, 1));
        var map = Save("map", "input", new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "JawOpen", "jaw", .1, .5)]));
        var rigBytes = PerformanceJson.Encode(new Rig("bubo-face-rig/v1", RigFingerprint,
            [new("jaw", "articulation", new("shapeKeyWeight", "Face", "Jaw"), .1, 0, 1)]));
        if (scenario == "rig-too-large")
        {
            var originalLength = rigBytes.Length;
            Array.Resize(ref rigBytes, 1_048_577);
            rigBytes.AsSpan(originalLength).Fill((byte)' ');
        }
        var rig = SaveBytes("inputs/rig.json", "input", rigBytes);
        var speech = new SpeechRequest(wav, authorization, installation, terms, map, Clock, new(Trim), new(Trim + Duration));
        var admission = Save("admission", "rights", new Audio2FaceLiveAdmission("bubo-audio2face-live-admission/v1", TaskId,
            "model-to-performance-audio2face-live", true, expiry, speech, rig));
        var narrowQueue = scenario is "backpressure" or "refill";
        if (narrowQueue)
        {
            var parent = Directory.CreateDirectory(workspace.Resolve("state/audio2face/live"));
            if (OperatingSystem.IsWindows()) PrivateAttemptAclFixtures.Share(parent);
            else File.SetUnixFileMode(parent.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        var limits = new LivePerformanceLimits(Rate, 1, Duration, Block, narrowQueue ? 3 : 16, narrowQueue ? 399 : 100, 400, 400, 400, Duration,
            TimeSpan.FromSeconds(20), LiveUnderrun.HoldThenRelease);
        var selection = new Audio2FaceLiveOpen("bubo-audio2face-live-open/v1", true, Ticket, speech, rig, admission, limits);
        var open = Save("open", "input", selection);
        var alternate = Save("alternate-open", "input", selection with { Ticket = Ticket with { Generation = 8 } });
        var request = Save("request", "input", new PerformanceRequest("bubo-performance-request/v1", "inferred-stream", "stream",
            Stream: new(true, open, endpoint) { Profile = scenario == "profile" ? "unregistered-profile" : Profile }));

        File.WriteAllBytes(workspace.Resolve("context.json"), PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task = TaskId,
            roots = new { state = "state", staging = "staging", mediaState = "media", tools = new[] { "local-tools" },
                inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = Build, registrySha256 = Build },
                libraries = Array.Empty<string>() },
            references, tools = Array.Empty<object>(),
            budgets = new { timeoutSeconds = 20, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = false }
        }));
        var verification = new HostExecutionContext.ReferenceVerification(PcmWave.MaximumBytes,
            path => path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? openWave(path) : openMetadata?.Invoke(path) ?? File.OpenRead(path),
            reference => reference.Kind == "input" && reference.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
        var context = HostExecutionContext.Load(root, "context.json", verification, default);
        return new(new Workspace(root, context), context, request, open, alternate, admission, speech, policy);
    }

    static void CheckWaveAdmissionCancellation(string root, Action<bool, string> check)
    {
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        var fixture = Prepare(root, BufferedPerformancePipe.CreateEndpoint(), "wave-cancel", path =>
            new ObservedWave(path, () => { reads++; cancellation.Cancel(); }));
        using (var file = File.OpenWrite(fixture.Workspace.Resolve(fixture.Speech.Wav.Path)))
            file.SetLength(256 * 1024);
        try
        {
            fixture.Context.VerifyBoundedReference(fixture.Speech.Wav.Path, "input", fixture.Speech.Wav.Sha256,
                PcmWave.MaximumBytes, cancellation.Token, minimumBytes: 44);
            check(false, "WAV hashing must stop immediately on cancellation");
        }
        catch (OperationCanceledException)
        {
            check(reads == 1, "cancellation during the first WAV read prevents further hashing or digest acceptance");
        }
    }

    sealed class ObservedWave(string path, Action read, int maximumRead = int.MaxValue)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer[..Math.Min(maximumRead, buffer.Length)]);
            read();
            return count;
        }
    }

    sealed class AuthorityClock(DateTimeOffset utcNow) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    sealed class Client(string endpoint, CancellationToken cancellation) : IDisposable
    {
        readonly NamedPipeClientStream pipe = new(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        StreamReader? reader;

        public async Task Connect()
        {
            await pipe.ConnectAsync(cancellation);
            reader = new StreamReader(pipe, leaveOpen: true);
        }

        public async Task<JsonElement?> Send(string operation, FileIdentity? request = null, BufferedPerformanceTicket? ticket = null,
            long? sequence = null, long? position = null, int? frames = null)
        {
            Tick? at = position is long tick ? new Tick(tick) : null;
            var command = PerformanceJson.Encode(new { schemaVersion = "bubo-buffered-live-command/v1", operation,
                request, ticket = request is null ? ticket ?? Ticket : null, sequence, position = at, frames }, indented: false);
            await pipe.WriteAsync(command, cancellation);
            await pipe.WriteAsync("\n"u8.ToArray(), cancellation);
            var line = await reader!.ReadLineAsync(cancellation);
            if (line is null) return null;
            using var json = JsonDocument.Parse(line);
            return json.RootElement.Clone();
        }

        public async Task<JsonElement> Require(string operation, FileIdentity? request = null, BufferedPerformanceTicket? ticket = null,
            long? sequence = null, long? position = null, int? frames = null) =>
            await Send(operation, request, ticket, sequence, position, frames)
                ?? throw new EndOfStreamException("Inferred fixture disconnected during " + operation + ".");

        public async Task<float[]> ReadAudio()
        {
            var received = new List<float>(Block);
            while (received.Count < Block)
            {
                var samples = Samples(await Require("read-audio", frames: Block - received.Count));
                received.AddRange(samples);
                if (received.Count < Block) await Task.Delay(10, cancellation);
            }
            return received.ToArray();
        }

        public async Task<bool> Ended() => await reader!.ReadLineAsync(cancellation) is null;

        public async Task<bool> NoAudioReply()
        {
            try { return await Send("read-audio", frames: Block) is null; }
            catch (IOException) { return true; }
        }

        public void Dispose()
        {
            reader?.Dispose();
            pipe.Dispose();
        }
    }

    sealed class CallbackFixture(Workspace workspace, bool malformedEnd, bool deferReservation = false,
        string? stopStatus = null) : IPerformanceSpeech
    {
        static readonly long[] Ticks = [-267, 0, 267, 533, 800, 1067, 1333, 1600];
        static readonly float[] Weights = [0f, .1f, .4f, .8f, .5f, .3f, .2f];
        readonly TaskCompletionSource publish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource secondPacket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource fullWatermark = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource retire = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource reservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        float[]? samples;
        int calls, retired, closedVerifications;
        public int Calls => Volatile.Read(ref calls);
        public SpeechNativeInput? Input { get; private set; }
        public int ProviderSamples { get; private set; }
        public bool Retired => Volatile.Read(ref retired) != 0;
        public bool AudioCleared => samples is not null && samples.All(value => value == 0);
        public int ClosedVerifications => Volatile.Read(ref closedVerifications);
        public Task Stopping => stopping.Task;
        public Task ReadSecondPacket => secondPacket.Task;
        public Task ReadFullWatermark => fullWatermark.Task;
        public void PublishPackets() => publish.TrySetResult();
        public void FinishPackets()
        {
            PublishPackets();
            finish.TrySetResult();
        }
        public void AllowRetirement() => retire.TrySetResult();
        public void AllowReservation() => reservation.TrySetResult();
        public void Fail() => finish.TrySetException(new InvalidOperationException("Synthetic provider failure under backpressure."));

        public FileIdentity ChangeReservation(bool replaceFile = false)
        {
            var original = Reservation(workspace, Input!.Wav);
            var file = workspace.Resolve(original.Path);
            if (replaceFile)
            {
                var replacement = file + ".fixture-replacement";
                File.Copy(file, replacement);
                File.AppendAllText(replacement, "\n");
                File.Move(replacement, file, overwrite: true);
            }
            else File.AppendAllText(file, "\n");
            return original;
        }

        public Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation) => throw new InvalidOperationException("Live fixture unexpectedly fell back to offline inference.");

        CancellationToken cooperativeStopToken;
        CancellationToken hardStopToken;
        public bool CooperativeStopRequested => cooperativeStopToken.IsCancellationRequested;
        public bool HardStopRequested => hardStopToken.IsCancellationRequested;

        public Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
            CancellationToken stopRequested, CancellationToken cancellation)
        {
            cooperativeStopToken = stopRequested;
            hardStopToken = cancellation;
            return StartLiveCore(input, revalidate, reserve, cancellation);
        }

        public Audio2FaceLiveWorker StartLive(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation) => StartLiveCore(input, revalidate, reserve, cancellation);

        Audio2FaceLiveWorker StartLiveCore(SpeechNativeInput input, Action revalidate, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation)
        {
            Interlocked.Increment(ref calls);
            Input = input;
            revalidate();
            using var wave = File.OpenRead(workspace.Resolve(input.Wav.Path));
            var decoded = PcmWave.Decode(wave, input.PlayableStart.Value, input.PlayableEnd.Value, cancellation);
            samples = decoded.Samples;
            ProviderSamples = PcmWave.Resample(decoded, input.Installation.SamplingRate, cancellation).Length;
            if (stopStatus is not null)
            {
                var completion = OwnCooperative(reserve, cancellation);
                return new(decoded, ProviderSamples, input.Attempt + "/fixture-packets", completion, ReadPacket, VerifyClosedPackets)
                    { GuardianOutcome = completion, VerifyStoppedPackets = VerifyStoppedPackets };
            }
            return new(decoded, ProviderSamples, input.Attempt + "/fixture-packets", Own(reserve, cancellation), ReadPacket, VerifyClosedPackets);
        }

        void VerifyStoppedPackets(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (stopStatus == "completed-packets")
                throw new IOException("A completed Audio2Face callback stream contradicts cooperative stop.");
        }

        async Task<GpuGuardianOutcome?> OwnCooperative(Func<CancellationToken, Task> reserve, CancellationToken cancellation)
        {
            using var eitherStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, cooperativeStopToken);
            try { await Own(reserve, eitherStop.Token); }
            catch (OperationCanceledException) when (CooperativeStopRequested && !cancellation.IsCancellationRequested)
            {
                if (stopStatus == "before-launch") throw new OperationCanceledException(cooperativeStopToken);
                return new("bubo-gpu-guardian/v1", GuardianJobId,
                    stopStatus == "stop-timeout" ? "stop-timeout" : "canceled", true, null);
            }
            return null;
        }

        Task VerifyClosedPackets(int expectedBatches, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Retired || !fullWatermark.Task.IsCompletedSuccessfully || expectedBatches != 2)
                throw new InvalidOperationException("The closed fixture must own exactly two frame packets.");
            Interlocked.Increment(ref closedVerifications);
            return Task.CompletedTask;
        }

        async Task Own(Func<CancellationToken, Task> reserve, CancellationToken cancellation)
        {
            try
            {
                if (deferReservation) await reservation.Task.WaitAsync(cancellation);
                await reserve(cancellation);
                await finish.Task.WaitAsync(cancellation);
            }
            finally
            {
                stopping.TrySetResult();
                await retire.Task;
                Interlocked.Exchange(ref retired, 1);
            }
        }

        async Task<byte[]?> ReadPacket(Audio2FacePacketKind kind, int sequence, CancellationToken cancellation)
        {
            if (kind == Audio2FacePacketKind.Open)
                return Bytes(writer =>
                {
                    writer.Write("BUBOAFS1"u8);
                    writer.Write(ProviderRate);
                    writer.Write(60);
                    writer.Write(1);
                    writer.Write(ProviderSamples);
                    writer.Write(1);
                    writer.Write((byte)0);
                    writer.Write((byte)7);
                    writer.Write("JawOpen"u8);
                });
            if (kind == Audio2FacePacketKind.Complete)
                return Bytes(writer =>
                {
                    writer.Write("BUBOAFC1"u8);
                    writer.Write(2);
                    writer.Write(Weights.Length - (malformedEnd ? 1 : 0));
                    writer.Write(ProviderSamples);
                });
            if (sequence > 1)
            {
                fullWatermark.TrySetResult();
                return null;
            }
            if (sequence == 1)
            {
                await publish.Task.WaitAsync(cancellation);
                secondPacket.TrySetResult();
            }
            var from = sequence == 0 ? 0 : 3;
            var to = sequence == 0 ? 3 : Weights.Length;
            return Bytes(writer =>
            {
                writer.Write("BUBOAFB1"u8);
                writer.Write(sequence);
                writer.Write(sequence == 0 ? 533 : ProviderSamples);
                writer.Write(to - from);
                for (var index = from; index < to; index++)
                {
                    writer.Write(Ticks[index]);
                    writer.Write(Ticks[index + 1]);
                    writer.Write(Weights[index]);
                }
            });
        }
    }

    static byte[] Wave() => Bytes(writer =>
    {
        float[] wave = [.825f, .875f, .925f, .. Playable, -.925f, -.975f];
        writer.Write("RIFF"u8);
        writer.Write(36 + sizeof(float) * wave.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)3);
        writer.Write((ushort)1);
        writer.Write(Rate);
        writer.Write(Rate * sizeof(float));
        writer.Write((ushort)sizeof(float));
        writer.Write((ushort)32);
        writer.Write("data"u8);
        writer.Write(sizeof(float) * wave.Length);
        foreach (var sample in wave) writer.Write(sample);
    });

    static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) write(writer);
        return stream.ToArray();
    }
}
