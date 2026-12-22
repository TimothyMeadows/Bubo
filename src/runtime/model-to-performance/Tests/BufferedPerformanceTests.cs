using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class BufferedPerformanceTests
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject, string? streamCli)
    {
        InferredPerformanceTests.Run(check, reject);
        var root = Path.Combine(Environment.CurrentDirectory, ".bubo", "buffered-performance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var fixture = new Workspace(root);
        FileIdentity Save<T>(string file, T value, int minimumBytes = 0)
        {
            File.WriteAllBytes(fixture.Resolve(file), PaddedJson(PerformanceJson.Encode(value), minimumBytes));
            return new FileIdentity(file, fixture.HashProjectFile(file));
        }

        var samples = Enumerable.Range(1, 12).Select(index => index / 20f).ToArray();
        var exactPcm = new[] { -.5f, -.25f }.Concat(samples).Append(.9f).ToArray();
        File.WriteAllBytes(fixture.Resolve("inputs/wav.wav"), WriteWave(exactPcm, channels: 1));
        var wav = new FileIdentity("inputs/wav.wav", fixture.HashProjectFile("inputs/wav.wav"));
        var style = Save("inputs/style.json", new { fixture = "buffered-live" });
        var take = new BufferedFaceTake("bubo-buffered-face-take/v1", new string('a', 64),
            new Clock(24_000, new Tick(12)), ["jaw-open"], [.1f],
            [new(new Tick(0), [.1f]), new(new Tick(2), [.4f]), new(new Tick(4), [.8f]),
             new(new Tick(6), [.7f]), new(new Tick(8), [.5f]), new(new Tick(10), [.3f]), new(new Tick(12), [.1f])]);
        var face = Save("inputs/face.json", take);
        var clock = new TestTime();
        var limits = new LivePerformanceLimits(24_000, 1, 8, 4, 4, 2, 2, 1, 2, 20,
            TimeSpan.FromSeconds(10), LiveUnderrun.HoldThenRelease);
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 1);

        BufferedPerformanceAdmission Admit(FileIdentity voice, FileIdentity performance) => new(
            "bubo-buffered-live-admission/v1", "fixture", "model-to-performance-buffered-live",
            true, clock.GetUtcNow().AddSeconds(8), voice, performance, new Tick(2), new Tick(14));
        var approval = Save("inputs/admission.json", Admit(wav, face));
        var request = new BufferedPerformanceOpen("bubo-buffered-live-open/v1", true, ticket, wav, face,
            approval, new Tick(2), new Tick(14), limits);

        (Workspace Workspace, FileIdentity Request, FileIdentity? Launch) Prepare(BufferedPerformanceOpen selection,
            bool includeAdmission = true, string? endpoint = null, long? maxPrivateBytes = null, int timeoutSeconds = 30,
            Func<string, Stream>? openWave = null, FileIdentity? otherInput = null, Func<string, Stream>? openMetadata = null,
            long maximumWaveBytes = PcmWave.MaximumBytes, string? oversizedMetadata = null, string waveKind = "input",
            Audio2FaceLiveOpen? inferred = null, Action<string, Stream>? observeOpened = null)
        {
            var requestRef = inferred is null
                ? Save("inputs/open.json", selection, oversizedMetadata == "open" ? 65_537 : 0)
                : Save("inputs/open-inferred.json", inferred);
            var refs = new List<object>
            {
                new { style.Path, style.Sha256, kind = "policy" },
                new { selection.Wav.Path, selection.Wav.Sha256, kind = waveKind },
                new { selection.Face.Path, selection.Face.Sha256, kind = "input" },
                new { requestRef.Path, requestRef.Sha256, kind = "input" }
            };
            if (includeAdmission) refs.Add(new { selection.Admission.Path, selection.Admission.Sha256, kind = "rights" });
            if (otherInput is not null) refs.Add(new { otherInput.Path, otherInput.Sha256, kind = "input" });
            FileIdentity? launch = null;
            if (endpoint is not null)
            {
                launch = Save("inputs/launch.json", new PerformanceRequest("bubo-performance-request/v1", "buffered-fixture",
                    "stream", Stream: new BufferedStreamRequest(true, requestRef, endpoint) { Profile =
                        inferred is null ? null : PerformanceService.Audio2FaceRegressionBackend }),
                    oversizedMetadata == "dispatch" ? 65_537 : 0);
                refs.Add(new { launch.Path, launch.Sha256, kind = "input" });
            }
            const string contextPath = "host.json";
            var budgets = new Dictionary<string, long> { ["timeoutSeconds"] = timeoutSeconds, ["maxLogBytes"] = 65536 };
            if (maxPrivateBytes is { } memory) budgets["maxPrivateBytes"] = memory;
            _ = Save(contextPath, new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "fixture",
                roots = new { state = "state", staging = "staging", tools = Array.Empty<string>(), inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                policy = new
                {
                    pipeline = "BLENDER", styleSha256 = style.Sha256, libraries = Array.Empty<string>(),
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('b', 64), registrySha256 = new string('c', 64) }
                },
                references = refs, tools = Array.Empty<string>(), budgets,
                permissions = new { promotion = false, provisioning = false }
            });
            var verification = new HostExecutionContext.ReferenceVerification(maximumWaveBytes,
                file => file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                    ? openWave?.Invoke(file) ?? OpenFixtureWave(file) : openMetadata?.Invoke(file) ?? File.OpenRead(file),
                reference => reference.Kind == "input" && reference.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            { VerifyOpenedFile = observeOpened };
            var workspace = new Workspace(root, HostExecutionContext.Load(root, contextPath, verification, default));
            return (workspace, requestRef, launch);
        }

        BufferedPerformanceTransport Open(BufferedPerformanceOpen selection, bool includeAdmission = true, long? maxPrivateBytes = null)
        {
            var inputs = Prepare(selection, includeAdmission, maxPrivateBytes: maxPrivateBytes);
            return BufferedPerformanceTransport.Open(inputs.Workspace, inputs.Request, clock);
        }

        var roleOpens = 0;
        var roleReads = 0;
        Stream ObserveRoleWave(string file)
        {
            roleOpens++;
            return new ObservedFile(file, () => roleReads++);
        }
        var wrongRole = Prepare(request, endpoint: BufferedPerformancePipe.CreateEndpoint(), openWave: ObserveRoleWave,
            waveKind: "rights");
        check(roleOpens > 0 && roleReads > 0, "the registered wrong-role control otherwise participates in generic reference freshness");
        roleOpens = roleReads = 0;
        var attemptRoot = fixture.Resolve("state/buffered-live");
        string[] Attempts() => Directory.Exists(attemptRoot) ? Directory.GetDirectories(attemptRoot).Order(StringComparer.Ordinal).ToArray() : [];
        var priorAttempts = Attempts();
        const string wrongRoleError = "A matching registered host reference is required";
        check(Rejected(() => PerformanceAudioContext.Load(root, wrongRole.Workspace.HostContext!.ContextPath,
            "stream", wrongRole.Launch!.Path, ObserveRoleWave, default), wrongRoleError)
            && roleOpens == 0 && roleReads == 0, "prepared CLI context rejects a WAV registered as rights before opening or reading it");
        check(Rejected(() => BufferedPerformanceTransport.Open(wrongRole.Workspace, wrongRole.Request, clock), wrongRoleError)
            && roleOpens == 0 && roleReads == 0, "public prepared open rejects a wrong WAV role before rescanning registered inputs");
        var wrongRoleService = new PerformanceService(wrongRole.Workspace, wrongRole.Workspace.HostContext!,
            new string('d', 64), null!, null!);
        check(Rejected(() => wrongRoleService.Execute("stream", wrongRole.Launch!.Path, default).GetAwaiter().GetResult(), wrongRoleError)
            && roleOpens == 0 && roleReads == 0 && Attempts().SequenceEqual(priorAttempts),
            "public prepared stream rejects the wrong WAV role before writing a playback session");
        if (streamCli is not null)
            CliRejectsPreparedStart(streamCli, wrongRole.Workspace, wrongRole.Launch!, wrongRoleError,
                "the real protected CLI rejects a wrong WAV role before publishing a playback session", check).GetAwaiter().GetResult();

        var inferredOpenReads = 0;
        var inferred = new Audio2FaceLiveOpen("bubo-audio2face-live-open/v1", true, ticket,
            new SpeechRequest(wav, approval, face, approval, face, take.Clock, new Tick(2), new Tick(14)),
            face, approval, limits);
        var nonLocal = Prepare(request, endpoint: BufferedPerformancePipe.CreateEndpoint(), inferred: inferred,
            openMetadata: path => path == fixture.Resolve("inputs/open-inferred.json")
                ? new ObservedFile(path, () => inferredOpenReads++) : File.OpenRead(path));
        check(inferredOpenReads > 0, "the non-LOCAL control contains a real registered inferred open");
        inferredOpenReads = 0;
        var nonLocalService = new PerformanceService(nonLocal.Workspace, nonLocal.Workspace.HostContext!,
            new string('d', 64), null!, null!);
        check(Rejected(() => nonLocalService.Execute("stream", nonLocal.Launch!.Path, default).GetAwaiter().GetResult(),
                "requires an explicit full-art LOCAL media policy")
            && inferredOpenReads == 0 && !Directory.Exists(fixture.Resolve("state/audio2face/live")),
            "public inferred stream enforces LOCAL policy before reading the open or writing a session");

        static bool Rejected(Action action, string expected)
        {
            try { action(); }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return true; }
            return false;
        }

        reject(() => Open(request with { OptIn = false }), "prepared transport requires explicit opt-in");
        reject(() => Open(request, includeAdmission: false), "prepared transport needs the exact host admission");
        reject(() => Open(request with { PlayableStart = new Tick(1) }), "a revised playable offset needs its own exact authorization");
        RejectsMemory(request, 512 * 1024, "registered JSON packet");
        RejectsMemory(request with { Limits = limits with { Capacity = 72_000 } }, 700_000, "decoded PCM and playback queues");
        var mismatched = Save("inputs/wrong-clock.json", take with { Clock = new Clock(16_000, new Tick(12)) });
        var mismatchAdmission = Save("inputs/wrong-clock-admission.json", Admit(wav, mismatched));
        reject(() => Open(request with { Face = mismatched, Admission = mismatchAdmission }), "prepared transport rejects different face and audio clocks");
        var sparse = Save("inputs/sparse.json", take with { Frames = [take.Frames[0], take.Frames[^1]] });
        var sparseAdmission = Save("inputs/sparse-admission.json", Admit(wav, sparse));
        reject(() => Open(request with { Face = sparse, Admission = sparseAdmission }), "prepared sparse take cannot deadlock during negotiated startup");
        var blockCrossingFace = Save("inputs/sparse-startup-crossing.json", take with
            { Frames = [take.Frames[0], take.Frames[4], take.Frames[^1]] });
        var blockCrossing = request with { Face = blockCrossingFace,
            Admission = Save("inputs/sparse-startup-admission.json", Admit(wav, blockCrossingFace)) };
        reject(() => Open(blockCrossing), "sparse startup must account for the whole PCM block that crosses the first ready face");
        using (var ready = Open(blockCrossing with { Limits = limits with { Capacity = 11 } }))
        {
            check(ready.PushAudio(ticket, 0, new Tick(0), 3).Status == LiveInputResult.Accepted
                && ready.PushAudio(ticket, 1, new Tick(3), 3).Status == LiveInputResult.Accepted
                && ready.ReadForPlayback(ticket, new float[3]) == 0
                && ready.PushAudio(ticket, 2, new Tick(6), 3).Status == LiveInputResult.Accepted
                && ready.ReadForPlayback(ticket, new float[3]) == 3, "sparse startup accepts the crossing block and begins playback");
        }
        var alteredApproval = Save("inputs/expired.json", Admit(wav, face) with { ExpiresAt = clock.GetUtcNow() });
        reject(() => Open(request with { Admission = alteredApproval }), "expired prepared voice/face authorization blocks receiving");

        const string largerFile = "inputs/unrelated.glb";
        using (var file = File.Create(fixture.Resolve(largerFile))) file.SetLength(PcmWave.MaximumBytes + 4096);
        var largerRef = new FileIdentity(largerFile, fixture.HashProjectFile(largerFile));
        var largerContext = Prepare(request, otherInput: largerRef);
        using (var buffered = BufferedPerformanceTransport.Open(largerContext.Workspace, largerContext.Request, clock))
            check(buffered.Info.Ticket == ticket, "a registered nonaudio artifact can exceed the private WAV byte limit");

        const string unrelatedWave = "inputs/unselected.wav";
        File.Copy(fixture.Resolve(wav.Path), fixture.Resolve(unrelatedWave));
        var unrelated = new FileIdentity(unrelatedWave, fixture.HashProjectFile(unrelatedWave));
        var ordinaryFixture = Prepare(request, otherInput: unrelated);
        var publicContext = HostExecutionContext.Load(root, ordinaryFixture.Workspace.HostContext!.ContextPath);
        using (var file = File.OpenWrite(fixture.Resolve(unrelatedWave))) file.SetLength(PcmWave.MaximumBytes + 1);
        using (var buffered = BufferedPerformanceTransport.Open(new Workspace(root, publicContext), ordinaryFixture.Request, clock))
            check(buffered.Info.Ticket == ticket, "public prepared playback never generically rereads an unselected WAV");

        var waveOpens = 0;
        var bufferedMetadata = fixture.Resolve("inputs/open.json");
        var watchBufferedOpen = false;
        var metadataOpens = 0;
        var metadataObservers = 0;
        var acceptedOpenReads = 0;
        var redirectedReads = 0;
        var guardedDirect = Prepare(request,
            openWave: _ => throw new InvalidOperationException("Unexpected buffered private WAV open."),
            openMetadata: file =>
            {
                if (!watchBufferedOpen || file != bufferedMetadata) return File.OpenRead(file);
                var pass = ++metadataOpens;
                if (pass == 1) return new ObservedFile(file, count => acceptedOpenReads += count);
                return new ObservedFile(fixture.Resolve(wav.Path), _ => redirectedReads++, eof: () => redirectedReads++);
            }, observeOpened: (file, _) =>
            {
                if (watchBufferedOpen && file == bufferedMetadata) metadataObservers++;
            });
        watchBufferedOpen = true;
        var rejectedRedirect = false;
        try { using var unused = BufferedPerformanceTransport.Open(guardedDirect.Workspace, guardedDirect.Request, clock); }
        catch (IOException error) when (error.Message.Contains("aliases a private WAV", StringComparison.Ordinal))
        { rejectedRedirect = true; }
        check(rejectedRedirect && metadataOpens == 2 && metadataObservers == 2 && acceptedOpenReads > 0 && redirectedReads == 0,
            "direct buffered admission guards the second exact open descriptor before any redirected reads");

        var substituted = Prepare(request, openWave: file =>
        {
            waveOpens++;
            File.WriteAllBytes(file, WriteWave(exactPcm.Select(sample => -sample).ToArray(), channels: 1));
            return OpenFixtureWave(file);
        });
        try
        {
            check(waveOpens == 0, "loading the exact prepared host context does not open the private WAV");
            reject(() => BufferedPerformanceTransport.Open(substituted.Workspace, substituted.Request, clock),
                "prepared playback rejects an otherwise valid replacement at the physical decoding open");
            check(waveOpens == 1, "prepared playback uses the protected physical opener before snapshot decoding");
        }
        finally { File.WriteAllBytes(fixture.Resolve(wav.Path), WriteWave(exactPcm, channels: 1)); }

        var waveBytes = WriteWave(exactPcm, channels: 1);
        GrowingWaveDescriptor? growth = null;
        var cappedPlayback = Prepare(request, openWave: file => growth = new GrowingWaveDescriptor(file),
            maximumWaveBytes: waveBytes.Length);
        try
        {
            var capped = false;
            try { using var unused = BufferedPerformanceTransport.Open(cappedPlayback.Workspace, cappedPlayback.Request, clock); }
            catch (InvalidOperationException error) when (error.Message.Contains("exact WAV size", StringComparison.Ordinal))
            { capped = true; }
            check(capped && growth is { LengthChecks: 2, ReadAttempts: 0 }
                && new FileInfo(fixture.Resolve(wav.Path)).Length == waveBytes.Length + 1,
                "prepared playback applies its registered WAV ceiling again to the snapshot after actual file growth");
        }
        finally { File.WriteAllBytes(fixture.Resolve(wav.Path), waveBytes); }

        var admissionBytes = File.ReadAllBytes(fixture.Resolve(approval.Path));
        var protectedReads = 0;
        var revokedInOpener = Prepare(request, openWave: file =>
        {
            File.WriteAllText(fixture.Resolve(approval.Path), "{}");
            return new ObservedFile(file, () => protectedReads++);
        });
        try
        {
            reject(() => BufferedPerformanceTransport.Open(revokedInOpener.Workspace, revokedInOpener.Request, clock),
                "prepared playback rechecks admission after the WAV descriptor opens");
            check(protectedReads == 0, "withdrawal at physical WAV open permits no audio body reads");
        }
        finally { File.WriteAllBytes(fixture.Resolve(approval.Path), admissionBytes); }

        var finalOpenCount = 0;
        var expiredWhileChecking = false;
        var rehashClock = new TestTime();
        var expiresBeforeReopen = Prepare(request, openWave: file =>
        {
            finalOpenCount++;
            return OpenFixtureWave(file);
        }, openMetadata: file =>
        {
            if (finalOpenCount > 0 && file == fixture.Resolve(style.Path) && !expiredWhileChecking)
            {
                expiredWhileChecking = true;
                rehashClock.Advance(TimeSpan.FromSeconds(8));
            }
            return File.OpenRead(file);
        });
        var blockedBeforeOpening = false;
        try { using var unused = BufferedPerformanceTransport.Open(expiresBeforeReopen.Workspace, expiresBeforeReopen.Request, rehashClock); }
        catch (InvalidOperationException error) when (error.Message.Contains("authorization expired", StringComparison.Ordinal))
        { blockedBeforeOpening = true; }
        check(blockedBeforeOpening && expiredWhileChecking && finalOpenCount == 1,
            "expiry during final metadata freshness blocks the second WAV descriptor from opening");

        var rehashOpens = 0;
        var decodedBytes = 0;
        var rehashedBytes = 0;
        var revokedInRehash = Prepare(request, openWave: file =>
        {
            var pass = ++rehashOpens;
            var stream = new ObservedFile(file, count =>
            {
                if (pass == 1) decodedBytes += count;
                else rehashedBytes += count;
            });
            if (pass == 2) File.WriteAllText(fixture.Resolve(approval.Path), "{}");
            return stream;
        });
        try
        {
            check(rehashOpens == 0, "the prepared host defers the private WAV before opening the approved take");
            var rejected = false;
            try { using var unused = BufferedPerformanceTransport.Open(revokedInRehash.Workspace, revokedInRehash.Request, clock); }
            catch (InvalidOperationException error) when (error.Message.Contains("Host reference hash changed", StringComparison.Ordinal))
            { rejected = true; }
            check(rejected && rehashOpens == 2 && decodedBytes == new FileInfo(fixture.Resolve(wav.Path)).Length && rehashedBytes == 0,
                "withdrawal in the final rehash opener follows a full authenticated WAV decode and prevents the second descriptor's first body read");
        }
        finally { File.WriteAllBytes(fixture.Resolve(approval.Path), admissionBytes); }

        var eofPasses = 0;
        int[] eofReadBytes = [0, 0], eofChecks = [0, 0];
        var eofWithdrawal = Prepare(request, openWave: file =>
        {
            var pass = eofPasses++;
            return new ObservedFile(file, count => eofReadBytes[pass] += count, eof: () =>
            {
                eofChecks[pass]++;
                if (pass == 1) File.WriteAllText(fixture.Resolve(approval.Path), "{}");
            });
        });
        try
        {
            check(Rejected(() => BufferedPerformanceTransport.Open(eofWithdrawal.Workspace, eofWithdrawal.Request, clock),
                    "Host reference hash changed")
                && eofPasses == 2 && eofReadBytes.SequenceEqual([waveBytes.Length, waveBytes.Length])
                && eofChecks.SequenceEqual([1, 1]),
                "prepared playback rejects revoked admission immediately after the final actual WAV EOF probe");
        }
        finally { File.WriteAllBytes(fixture.Resolve(approval.Path), admissionBytes); }

        var faceBytes = File.ReadAllBytes(fixture.Resolve(face.Path));
        var metadataReads = 0;
        var oversizedFace = Prepare(request, openMetadata: file => file == fixture.Resolve(face.Path)
            ? new ObservedFile(file, () => metadataReads++) : File.OpenRead(file));
        metadataReads = 0;
        try
        {
            using (var file = File.OpenWrite(fixture.Resolve(face.Path))) file.SetLength(16 * 1024 * 1024 + 1);
            reject(() => BufferedPerformanceTransport.Open(oversizedFace.Workspace, oversizedFace.Request, clock),
                "the prepared face take's own byte bound applies before hashing a replacement");
            check(metadataReads == 0, "an oversized replacement cannot produce a single metadata body read");
        }
        finally { File.WriteAllBytes(fixture.Resolve(face.Path), faceBytes); }

        const string LargeFacePath = "inputs/large-valid-face.json";
        const int LargeFaceLength = 8 * 1024 * 1024 + 4096;
        using (var largeJson = File.Create(fixture.Resolve(LargeFacePath)))
        {
            largeJson.Write(faceBytes);
            var whitespace = new byte[64 * 1024];
            Array.Fill(whitespace, (byte)' ');
            for (var remaining = LargeFaceLength - faceBytes.Length; remaining > 0;)
            {
                var count = Math.Min(remaining, whitespace.Length);
                largeJson.Write(whitespace.AsSpan(0, count));
                remaining -= count;
            }
        }
        var largeFace = new FileIdentity(LargeFacePath, fixture.HashProjectFile(LargeFacePath));
        var largeAdmission = Save("inputs/large-valid-face-admission.json", Admit(wav, largeFace));
        using (var preparedLarge = Open(request with { Face = largeFace, Admission = largeAdmission }))
        {
            var largeAudio = new float[4];
            var largePose = new float[1];
            check(preparedLarge.PushAudio(ticket, 0, new Tick(0), 4).Status == LiveInputResult.Accepted
                && preparedLarge.ReadForPlayback(ticket, largeAudio) == 4 && largeAudio.SequenceEqual(samples[..4])
                && preparedLarge.Present(ticket, new Tick(2), largePose) == LivePoseResult.Applied && Math.Abs(largePose[0] - .4f) < 1e-6f,
                "a valid prepared face above 8 MiB keeps exact playback under the existing 16 MiB allowance");
        }

        using (var stopMetadata = new CancellationTokenSource())
        {
            var paddedFacePath = fixture.Resolve("inputs/padded-face.json");
            File.WriteAllBytes(paddedFacePath, faceBytes.Concat(Enumerable.Repeat((byte)' ', 256 * 1024)).ToArray());
            var paddedFace = new FileIdentity("inputs/padded-face.json", fixture.HashProjectFile("inputs/padded-face.json"));
            var paddedAdmission = Save("inputs/padded-admission.json", Admit(wav, paddedFace));
            var armCancellation = false;
            var readAttempts = 0;
            var cancellableFace = Prepare(request with { Face = paddedFace, Admission = paddedAdmission }, openMetadata: file =>
                file == paddedFacePath ? new ObservedFile(file, () => { if (armCancellation) { readAttempts++; stopMetadata.Cancel(); } }) : File.OpenRead(file));
            armCancellation = true;
            try
            {
                using var unused = BufferedPerformanceTransport.Open(cancellableFace.Workspace, cancellableFace.Request, clock, stopMetadata.Token);
                check(false, "prepared face metadata verification must observe the session token");
            }
            catch (OperationCanceledException)
            { check(readAttempts == 1, "prepared metadata hashing stops after its first canceled body read"); }
        }

        using (var stopMetadata = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var openPath = fixture.Resolve("inputs/open.json");
            var armed = false;
            var opens = 0;
            var hashed = 0;
            var parsed = 0;
            const int PartialReadBytes = 32;
            var dispatch = Prepare(request, endpoint: BufferedPerformancePipe.CreateEndpoint(), openMetadata: file =>
            {
                if (!armed || file != openPath) return File.OpenRead(file);
                return ++opens == 1
                    ? new ObservedFile(file, count => hashed += count)
                    : new ObservedFile(file, count =>
                    {
                        parsed += count;
                        if (count > 0) stopMetadata.Cancel();
                    }, PartialReadBytes);
            });
            var service = new PerformanceService(dispatch.Workspace, dispatch.Workspace.HostContext!, new string('d', 64), null!, null!, null!);
            armed = true;
            try
            {
                _ = service.Execute("stream", dispatch.Launch!.Path, stopMetadata.Token).GetAwaiter().GetResult();
                check(false, "prepared open metadata decoding must observe the session token");
            }
            catch (OperationCanceledException)
            {
                var length = new FileInfo(openPath).Length;
                check(opens == 2 && hashed == length && parsed == PartialReadBytes && parsed < length
                    && !Directory.Exists(dispatch.Workspace.Resolve("state/buffered-live")),
                    "protected prepared metadata verifies all first-pass bytes and stops during a positive second-pass read before starting a session");
            }
        }

        var invalidWave = WriteWave(exactPcm, channels: 1);
        invalidWave[0] = 0;
        const string InvalidPath = "inputs/invalid-wave.wav";
        File.WriteAllBytes(fixture.Resolve(InvalidPath), invalidWave);
        var unusableWav = new FileIdentity(InvalidPath, fixture.HashProjectFile(InvalidPath));
        var expiresWhileLoading = Prepare(request with { Wav = unusableWav,
            Admission = Save("inputs/load-expiry-admission.json", Admit(unusableWav, face)) });
        var loadingClock = new ExpiryTestClock { AdvanceOnRead = 2 };
        var expiredBeforeDecode = false;
        try { using var unused = BufferedPerformanceTransport.Open(expiresWhileLoading.Workspace, expiresWhileLoading.Request, loadingClock); }
        catch (InvalidOperationException error)
        {
            expiredBeforeDecode = error.Message.Contains("authorization expired", StringComparison.Ordinal);
        }
        check(expiredBeforeDecode, "expiry during face and WAV verification prevents parsing even an invalid WAV");

        var decodingClock = new ExpiryTestClock();
        using (var longPcm = new PcmExpiryStream(WriteWave(new float[9000], channels: 1), decodingClock.Expire))
        {
            var expiredDuringDecode = false;
            try { _ = BufferedPerformanceTransport.DecodeWave(longPcm, 0, 9000,
                decodingClock.GetUtcNow().AddSeconds(8), decodingClock, CancellationToken.None); }
            catch (OperationCanceledException) { expiredDuringDecode = longPcm.Position < longPcm.Length; }
            check(expiredDuringDecode, "expiry cancels an in-progress PCM decode before it can read the rest of the take");
        }

        var sparseAfterStart = Save("inputs/sparse-after-start.json", take with { Frames = [take.Frames[0], take.Frames[1], take.Frames[^1]] });
        var sparseAfterStartAdmission = Save("inputs/sparse-after-start-admission.json", Admit(wav, sparseAfterStart));
        using (var wideGap = Open(request with { Face = sparseAfterStart, Admission = sparseAfterStartAdmission }))
        {
            var beginning = new float[4];
            var gapPose = new float[1];
            check(wideGap.PushAudio(ticket, 0, new Tick(0), 4).Status == LiveInputResult.Accepted
                && wideGap.ReadForPlayback(ticket, beginning) == 4 && beginning.SequenceEqual(samples[..4])
                && wideGap.Present(ticket, new Tick(3), gapPose) == LivePoseResult.Applied
                && Math.Abs(gapPose[0] - .37f) < 1e-6f,
                "sparse prepared interpolation uses a right key beyond the PCM write cursor");
        }

        using var live = Open(request);
        var audio = new[] { 1f, 1f, 1f, 1f };
        var pose = new[] { 1f };
        check(live.Info.Clock == take.Clock && live.Info.RigFingerprint == take.RigFingerprint
            && live.ReadForPlayback(ticket, audio) == 0 && audio.All(value => value == 0),
            "prepared local port binds exact rig and sample clock and stays silent before startup");
        reject(() => live.Flush(ticket), "prepared flush enforces the authorized audio length");
        var ack = live.PushAudio(ticket, 0, new Tick(0), 4);
        check(ack == new BufferedAudioAck(ticket, LiveInputResult.Accepted, 1, new Tick(4), 4, 4),
            "prepared transport acknowledges the exact enqueue and next sequence");
        reject(() => live.PushAudio(ticket, 0, new Tick(0), 4), "prepared transport rejects a duplicate chunk sequence");
        reject(() => live.PushAudio(ticket, 2, new Tick(4), 4), "prepared transport rejects a missing chunk sequence");
        _ = live.PushAudio(ticket, 1, new Tick(4), 4);
        var retry = live.PushAudio(ticket, 2, new Tick(8), 4);
        check(retry.Status == LiveInputResult.Backpressure && retry.NextSequence == 2 && retry.NextStart == new Tick(8)
            && retry.AcceptedFrames == 0 && retry.AvailableFrames == 0, "prepared backpressure keeps the exact retry position");
        check(live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[..4])
            && live.Present(ticket, new Tick(3), pose) == LivePoseResult.Applied && Math.Abs(pose[0] - .6f) < 1e-6f,
            "prepared playback uses exact trimmed PCM and samples face against actual played time");
        check(live.PushAudio(ticket, 2, new Tick(8), 4).Status == LiveInputResult.Accepted
            && live.Flush(ticket) == new Tick(12) && live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[4..8])
            && live.Present(ticket, new Tick(8), pose) == LivePoseResult.Applied && Math.Abs(pose[0] - .5f) < 1e-6f,
            "prepared wraparound, facial backpressure and flush retain the exact timeline");
        reject(() => live.Close(ticket), "prepared close waits for presented samples");
        check(live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(samples[8..])
            && live.Present(ticket, new Tick(12), pose) == LivePoseResult.Ended && pose[0] == .1f
            && live.Close(ticket) && live.Close(ticket), "prepared terminal output returns to neutral and closes idempotently");

        var replacement = ticket with { Generation = 2 };
        using var next = Open(request with { Ticket = replacement });
        check(!next.Cancel(ticket) && next.PushAudio(ticket, 0, new Tick(0), 4).Status == LiveInputResult.Stale
            && next.PushAudio(replacement, 0, new Tick(0), 4).Status == LiveInputResult.Accepted,
            "late chunks and cancellation cannot affect a replacement generation");
        clock.Advance(TimeSpan.FromSeconds(9));
        check(next.ReadForPlayback(replacement, audio) == 0 && audio.All(value => value == 0)
            && next.Present(replacement, new Tick(1), pose) == LivePoseResult.Stale && pose[0] == .1f,
            "expired buffered admission immediately releases the old audio and face output");

        var pipeTicket = ticket with { Generation = 3 };
        var pipeApproval = Save("inputs/pipe-admission.json", Admit(wav, face));
        var pipeInputs = Prepare(request with { Ticket = pipeTicket, Admission = pipeApproval });
        PipeChecks(pipeInputs.Workspace, pipeInputs.Request, pipeTicket, samples, clock, check).GetAwaiter().GetResult();
        ReplyWriteFailure(pipeInputs.Workspace, pipeInputs.Request, pipeTicket, clock, check).GetAwaiter().GetResult();
        CloseAndMalformedCommands(pipeInputs.Workspace, pipeInputs.Request, pipeTicket, clock, check).GetAwaiter().GetResult();

        var terminalApproval = Save("inputs/terminal-admission.json", Admit(wav, face) with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) });
        foreach (var terminal in new[] {"malformed", "interrupted", "disconnected", "timeout", "profile"})
        {
            var endpoint = BufferedPerformancePipe.CreateEndpoint();
            var candidate = request with { Ticket = ticket with { Generation = 5 }, Admission = terminalApproval };
            if (terminal == "profile") candidate = candidate with { Limits = limits with { Capacity = 1 } };
            var attempt = Prepare(candidate, endpoint: endpoint, timeoutSeconds: terminal == "timeout" ? 1 : 30);
            OutcomeCheck(attempt.Workspace, attempt.Request, attempt.Launch!, candidate.Ticket, endpoint, terminal, check)
                .GetAwaiter().GetResult();
        }
        if (streamCli is not null)
        {
            FileIdentity SizedFace(string relative, int length)
            {
                var content = PerformanceJson.Encode(take);
                var padding = new byte[65_536];
                Array.Fill(padding, (byte)' ');
                using (var file = File.Create(fixture.Resolve(relative)))
                {
                    file.Write(content);
                    while (file.Position < length)
                        file.Write(padding, 0, (int)Math.Min(padding.Length, length - file.Position));
                }
                return new(relative, fixture.HashProjectFile(relative));
            }

            var endpoint = BufferedPerformancePipe.CreateEndpoint();
            var cliTicket = pipeTicket with { Generation = 4 };
            var admittedFace = SizedFace("inputs/cli-large-face.json", 9 * 1024 * 1024);
            var cliApproval = Save("inputs/cli-admission.json", Admit(wav, admittedFace) with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) });
            var cli = Prepare(request with { Ticket = cliTicket, Face = admittedFace, Admission = cliApproval },
                endpoint: endpoint, otherInput: largerRef);
            CliCheck(streamCli, cli.Workspace, cli.Request, cli.Launch!, cliTicket, endpoint, check).GetAwaiter().GetResult();

            var scoped = PerformanceAudioContext.Load(root, cli.Workspace.HostContext!.ContextPath,
                "stream", cli.Launch!.Path, OpenFixtureWave, default);
            using (var file = File.OpenWrite(fixture.Resolve(admittedFace.Path))) file.SetLength(16 * 1024 * 1024 + 1);
            try
            {
                var bounded = false;
                try { scoped.ValidateFresh(); }
                catch (InvalidOperationException error) when
                    (error.Message.Contains("size is outside its verified byte bounds", StringComparison.Ordinal)) { bounded = true; }
                check(bounded, "repeated CLI context freshness checks retain the exact prepared-face byte ceiling");
            }
            finally
            {
                using var file = File.OpenWrite(fixture.Resolve(admittedFace.Path));
                file.SetLength(9 * 1024 * 1024);
            }

            var oversized = SizedFace("inputs/cli-oversized-face.json", 16 * 1024 * 1024 + 1);
            var oversizedApproval = Save("inputs/cli-oversized-admission.json",
                Admit(wav, oversized) with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) });
            var rejected = Prepare(request with { Ticket = cliTicket, Face = oversized, Admission = oversizedApproval },
                endpoint: BufferedPerformancePipe.CreateEndpoint(), otherInput: largerRef);
            CliRejectsOversizedMetadata(streamCli, rejected.Workspace, rejected.Launch!, "face", check).GetAwaiter().GetResult();

            foreach (var role in new[] { "dispatch", "open", "admission" })
            {
                var candidate = Admit(wav, admittedFace) with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) };
                var smaller = Save("inputs/valid-" + role + "-decision.json", candidate);
                var valid = Prepare(request with { Ticket = cliTicket, Face = admittedFace, Admission = smaller },
                    endpoint: BufferedPerformancePipe.CreateEndpoint());
                var target = fixture.Resolve(Select(role, valid.Launch!, valid.Request, smaller).Path);
                var bodyAttempts = 0;
                Stream ObserveMetadata(string file) => file == target
                    ? new ObservedFile(file, () => bodyAttempts++) : File.OpenRead(file);
                var current = PerformanceAudioContext.Load(root, valid.Workspace.HostContext!.ContextPath,
                    "stream", valid.Launch!.Path, OpenFixtureWave, ObserveMetadata, default);
                check(bodyAttempts > 0, "valid prepared CLI metadata is read through the observed descriptor: " + role);
                var original = File.ReadAllBytes(target);
                try
                {
                    File.WriteAllBytes(target, PaddedJson(original, 65_537));
                    bodyAttempts = 0;
                    AssertLimit(() => current.ValidateFresh(), "repeated " + role);
                }
                finally { File.WriteAllBytes(target, original); }

                var startupAdmission = Save("inputs/startup-" + role + "-decision.json", candidate, role == "admission" ? 65_537 : 0);
                var large = Prepare(request with { Ticket = cliTicket, Face = admittedFace, Admission = startupAdmission },
                    endpoint: BufferedPerformancePipe.CreateEndpoint(), oversizedMetadata: role);
                target = fixture.Resolve(Select(role, large.Launch!, large.Request, startupAdmission).Path);
                bodyAttempts = 0;
                AssertLimit(() => _ = PerformanceAudioContext.Load(root, large.Workspace.HostContext!.ContextPath,
                    "stream", large.Launch!.Path, OpenFixtureWave, ObserveMetadata, default), "startup " + role);
                CliRejectsOversizedMetadata(streamCli, large.Workspace, large.Launch!, role, check).GetAwaiter().GetResult();

                void AssertLimit(Action action, string boundary)
                {
                    var bounded = false;
                    try { action(); }
                    catch (InvalidOperationException error) when
                        (error.Message.Contains("size is outside its verified byte bounds", StringComparison.Ordinal)) { bounded = true; }
                    check(bounded && bodyAttempts == 0, "prepared CLI rejects valid oversized JSON before reading its body: " + boundary);
                }
            }

            static FileIdentity Select(string role, FileIdentity dispatch, FileIdentity open, FileIdentity admission) =>
                role == "dispatch" ? dispatch : role == "open" ? open : admission;
        }

        void RejectsMemory(BufferedPerformanceOpen selection, long maximum, string use)
        {
            var rejected = false;
            try { using var unused = Open(selection, maxPrivateBytes: maximum); }
            catch (InvalidOperationException error)
            {
                rejected = error.Message.Contains("host memory budget for " + use, StringComparison.Ordinal);
            }
            check(rejected, "prepared playback enforces the host memory budget for " + use);
        }
    }

    static byte[] PaddedJson(byte[] json, int length)
    {
        if (json.Length >= length) return json;
        var padded = new byte[length];
        json.CopyTo(padded, 0);
        padded.AsSpan(json.Length).Fill((byte)' ');
        return padded;
    }

    static Stream OpenFixtureWave(string file) => OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
        ? NativePerformanceDirectoryMover.OpenSingleLinkInput(file) : File.OpenRead(file);

    sealed class ObservedFile(string path, Action<int> read, int maximumRead = int.MaxValue, Action? eof = null)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1)
    {
        internal ObservedFile(string path, Action read) : this(path, _ => read()) { }

        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer[..Math.Min(buffer.Length, maximumRead)]);
            read(count);
            return count;
        }

        public override int ReadByte()
        {
            var value = base.ReadByte();
            eof?.Invoke();
            return value;
        }
    }

    static async Task OutcomeCheck(Workspace workspace, FileIdentity open, FileIdentity launch,
        BufferedPerformanceTicket ticket, string endpoint, string behavior, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        var context = workspace.HostContext!;
        var folder = workspace.Resolve(context.StateRoot + "/buffered-live");
        var prior = Directory.Exists(folder) ? Directory.GetDirectories(folder) : [];
        var service = new PerformanceService(workspace, context, new string('d', 64), null!, null!, null!);
        using var interrupt = new CancellationTokenSource();
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = testTimeout.Token;
        var serving = service.Execute("stream", launch.Path, interrupt.Token);
        var startedPlayback = behavior is "malformed" or "interrupted" or "disconnected";
        if (behavior != "timeout")
        {
            await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            async Task<string?> Send<T>(T command)
            {
                await pipe.WriteAsync(PerformanceJson.Encode(command, indented: false), token);
                await pipe.WriteAsync("\n"u8.ToArray(), token);
                return await reader.ReadLineAsync(token);
            }
            var opened = await Send(new { schemaVersion = schema, operation = "open", request = open });
            if (startedPlayback)
            {
                if (opened is null || await Send(new { schemaVersion = schema, operation = "push-audio", ticket, sequence = 0,
                    position = "0", frames = 4 }) is null || await Send(new { schemaVersion = schema, operation = "read-audio", ticket, frames = 4 }) is null
                    || await Send(new { schemaVersion = schema, operation = "present", ticket, position = "3" }) is null)
                    throw new InvalidOperationException("The terminal evidence fixture could not begin playback.");
                if (behavior == "malformed") await pipe.WriteAsync("{\n"u8.ToArray(), token);
                if (behavior == "interrupted") interrupt.Cancel();
                if (behavior != "disconnected") _ = await reader.ReadLineAsync(token);
            }
        }
        Exception? fault = null;
        try { await serving.WaitAsync(token); }
        catch (Exception error) when (!testTimeout.IsCancellationRequested) { fault = error; }
        var attempt = Directory.GetDirectories(folder).Except(prior).Single();
        using var evidence = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(attempt, "outcome.json")));
        var value = evidence.RootElement;
        var outcome = value.GetProperty("outcome");
        var progress = outcome.GetProperty("progress");
        var terminal = behavior switch { "timeout" or "interrupted" => "interrupted", "disconnected" => "disconnected", _ => "failed" };
        var expectedFault = behavior switch
        {
            "profile" => fault is ArgumentException,
            "malformed" => fault is JsonException,
            "disconnected" => fault is null,
            _ => fault is OperationCanceledException
        };
        check(expectedFault && value.GetProperty("terminal").GetString() == terminal
            && outcome.GetProperty("ticket").GetProperty("session").GetGuid() == ticket.Session
            && progress.GetProperty("queued").GetString() == (startedPlayback ? "4" : "0")
            && progress.GetProperty("handedToPlayback").GetString() == (startedPlayback ? "4" : "0")
            && progress.GetProperty("presented").GetString() == (startedPlayback ? "3" : "0"),
            "buffered session writes exact terminal evidence for " + behavior);
    }

    static async Task CliCheck(string cli, Workspace workspace, FileIdentity open, FileIdentity launch,
        BufferedPerformanceTicket ticket, string endpoint, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        using var process = StartCli(cli, workspace, launch);
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = stopped.Token;
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            async Task<JsonElement> Send<T>(T value)
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, json) + "\n"), token);
                var line = await reader.ReadLineAsync(token) ?? throw new InvalidOperationException("The CLI fixture pipe closed.");
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.Clone();
            }
            var ready = await Send(new { schemaVersion = schema, operation = "open", request = open });
            check(ready.GetProperty("status").GetString() == "accepted", "published CLI opens its exact selected local prepared line");
            var pushed = await Send(new { schemaVersion = schema, operation = "push-audio", ticket, sequence = 0, position = "0", frames = 4 });
            var stoppedLine = await Send(new { schemaVersion = schema, operation = "cancel", ticket });
            check(pushed.GetProperty("status").GetString() == "accepted" && stoppedLine.GetProperty("status").GetString() == "accepted",
                "published CLI receives exact local pipe commands and cancels the selected generation");
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException("The protected stream CLI failed: " + await stderr);
            using var output = JsonDocument.Parse(await stdout);
            var value = output.RootElement;
            var data = value.GetProperty("data");
            var evidence = data.GetProperty("evidence");
            using var persisted = JsonDocument.Parse(File.ReadAllBytes(workspace.Resolve(evidence.GetProperty("path").GetString()!)));
            check(value.GetProperty("schemaVersion").GetString() == "bubo-execution-result/v1" && data.GetProperty("terminal").GetString() == "canceled"
                && persisted.RootElement.GetProperty("outcome").GetProperty("progress").GetProperty("queued").GetString() == "4",
                "stream CLI preserves a machine result and exact private closure evidence");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    static Task CliRejectsOversizedMetadata(string cli, Workspace workspace, FileIdentity launch,
        string role, Action<bool, string> check) => CliRejectsPreparedStart(cli, workspace, launch,
            "size is outside its verified byte bounds",
            "real CLI rejects already registered oversized prepared " + role + " before opening its playback session", check);

    static async Task CliRejectsPreparedStart(string cli, Workspace workspace, FileIdentity launch,
        string expected, string description, Action<bool, string> check)
    {
        var directory = workspace.Resolve(workspace.HostContext!.StateRoot + "/buffered-live");
        string[] Attempts() => Directory.Exists(directory) ? Directory.GetDirectories(directory).Order(StringComparer.Ordinal).ToArray() : [];
        var prior = Attempts();
        using var process = StartCli(cli, workspace, launch);
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(stopped.Token);
        var stderr = process.StandardError.ReadToEndAsync(stopped.Token);
        try
        {
            await process.WaitForExitAsync(stopped.Token);
            using var packet = JsonDocument.Parse(await stdout);
            var error = await stderr;
            check(process.ExitCode != 0 && packet.RootElement.GetProperty("status").GetString() == "failed"
                && packet.RootElement.GetProperty("error").GetString()!.Contains(expected, StringComparison.Ordinal)
                && error.Contains(expected, StringComparison.Ordinal)
                && Attempts().SequenceEqual(prior), description);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    static Process StartCli(string cli, Workspace workspace, FileIdentity launch)
    {
        var info = new ProcessStartInfo(Path.GetExtension(cli).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (info.FileName == "dotnet") info.ArgumentList.Add(cli);
        foreach (var argument in new[] { "model-to-performance", "stream", "--api-version", "2", "--root",
            workspace.Root, "--host-context", workspace.HostContext!.ContextPath, "--request", launch.Path })
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("The protected stream CLI could not start.");
    }

    static async Task PipeChecks(Workspace workspace, FileIdentity request, BufferedPerformanceTicket ticket,
        float[] source, TimeProvider time, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellation = stopped.Token;
        var endpoint = BufferedPerformancePipe.CreateEndpoint();
        check(PerformanceService.Capabilities()["bufferedPlayback"]?["endpointPrefix"]?.GetValue<string>() == BufferedPerformancePipe.EndpointPrefix
            && Encoding.UTF8.GetByteCount("/home/runner/work/Bubo/Bubo/.bubo/test-temp/CoreFxPipe_" + endpoint) <= 107,
            "the generated pipe fits Linux socket paths from the standard repository-local fixture root");
        var server = BufferedPerformancePipe.ServeOnce(workspace, endpoint, time, cancellation);
        await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(cancellation); }
        catch (OperationCanceledException) when (server.IsFaulted)
        {
            await server;
            throw;
        }
        using var reader = new StreamReader(pipe, leaveOpen: true);

        async Task<JsonElement> Send<T>(T value)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, json) + "\n");
            await pipe.WriteAsync(bytes, cancellation);
            var line = await reader.ReadLineAsync(cancellation) ?? throw new InvalidOperationException("The local fixture pipe closed.");
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }

        var opened = await Send(new { schemaVersion = schema, operation = "open", request });
        check(opened.GetProperty("status").GetString() == "accepted" && opened.GetProperty("data").GetProperty("maximumWireFrames").GetInt32() == 4,
            "current-user-only pipe opens one exact protected prepared line and negotiates its wire block");
        var ack = await Send(new { schemaVersion = schema, operation = "push-audio", ticket, sequence = 0, position = "0", frames = 4 });
        check(ack.GetProperty("status").GetString() == "accepted" && ack.GetProperty("data").GetProperty("nextStart").GetString() == "4",
            "pipe enqueue acknowledges the exact absolute position as a decimal tick");
        var bad = await Send(new { schemaVersion = schema, operation = "flush", ticket });
        check(bad.GetProperty("status").GetString() == "rejected", "pipe reports a recoverable incomplete flush without losing the pending audio");
        var excessive = await Send(new { schemaVersion = schema, operation = "read-audio", ticket, frames = 5 });
        check(excessive.GetProperty("status").GetString() == "rejected", "a valid wire command can retry with the negotiated smaller audio block");
        var audio = await Send(new { schemaVersion = schema, operation = "read-audio", ticket, frames = 4 });
        check(audio.GetProperty("data").GetProperty("samples").EnumerateArray().Select(value => value.GetSingle()).SequenceEqual(source[..4]),
            "pipe transports the exact admitted audio samples");
        var pose = await Send(new { schemaVersion = schema, operation = "present", ticket, position = "3" });
        check(pose.GetProperty("data").GetProperty("pose").GetString() == "Applied"
            && Math.Abs(pose.GetProperty("data").GetProperty("values")[0].GetSingle() - .6f) < 1e-6,
            "pipe returns a face evaluated at the actual played sample position");
        var stale = await Send(new { schemaVersion = schema, operation = "cancel", ticket = ticket with { Generation = 1 } });
        var canceled = await Send(new { schemaVersion = schema, operation = "cancel", ticket });
        await server.WaitAsync(cancellation);
        check(stale.GetProperty("status").GetString() == "stale" && canceled.GetProperty("status").GetString() == "accepted"
            && await reader.ReadLineAsync(cancellation) is null,
            "pipe ignores the old generation, terminates on current cancel, and closes without leaked output");

        var invalidEndpoint = BufferedPerformancePipe.CreateEndpoint();
        var invalidServer = BufferedPerformancePipe.ServeOnce(workspace, invalidEndpoint, time, cancellation);
        await using var invalid = new NamedPipeClientStream(".", invalidEndpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await invalid.ConnectAsync(cancellation);
        await invalid.WriteAsync(new byte[8193], cancellation);
        var bounded = false;
        try { await invalidServer.WaitAsync(cancellation); }
        catch (JsonException error) { bounded = error.Message.Contains("byte bound", StringComparison.Ordinal); }
        check(bounded, "pipe rejects a command exceeding its byte ceiling before opening any take");
    }

    static async Task ReplyWriteFailure(Workspace workspace, FileIdentity request, BufferedPerformanceTicket ticket,
        TimeProvider time, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        object[] commands = [
            new {schemaVersion = schema, operation = "open", request},
            new {schemaVersion = schema, operation = "push-audio", ticket, sequence = 0, position = "0", frames = 4},
            new {schemaVersion = schema, operation = "read-audio", ticket, frames = 2},
            new {schemaVersion = schema, operation = "present", ticket, position = "1"},
            new {schemaVersion = schema, operation = "read-audio", ticket, frames = 2}
        ];
        var encoded = commands.SelectMany(command => PerformanceJson.Encode(command, indented: false).Append((byte)'\n')).ToArray();
        using var stream = new FailingReplyStream(encoded);
        BufferedPerformanceProgress? progress = null;
        var failed = false;
        try { _ = await BufferedPerformancePipe.ServeConnected(workspace, stream, time, CancellationToken.None, request,
            value => progress = value); }
        catch (IOException error) when (error.Message == FailingReplyStream.Failure) { failed = true; }
        check(failed && progress == new BufferedPerformanceProgress(new Tick(4), new Tick(2), new Tick(1)),
            "an interrupted second PCM reply retains the first delivered samples and excludes the unsent frames");
    }

    static async Task CloseAndMalformedCommands(Workspace workspace, FileIdentity request, BufferedPerformanceTicket ticket,
        TestTime time, Action<bool, string> check)
    {
        const string schema = "bubo-buffered-live-command/v1";
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellation = stopped.Token;
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        async Task Send(Stream pipe, object command) =>
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command, json) + "\n"), cancellation);

        (string Name, bool Opening, object Request, string Reason)[] invalidCommands = [
            ("null open field", true, new {schemaVersion = schema, operation = "open", request, frames = (object?)null}, "no explicitly null fields"),
            ("null cancel field", false, new {schemaVersion = schema, operation = "cancel", ticket, sequence = (object?)null}, "no explicitly null fields"),
            ("missing ticket", false, new {schemaVersion = schema, operation = "close"}, "command identity"),
            ("wrong schema", false, new {schemaVersion = "bubo-buffered-live-command/v0", operation = "close", ticket}, "command schema"),
            ("unknown operation", false, new {schemaVersion = schema, operation = "unknown", ticket}, "unknown operation"),
            ("missing audio fields", false, new {schemaVersion = schema, operation = "push-audio", ticket, frames = 4}, "missing, out-of-range or inapplicable"),
            ("inapplicable fields on a stale ticket", false, new {schemaVersion = schema, operation = "close",
                ticket = ticket with { Generation = 1 }, frames = 4}, "missing, out-of-range or inapplicable")
        ];
        foreach (var invalid in invalidCommands)
        {
            var endpoint = BufferedPerformancePipe.CreateEndpoint();
            var serving = BufferedPerformancePipe.ServeOnce(workspace, endpoint, time, cancellation, request);
            await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(cancellation);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            if (!invalid.Opening)
            {
                await Send(pipe, new {schemaVersion = schema, operation = "open", request});
                if (await reader.ReadLineAsync(cancellation) is null) throw new InvalidOperationException("The strict-wire fixture could not open.");
            }
            await Send(pipe, invalid.Request);
            var endedWithoutReply = await reader.ReadLineAsync(cancellation) is null;
            var rejected = false;
            try { _ = await serving.WaitAsync(cancellation); }
            catch (JsonException error) { rejected = error.Message.Contains(invalid.Reason, StringComparison.Ordinal); }
            check(rejected && endedWithoutReply, "the actual pipe closes without a recoverable reply for " + invalid.Name);
        }

        var closingEndpoint = BufferedPerformancePipe.CreateEndpoint();
        var closingServer = BufferedPerformancePipe.ServeOnce(workspace, closingEndpoint, time, cancellation, request);
        await using (var closing = new NamedPipeClientStream(".", closingEndpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await closing.ConnectAsync(cancellation);
            using var reader = new StreamReader(closing, leaveOpen: true);
            await Send(closing, new {schemaVersion = schema, operation = "open", request});
            if (await reader.ReadLineAsync(cancellation) is null) throw new InvalidOperationException("The expired-close fixture could not open.");
            time.Advance(TimeSpan.FromSeconds(9));
            await Send(closing, new {schemaVersion = schema, operation = "close", ticket});
            using var response = JsonDocument.Parse(await reader.ReadLineAsync(cancellation) ?? "null");
            check(response.RootElement.GetProperty("status").GetString() == "stale",
                "the actual pipe refuses to close a line whose matching ticket has expired");
        }
        check((await closingServer.WaitAsync(cancellation)).Terminal == "disconnected",
            "a matching but expired ticket cannot produce a successful closed outcome");
    }

    sealed class FailingReplyStream(byte[] commands) : Stream
    {
        internal const string Failure = "Fixture disconnects during the second read-audio response.";
        readonly MemoryStream input = new(commands, writable: false);
        int audioReplies;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => input.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (!buffer.Span.SequenceEqual("\n"u8))
            {
                using var reply = JsonDocument.Parse(buffer);
                if (reply.RootElement.GetProperty("operation").GetString() == "read-audio") audioReplies++;
            }
            return ValueTask.CompletedTask;
        }
        public override void Flush() { if (audioReplies == 2) throw new IOException(Failure); }
        public override Task FlushAsync(CancellationToken token) { Flush(); return Task.CompletedTask; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
    }

    static byte[] WriteWave(float[] samples, ushort channels)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * 4);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)3);
        writer.Write(channels);
        writer.Write(24_000);
        writer.Write(24_000 * channels * 4);
        writer.Write((ushort)(channels * 4));
        writer.Write((ushort)32);
        writer.Write("data"u8);
        writer.Write(samples.Length * 4);
        foreach (var sample in samples) writer.Write(sample);
        return buffer.ToArray();
    }

    sealed class TestTime : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(ticks);
        public void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }

    sealed class ExpiryTestClock : TimeProvider
    {
        static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ManualTimer? timer;
        int reads;
        bool expired;
        internal int AdvanceOnRead { get; init; }
        public override DateTimeOffset GetUtcNow()
        {
            if (++reads == AdvanceOnRead) Expire();
            return expired ? Start.AddSeconds(9) : Start;
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            timer = new ManualTimer(callback, state);
        internal void Expire()
        {
            expired = true;
            timer?.Fire();
        }

        sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            bool disposed;
            internal void Fire() { if (!disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class PcmExpiryStream(byte[] bytes, Action expire) : MemoryStream(bytes, writable: false)
    {
        bool triggered;
        public override int Read(Span<byte> buffer)
        {
            if (!triggered && Position >= 44)
            {
                triggered = true;
                expire();
            }
            return base.Read(buffer);
        }
    }
}
