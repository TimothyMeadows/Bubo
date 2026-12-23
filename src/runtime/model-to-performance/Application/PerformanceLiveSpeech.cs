using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

internal sealed record Audio2FaceLiveOpen(string SchemaVersion, bool OptIn, BufferedPerformanceTicket Ticket,
    SpeechRequest Speech, FileIdentity Rig, FileIdentity Admission, LivePerformanceLimits Limits);

internal sealed record Audio2FaceLiveAdmission(string SchemaVersion, string Task, string Purpose, bool Authorized,
    DateTimeOffset ExpiresAt, SpeechRequest Speech, FileIdentity Rig);

public sealed partial class PerformanceService
{
    const string Audio2FaceLiveSchema = "bubo-audio2face-live-open/v1";
    const string Audio2FaceLiveAdmissionSchema = "bubo-audio2face-live-admission/v1";
    const string Audio2FaceLivePurpose = "model-to-performance-audio2face-live";
    internal const string LiveOutcomeWriteDiagnostic = "bubo-audio2face-live-outcome-write-failure";
    internal Action<BufferedPipeOutcome>? ObserveLiveTerminalReply { get; init; }

    sealed record AdmittedLiveSpeech(AdmittedSpeech Speech, BufferedPerformanceTicket Ticket,
        LivePerformanceLimits Limits, string RigFingerprint, string[] Channels, float[] Neutral, DateTimeOffset ExpiresAt,
        Action<CancellationToken> VerifyPlaybackAuthority);

    async Task<object> StreamInferredSpeech(BufferedStreamRequest selection, FileIdentity request, string requestId,
        CancellationToken cancellation)
    {
        var open = Registered<Audio2FaceLiveOpen>(selection.Open, "input", 65_536, cancellation: cancellation);
        if (open.Speech.Conditioning is not null)
            throw new InvalidOperationException("Internal Audio2Emotion conditioning is only available for offline Audio2Face speech.");
        if (open.SchemaVersion != Audio2FaceLiveSchema || !open.OptIn || open.Ticket.Session == Guid.Empty
            || open.Ticket.Generation is < 1 or > 9_007_199_254_740_991)
            throw new InvalidOperationException("The registered Audio2Face session must select a valid opted-in actor generation.");

        cancellation.ThrowIfCancellationRequested();
        var folder = context.StateRoot + "/audio2face/live/" + Guid.NewGuid().ToString("N");
        Hephaera.AssetProduction.PrivateAttemptDirectory.Create(workspace.ResolveWrite(folder));
        var started = PerformanceJson.Write(workspace, folder + "/started.json", new
        {
            schemaVersion = "bubo-audio2face-live-attempt/v1", request, selection.Open, open.Ticket,
            hostContextSha256 = context.ContextSha256, runtimeBuildSha256 = buildSha256, startedAt = DateTimeOffset.UtcNow
        });
        using var pipe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var retirement = CancellationTokenSource.CreateLinkedTokenSource(pipe.Token);
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(retirement.Token);
        using var cooperativeStop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        using var deadlineRegistration = deadline.Token.Register(pipe.Cancel);
        CancellationTokenRegistration endpointRegistration = default;
        BufferedPerformanceProgress progress = new(new Tick(0), new Tick(0), new Tick(0));
        BufferedPipeOutcome? outcome = null;
        Audio2FaceLiveWorker? worker = null;
        string? workerAttempt = null;
        Task? reader = null;
        Task? authorityWatcher = null;
        Task? readerMonitor = null;
        Task? workerMonitor = null;
        Action? verifyPlaybackAuthority = null;
        Func<bool, FileIdentity?>? verifyReservation = null;
        Exception? failure = null;

        ILocalPerformanceTransport OpenTransport(Hephaera.AssetProduction.Workspace _, FileIdentity exactOpen,
            TimeProvider? time, CancellationToken token)
        {
            endpointRegistration = token.Register(retirement.Cancel);
            var admitted = AdmitLiveSpeech(request, exactOpen, requestId, retirement.Token);
            verifyReservation = required => required ? admitted.Speech.VerifyClaim() : admitted.Speech.VerifyIssuedClaim();
            var input = admitted.Speech.Input with { LaunchDeadline = admitted.ExpiresAt };
            workerAttempt = input.Attempt;
            var remaining = admitted.ExpiresAt - (time ?? TimeProvider.System).GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Incremental Audio2Face access expired before opening playback.");
            deadline.CancelAfter(remaining);
            authorityWatcher = WatchAuthority(admitted.VerifyPlaybackAuthority, retirement.Token);
            var startedWorker = speech.StartLive(input, () => admitted.VerifyPlaybackAuthority(retirement.Token), async reserveToken =>
            {
                using var activeReservation = CancellationTokenSource.CreateLinkedTokenSource(reserveToken, retirement.Token);
                admitted.VerifyPlaybackAuthority(activeReservation.Token);
                await admitted.Speech.Reserve(activeReservation.Token);
            }, cooperativeStop.Token, retirement.Token);
            worker = startedWorker;
            workerMonitor = InterruptOnFailure(startedWorker.Completion, retirement.Token, cooperativeStop.Token);
            verifyPlaybackAuthority = () =>
            {
                admitted.VerifyPlaybackAuthority(pipe.Token);
                if (startedWorker.Completion.IsFaulted)
                    throw new IOException("The owned Audio2Face worker failed.", startedWorker.Completion.Exception);
            };
            var source = new Audio2FacePacketSource(startedWorker, input, admitted.Channels, admitted.Neutral,
                admitted.Limits.FacialCapacity, playback);
            reader = source.Completion;
            readerMonitor = InterruptOnFailure(reader, playback.Token);
            return new InferredPerformanceTransport(admitted.Ticket, input.Clock, admitted.RigFingerprint,
                admitted.Channels, admitted.Neutral, startedWorker.PlayableAudio.Samples, admitted.Limits, admitted.ExpiresAt,
                source, time, retirement.Token);
        }

        async Task InterruptOnFailure(Task completion, CancellationToken stopped, CancellationToken beforeLaunchStop = default)
        {
            try { await completion; }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            catch (OperationCanceledException error) when (beforeLaunchStop.IsCancellationRequested
                && error.CancellationToken == beforeLaunchStop) { }
            catch { pipe.Cancel(); }
        }

        async Task WatchAuthority(Action<CancellationToken> verifyAuthority, CancellationToken token)
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while (await timer.WaitForNextTickAsync(token)) verifyAuthority(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch
            {
                pipe.Cancel();
                throw;
            }
        }

        void VerifyTerminal(string operation)
        {
            var claim = verifyReservation!.Invoke(operation == "close");
            if (operation != "cancel") return;
            if (claim is null || worker?.GuardianOutcome is null)
            {
                retirement.Cancel();
                return;
            }

            // The pipe has retired its exact accepted ticket and released its
            // packet reader. Keep native authority enforced during the bounded stop.
            verifyPlaybackAuthority!.Invoke();
            cooperativeStop.Cancel();
        }

        async Task WaitForRetirement(Task? pending, CancellationToken stopped, CancellationToken beforeLaunchStop = default)
        {
            if (pending is null) return;
            try { await pending; }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            catch (OperationCanceledException error) when (beforeLaunchStop.IsCancellationRequested
                && error.CancellationToken == beforeLaunchStop) { }
            catch (Exception error) { if (failure is null or OperationCanceledException) failure = error; }
        }

        try
        {
            outcome = await BufferedPerformancePipe.ServeOnce(workspace, selection.Endpoint, null, pipe.Token,
                selection.Open, counters => progress = counters, OpenTransport, () => verifyPlaybackAuthority!.Invoke(),
                verifyTerminal: VerifyTerminal);
            if (outcome.Terminal is "closed" or "canceled") ObserveLiveTerminalReply?.Invoke(outcome);
            if (outcome.Terminal == "closed") verifyPlaybackAuthority!.Invoke();
        }
        catch (Exception error) { failure = error; }
        finally
        {
            playback.Cancel();
            var waitForCooperativeStop = failure is null && outcome?.Terminal == "canceled" && cooperativeStop.IsCancellationRequested;
            if (!waitForCooperativeStop) retirement.Cancel();
            await WaitForRetirement(reader, playback.Token);
            await WaitForRetirement(worker?.Completion, retirement.Token, waitForCooperativeStop ? cooperativeStop.Token : default);
            if (waitForCooperativeStop && retirement.IsCancellationRequested)
                failure ??= new OperationCanceledException(retirement.Token);
            if (waitForCooperativeStop && failure is null)
            {
                try
                {
                    verifyPlaybackAuthority!.Invoke();
                    if (worker?.GuardianOutcome is { IsCompletedSuccessfully: true } observedStop
                        && observedStop.Result is { Status: "canceled", NativeRetired: true })
                    {
                        var verifyStopped = worker.VerifyStoppedPackets
                            ?? throw new InvalidOperationException("Cooperative stop requires a verified incomplete callback stream.");
                        verifyStopped(retirement.Token);
                        verifyPlaybackAuthority!.Invoke();
                    }
                }
                catch (Exception error) { failure = error; }
            }
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            retirement.Cancel();
            await WaitForRetirement(authorityWatcher, retirement.Token);
            if (readerMonitor is not null) await readerMonitor;
            if (workerMonitor is not null) await workerMonitor;
            endpointRegistration.Dispose();
            if (worker is not null) Array.Clear(worker.PlayableAudio.Samples);
        }

        var closed = failure is null && outcome?.Terminal == "closed";
        if (closed && cancellation.IsCancellationRequested) failure = new OperationCanceledException(cancellation);
        FileIdentity? claim = null;
        try
        {
            claim = closed && failure is null ? verifyReservation!.Invoke(true) : verifyReservation?.Invoke(false);
        }
        catch (Exception error) { failure ??= error; }
        var terminal = failure switch
        {
            OperationCanceledException => "interrupted",
            not null => "failed",
            _ => outcome!.Terminal
        };
        var guardian = worker?.GuardianOutcome is { IsCompletedSuccessfully: true } observed ? observed.Result : null;
        var nativeStop = terminal == "canceled" && claim is not null && cooperativeStop.IsCancellationRequested
            && guardian is { NativeRetired: true, Status: "canceled" or "stop-timeout" }
            ? new { guardianJobId = guardian.Id, disposition = guardian.Status == "canceled" ? "cooperative" : "forced-retirement" }
            : null;
        FileIdentity? evidence = null;
        try
        {
            evidence = PerformanceJson.Write(workspace, folder + "/outcome.json", new
            {
                schemaVersion = "bubo-audio2face-live-outcome/v1", started, terminal, open.Ticket, progress,
                workerAttempt, claim, nativeStop, finishedAt = DateTimeOffset.UtcNow
            });
        }
        catch (Exception publicationFailure) when (failure is not null)
        {
            const int maximumDiagnosticLength = 512;
            var diagnostic = publicationFailure.GetType().Name + ": " + publicationFailure.Message;
            failure.Data[LiveOutcomeWriteDiagnostic] = diagnostic[..Math.Min(diagnostic.Length, maximumDiagnosticLength)];
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return new { stage = "inferred-session-ended", profile = Audio2FaceRegressionBackend, terminal,
            open.Ticket, progress, evidence = evidence!, qualified = false };
    }

    AdmittedLiveSpeech AdmitLiveSpeech(FileIdentity requestReference, FileIdentity openReference, string requestId, CancellationToken cancellation)
    {
        var open = Registered<Audio2FaceLiveOpen>(openReference, "input", 65_536, cancellation: cancellation);
        if (open.SchemaVersion != Audio2FaceLiveSchema || !open.OptIn)
            throw new InvalidOperationException("Incremental Audio2Face requires an explicit opt-in for one authorized line.");
        if (open.Speech.Backend is not (null or Audio2FaceRegressionBackend))
            throw new InvalidOperationException("Incremental Audio2Face requires the regression profile.");

        var admission = Registered<Audio2FaceLiveAdmission>(open.Admission, "rights", 65_536, cancellation: cancellation);
        var now = DateTimeOffset.UtcNow;
        if (admission.SchemaVersion != Audio2FaceLiveAdmissionSchema || admission.Task != context.TaskId
            || admission.Purpose != Audio2FaceLivePurpose || !admission.Authorized || admission.ExpiresAt <= now
            || admission.Speech != open.Speech || admission.Rig != open.Rig)
            throw new InvalidOperationException("Incremental playback requires a current decision for the exact take, inference selection and rig.");

        void VerifyLiveDecision(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (admission.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired during verification.");
            context.VerifyBoundedReference(open.Admission.Path, "rights", open.Admission.Sha256, 65_536, token);
            if (admission.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired during verification.");
        }
        var dispatch = new SpeechDispatchMetadata(requestReference, openReference, open.Rig);
        var admitted = AdmitSpeech(open.Speech, requestId, dispatch, cancellation, VerifyLiveDecision, open.Admission);
        var rig = Registered<Rig>(open.Rig, "input", 1_048_576, cancellation: cancellation);
        var rigChannels = Mixer.ValidateRig(rig);
        var bindings = admitted.Input.Mapping.Bindings.OrderBy(binding => binding.Channel, StringComparer.Ordinal).ToArray();
        var channels = bindings.Select(binding => binding.Channel).ToArray();
        var neutral = bindings.Select(binding => (float)binding.Neutral).ToArray();
        if (bindings.Any(binding => !rigChannels.TryGetValue(binding.Channel, out var channel)
            || channel.Region != "articulation" || channel.Neutral != binding.Neutral))
            throw new InvalidOperationException("Live speech channels and neutral values must match the rig's approved articulation controls.");

        var clock = admitted.Input.Clock;
        var limits = open.Limits;
        PerformanceLiveSession.ValidateProfile(open.Ticket.Session, open.Ticket.Generation, limits, neutral);
        if (limits.Rate != clock.Rate || limits.AudioChannels != 1 || clock.Length.Value > limits.MaximumFrames
            || clock.Length.Value > (long)PcmWave.MaximumSeconds * clock.Rate)
            throw new InvalidOperationException("Incremental Audio2Face requires the exact mono playable clock within its duration and memory limits.");
        var providerRate = admitted.Input.Installation.SamplingRate;
        InferredPerformanceTransport.ValidateProviderCadence(clock, limits, providerRate);
        var providerCount = (clock.Length.Value * providerRate + clock.Rate - 1) / clock.Rate;
        var workingBytes = 512 * 1024L + sizeof(float) * (clock.Length.Value + providerCount + limits.Capacity + limits.MaximumBlock)
            + (limits.FacialCapacity + 257L) * (128 + (long)channels.Length * sizeof(float));
        if (context.MaxPrivateBytes is long budget && workingBytes > budget)
            throw new InvalidOperationException("Incremental Audio2Face decoded audio and playback queues exceed the declared memory budget.");

        now = DateTimeOffset.UtcNow;
        var expiresAt = new[] { admitted.ExpiresAt, admission.ExpiresAt, now + limits.Lifetime }.Min();
        var remaining = expiresAt - now;
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Incremental Audio2Face authorization expired before the session opened.");
        if (limits.Lifetime > remaining) limits = limits with { Lifetime = remaining };
        void VerifyPlaybackAuthority(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (expiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired during playback.");
            admitted.VerifyPlaybackAuthority(token);
            if (expiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired during verification.");
        }
        VerifyPlaybackAuthority(cancellation);
        return new AdmittedLiveSpeech(admitted, open.Ticket, limits, rig.RigFingerprint, channels, neutral,
            expiresAt, VerifyPlaybackAuthority);
    }
}
