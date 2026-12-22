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

    sealed record AdmittedLiveSpeech(AdmittedSpeech Speech, BufferedPerformanceTicket Ticket,
        LivePerformanceLimits Limits, string RigFingerprint, string[] Channels, float[] Neutral, DateTimeOffset ExpiresAt,
        Action Revalidate);

    async Task<object> StreamInferredSpeech(BufferedStreamRequest selection, FileIdentity request, string requestId,
        CancellationToken cancellation)
    {
        var open = Registered<Audio2FaceLiveOpen>(selection.Open, "input", 65_536);
        if (open.SchemaVersion != Audio2FaceLiveSchema || !open.OptIn || open.Ticket.Session == Guid.Empty
            || open.Ticket.Generation is < 1 or > 9_007_199_254_740_991)
            throw new InvalidOperationException("The registered Audio2Face session must select a valid opted-in actor generation.");

        cancellation.ThrowIfCancellationRequested();
        var folder = context.StateRoot + "/audio2face/live/" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(folder));
        var started = PerformanceJson.Write(workspace, folder + "/started.json", new
        {
            schemaVersion = "bubo-audio2face-live-attempt/v1", request, selection.Open, open.Ticket,
            hostContextSha256 = context.ContextSha256, runtimeBuildSha256 = buildSha256, startedAt = DateTimeOffset.UtcNow
        });
        using var pipe = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var retirement = CancellationTokenSource.CreateLinkedTokenSource(pipe.Token);
        BufferedPerformanceProgress progress = new(new Tick(0), new Tick(0), new Tick(0));
        BufferedPipeOutcome? outcome = null;
        Audio2FaceLiveWorker? worker = null;
        string? workerAttempt = null;
        Task? reader = null;
        Task? monitor = null;
        Exception? failure = null;

        ILocalPerformanceTransport OpenTransport(Hephaera.AssetProduction.Workspace _, FileIdentity exactOpen,
            TimeProvider? time, CancellationToken token)
        {
            var admitted = AdmitLiveSpeech(exactOpen, requestId, token);
            var input = admitted.Speech.Input;
            workerAttempt = input.Attempt;
            retirement.CancelAfter(admitted.Limits.Lifetime);
            worker = speech.StartLive(input, admitted.Revalidate, reserveToken =>
            {
                admitted.Revalidate();
                return admitted.Speech.Reserve(reserveToken);
            }, retirement.Token);
            var source = new Audio2FacePacketSource(worker, input, admitted.Channels, admitted.Neutral,
                admitted.Limits.FacialCapacity, retirement);
            reader = source.Completion;
            monitor = RetireOnReaderFailure(reader);
            return new InferredPerformanceTransport(admitted.Ticket, input.Clock, admitted.RigFingerprint,
                admitted.Channels, admitted.Neutral, worker.PlayableAudio.Samples, admitted.Limits, admitted.ExpiresAt,
                source, time, token);
        }

        async Task RetireOnReaderFailure(Task completion)
        {
            try { await completion; }
            catch (OperationCanceledException) when (retirement.IsCancellationRequested) { }
            catch { pipe.Cancel(); }
        }

        try
        {
            outcome = await BufferedPerformancePipe.ServeOnce(workspace, selection.Endpoint, null, pipe.Token,
                selection.Open, counters => progress = counters, OpenTransport);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            retirement.Cancel();
            foreach (var pending in new[] { reader, worker?.Completion })
            {
                if (pending is null) continue;
                try { await pending; }
                catch (OperationCanceledException) when (retirement.IsCancellationRequested) { }
                catch (Exception error) { if (failure is null or OperationCanceledException) failure = error; }
            }
            if (monitor is not null) await monitor;
            if (worker is not null) Array.Clear(worker.PlayableAudio.Samples);
        }

        var terminal = failure switch
        {
            OperationCanceledException => "interrupted",
            not null => "failed",
            _ => outcome!.Terminal
        };
        var evidence = PerformanceJson.Write(workspace, folder + "/outcome.json", new
        {
            schemaVersion = "bubo-audio2face-live-outcome/v1", started, terminal, open.Ticket, progress,
            workerAttempt, finishedAt = DateTimeOffset.UtcNow
        });
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return new { stage = "inferred-session-ended", profile = Audio2FaceRegressionBackend, terminal,
            open.Ticket, progress, evidence, qualified = false };
    }

    AdmittedLiveSpeech AdmitLiveSpeech(FileIdentity openReference, string requestId, CancellationToken cancellation)
    {
        var open = Registered<Audio2FaceLiveOpen>(openReference, "input", 65_536);
        if (open.SchemaVersion != Audio2FaceLiveSchema || !open.OptIn)
            throw new InvalidOperationException("Incremental Audio2Face requires an explicit opt-in for one authorized line.");

        var admission = Registered<Audio2FaceLiveAdmission>(open.Admission, "rights", 65_536);
        var now = DateTimeOffset.UtcNow;
        if (admission.SchemaVersion != Audio2FaceLiveAdmissionSchema || admission.Task != context.TaskId
            || admission.Purpose != Audio2FaceLivePurpose || !admission.Authorized || admission.ExpiresAt <= now
            || admission.Speech != open.Speech || admission.Rig != open.Rig)
            throw new InvalidOperationException("Incremental playback requires a current decision for the exact take, inference selection and rig.");

        var admitted = AdmitSpeech(open.Speech, requestId, cancellation);
        var rig = Registered<Rig>(open.Rig, "input", 1_048_576);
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
        var providerCount = (clock.Length.Value * providerRate + clock.Rate - 1) / clock.Rate;
        var workingBytes = 512 * 1024L + sizeof(float) * (clock.Length.Value + providerCount + limits.Capacity + limits.MaximumBlock)
            + (limits.FacialCapacity + 257L) * (128 + (long)channels.Length * sizeof(float));
        if (context.MaxPrivateBytes is long budget && workingBytes > budget)
            throw new InvalidOperationException("Incremental Audio2Face decoded audio and playback queues exceed the declared memory budget.");

        var expiresAt = admitted.ExpiresAt < admission.ExpiresAt ? admitted.ExpiresAt : admission.ExpiresAt;
        var remaining = expiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Incremental Audio2Face authorization expired before the session opened.");
        if (limits.Lifetime > remaining) limits = limits with { Lifetime = remaining };
        void Revalidate()
        {
            if (expiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired before execution.");
            admitted.Revalidate();
            if (expiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Incremental Audio2Face authorization expired during verification.");
        }
        Revalidate();
        return new AdmittedLiveSpeech(admitted, open.Ticket, limits, rig.RigFingerprint, channels, neutral, expiresAt, Revalidate);
    }
}
