using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

// A worker may process a completed take ahead of playback. AcceptedMaster is input
// progress. Only an independently validated terminal update proves full face coverage.
internal readonly record struct InferredFaceUpdate(Tick AcceptedMaster, BufferedFaceFrame? Frame = null,
    Tick? CoveredEnd = null);

/// <summary>
/// Bounded, nonblocking port over the owned worker. Copy offered PCM before retaining it.
/// A false offer or input completion changes no producer state. Only a covered terminal
/// update completes output; a false read may be temporary. Disposal requests retirement,
/// and the process owner waits for it separately.
/// </summary>
internal interface IIncrementalFaceSource : IDisposable
{
    bool TryOffer(ReadOnlyMemory<float> pcm);
    bool TryCompleteInput();
    bool TryRead(out InferredFaceUpdate update);
}

/// <summary>Playback of actual incrementally mapped provider frames for one admitted mono take.</summary>
internal sealed class InferredPerformanceTransport : ILocalPerformanceTransport
{
    const int MaximumPumpSteps = 4096;
    readonly object gate = new();
    readonly BufferedPerformanceTicket ticket;
    readonly LivePerformanceLimits limits;
    readonly TimeProvider time;
    readonly long openedAt;
    readonly DateTimeOffset expiresAt;
    readonly CancellationToken cancellation;
    readonly PerformanceLiveSession session;
    readonly IIncrementalFaceSource source;
    readonly float[] pcm, scratch, neutral;
    BufferedFaceFrame? preroll, pendingFace;
    long written, offered, acceptedMaster, solverRead, handed, presented, nextSequence;
    long lastObservedFace = long.MinValue, lastQueuedFace = -1;
    bool flushed, inputCompleted, sourceEnded, closed, retired, queuedDerivedOrigin;
    int sourceReleased;

    // Ownership of pcm and source transfers on successful construction.
    internal InferredPerformanceTransport(BufferedPerformanceTicket ticket, Clock clock, string rigFingerprint,
        IReadOnlyList<string> channels, ReadOnlySpan<float> neutral, float[] pcm, LivePerformanceLimits limits,
        DateTimeOffset expiresAt, IIncrementalFaceSource source, TimeProvider? time = null,
        CancellationToken cancellation = default)
    {
        this.time = time ?? TimeProvider.System;
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(pcm);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(source);
        var remaining = expiresAt - this.time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Inferred playback is missing current authorization for the exact take.");
        Timeline.ValidateClock(clock);
        if (limits.AudioChannels != 1 || limits.Rate != clock.Rate || clock.Rate is < 8000 or > 96_000
            || clock.Length.Value != pcm.LongLength || pcm.LongLength > limits.MaximumFrames
            || pcm.LongLength > (long)clock.Rate * PcmWave.MaximumSeconds
            || !Mixer.IsDigest(rigFingerprint) || channels.Count != neutral.Length
            || channels.Count is < 1 or > Mixer.MaximumChannels || channels.Any(id => !Mixer.IsSemanticId(id))
            || channels.Distinct(StringComparer.Ordinal).Count() != channels.Count
            || pcm.Any(sample => !Normalized(sample)))
            throw new InvalidOperationException("Inferred playback requires an exact bounded mono take and mapped face layout.");
        cancellation.ThrowIfCancellationRequested();
        remaining = expiresAt - this.time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Inferred playback authorization expired before opening the session.");

        this.ticket = ticket;
        this.limits = remaining < limits.Lifetime ? limits with { Lifetime = remaining } : limits;
        this.expiresAt = expiresAt;
        this.cancellation = cancellation;
        this.source = source;
        this.pcm = pcm;
        this.neutral = neutral.ToArray();
        openedAt = this.time.GetTimestamp();
        session = new PerformanceLiveSession(ticket.Session, ticket.Generation, this.limits, neutral, this.time);
        scratch = new float[limits.MaximumBlock];
        Info = new BufferedPerformanceInfo(ticket, clock, rigFingerprint, Array.AsReadOnly(channels.ToArray()),
            1, limits.MaximumBlock, this.limits.Lifetime);
    }

    public BufferedPerformanceInfo Info { get; }

    internal static void ValidateProviderCadence(Clock clock, LivePerformanceLimits limits, int providerRate)
    {
        Timeline.ValidateClock(clock);
        if (clock.Rate is < 8_000 or > 96_000 || limits.Rate != clock.Rate || providerRate is < 8_000 or > 96_000)
            throw new InvalidOperationException("Audio2Face startup requires supported provider and master sample rates.");

        // The regression packet format requires 60 Hz and permits at most one provider
        // sample of slack beyond the rounded-up callback period. An absolute clock
        // conversion can move a gap by one sample, so round the bounds outwards.
        const int regressionFramesPerSecond = 60;
        var nominalProviderMinimum = providerRate / regressionFramesPerSecond;
        var minimumNominalMasterSpacing = (long)nominalProviderMinimum * clock.Rate / providerRate;
        if (limits.MinimumFaceInterval < 1 || limits.MinimumFaceInterval > minimumNominalMasterSpacing)
            throw new InvalidOperationException("The minimum facial interval is incompatible with the Audio2Face cadence on the admitted master clock.");
        var maximumProviderGap = (providerRate + regressionFramesPerSecond - 1) / regressionFramesPerSecond + 1;
        var maximumMasterGap = ((long)maximumProviderGap * clock.Rate + providerRate - 1) / providerRate;

        // Reserve slots for the derived origin and the first pose to reach
        // look-ahead, plus every earlier pose at the enforced minimum interval.
        var threshold = Math.Min(limits.LookAhead, clock.Length.Value);
        var startupFrames = 2 + (threshold - 1 + limits.MinimumFaceInterval - 1) / limits.MinimumFaceInterval;
        if (limits.FacialCapacity < startupFrames)
            throw new InvalidOperationException("The facial ring cannot retain the derived origin and measured startup frames.");
        // Before audio drains, the ring must admit the full input block containing the
        // first usable face at or after look-ahead, including the worst provider gap.
        var startupBlockEnd = Math.Min(clock.Length.Value, threshold + maximumMasterGap - 1 + limits.MaximumBlock - 1);
        if (limits.Capacity < startupBlockEnd)
            throw new InvalidOperationException("The audio ring cannot admit the startup block at the Audio2Face cadence. Increase the audio ring capacity.");
    }

    public BufferedAudioAck PushAudio(BufferedPerformanceTicket active, long sequence, Tick start, int count)
    {
        try
        {
            lock (gate)
            {
                if (!Current(active)) return StaleAck(active);
                if (sequence != nextSequence || start.Value != written || flushed || count < 1 || count > limits.MaximumBlock
                    || count > pcm.LongLength - written)
                    throw new InvalidOperationException("The inferred audio packet repeated, skipped, or exceeded the authorized take.");
                Pump();
                if (!Current(active)) return StaleAck(active);
                var status = session.PushAudio(ticket.Session, ticket.Generation, sequence, start.Value,
                    pcm.AsSpan(checked((int)start.Value), count));
                if (status == LiveInputResult.Stale)
                {
                    Retire();
                    return StaleAck(active);
                }
                if (status == LiveInputResult.Accepted)
                {
                    written += count;
                    nextSequence++;
                    Pump();
                    if (!Current(active)) return StaleAck(active);
                }
                return new BufferedAudioAck(ticket, status, nextSequence, new Tick(written),
                    status == LiveInputResult.Accepted ? count : 0, Available());
            }
        }
        finally { ReleaseRetiredSource(); }
    }

    public int ReadForPlayback(BufferedPerformanceTicket active, Span<float> target)
    {
        if (target.Length is < 1 || target.Length > limits.MaximumBlock)
            throw new ArgumentException("The audio read exceeds the negotiated sample block.");
        try
        {
            lock (gate)
            {
                target.Clear();
                if (!Current(active)) return 0;
                Pump();
                if (!Current(active)) return 0;
                // Reaching the played endpoint ends the actor's line. Input acceptance
                // alone cannot make that endpoint playable.
                var ready = sourceEnded && lastQueuedFace == pcm.LongLength
                    ? solverRead : Math.Min(solverRead, pcm.LongLength - 1);
                var count = (int)Math.Min(target.Length, ready - handed);
                if (count == 0) return 0;
                var copied = session.ReadForPlayback(ticket.Session, ticket.Generation, target[..count]);
                handed += copied;
                return copied;
            }
        }
        finally { ReleaseRetiredSource(); }
    }

    public LivePoseResult Present(BufferedPerformanceTicket active, Tick played, Span<float> pose)
    {
        if (pose.Length != neutral.Length) throw new ArgumentException("The face pose differs from the negotiated channel layout.");
        try
        {
            lock (gate)
            {
                if (Current(active))
                {
                    if (played.Value < presented || played.Value > handed)
                        throw new InvalidOperationException("Inferred playback must present a monotone position of its own delivered audio.");
                    Pump();
                    while (Current(active))
                    {
                        var availableThrough = lastQueuedFace;
                        var result = session.Present(ticket.Session, ticket.Generation, played.Value, pose);
                        if (result == LivePoseResult.Stale) break;
                        presented = played.Value;
                        Pump();
                        // A cursor jump frees slots for older callbacks. Evaluate
                        // again while that refill brings the requested pose closer.
                        if (Current(active) && (availableThrough >= played.Value || availableThrough == lastQueuedFace))
                            return result;
                    }
                }
                neutral.AsSpan().CopyTo(pose);
                return LivePoseResult.Stale;
            }
        }
        finally { ReleaseRetiredSource(); }
    }

    public Tick Flush(BufferedPerformanceTicket active)
    {
        try
        {
            lock (gate)
            {
                if (!Current(active)) return new Tick(0);
                if (written != pcm.LongLength)
                    throw new InvalidOperationException("Queue the complete admitted inferred audio before flushing.");
                flushed = session.Flush(ticket.Session, ticket.Generation) == written;
                Pump();
                return new Tick(Current(active) && flushed ? written : 0);
            }
        }
        finally { ReleaseRetiredSource(); }
    }

    public bool Cancel(BufferedPerformanceTicket active)
    {
        if (active != ticket) return false;
        try
        {
            lock (gate) Retire();
            return true;
        }
        finally { ReleaseRetiredSource(); }
    }

    public bool Close(BufferedPerformanceTicket active)
    {
        try
        {
            lock (gate)
            {
                if (active != ticket) return false;
                if (!Current(active)) return closed;
                Pump();
                if (!Current(active)) return closed;
                if (!sourceEnded || lastQueuedFace != pcm.LongLength || offered != written)
                    throw new InvalidOperationException("The inferred provider has not proved complete facial coverage. Continue draining or cancel.");
                closed = session.Close(ticket.Session, ticket.Generation);
                Retire();
                return closed;
            }
        }
        finally { ReleaseRetiredSource(); }
    }

    public void Dispose() => _ = Cancel(ticket);

    public BufferedPerformanceProgress Progress()
    {
        lock (gate) return new BufferedPerformanceProgress(new Tick(written), new Tick(handed), new Tick(presented));
    }

    void Pump()
    {
        try
        {
            AdvanceSolver();
            OfferAudio();
            for (var step = 0; step < MaximumPumpSteps && Current(ticket) && QueuePendingFace() && !sourceEnded; step++)
            {
                if (!source.TryRead(out var update) || !Current(ticket)) return;
                Observe(update);
                AdvanceSolver();
            }
        }
        catch
        {
            Retire();
            throw;
        }
    }

    void OfferAudio()
    {
        for (var step = 0; step < MaximumPumpSteps && offered < written && Current(ticket); step++)
        {
            var count = (int)Math.Min(limits.MaximumBlock, written - offered);
            if (!source.TryOffer(pcm.AsMemory(checked((int)offered), count))) return;
            offered += count;
        }
        if (flushed && offered == written && !inputCompleted && !sourceEnded && Current(ticket))
            inputCompleted = source.TryCompleteInput();
    }

    void Observe(InferredFaceUpdate update)
    {
        if (update.AcceptedMaster.Value < acceptedMaster || update.AcceptedMaster.Value > pcm.LongLength)
            throw new InvalidDataException("Inferred worker audio progress is outside the approved master clock.");
        acceptedMaster = update.AcceptedMaster.Value;
        if (update.Frame is { } frame)
        {
            var position = frame.At.Value;
            if (position <= lastObservedFace || position > acceptedMaster || frame.Values is null
                || frame.Values.Length != neutral.Length || frame.Values.Any(value => !Normalized(value)))
                throw new InvalidDataException("Inferred worker emitted an invalid mapped frame.");
            lastObservedFace = position;
            var retained = frame with { Values = frame.Values.ToArray() };
            if (position < 0)
            {
                if (preroll is not null) Array.Clear(preroll.Values);
                preroll = retained;
            }
            else pendingFace = retained;
        }
        if (update.CoveredEnd is not { } end) return;
        if (end.Value != pcm.LongLength || acceptedMaster != end.Value || lastObservedFace != end.Value)
            throw new InvalidDataException("Inferred worker completion does not prove the exact approved terminal coverage.");
        sourceEnded = true;
    }

    void AdvanceSolver()
    {
        // A completed-take worker may have accepted future audio while the client still
        // owns approval of when to push it into this session.
        var ready = Math.Min(written, acceptedMaster);
        for (var step = 0; step < MaximumPumpSteps && solverRead < ready && Current(ticket); step++)
        {
            var count = (int)Math.Min(scratch.Length, ready - solverRead);
            var read = session.ReadForSolver(ticket.Session, ticket.Generation, scratch.AsSpan(0, count));
            Array.Clear(scratch, 0, count);
            if (read != count)
            {
                Retire();
                return;
            }
            solverRead += read;
        }
    }

    bool QueuePendingFace()
    {
        if (pendingFace is not { } frame) return true;
        var tick = frame.At.Value;
        if (tick > solverRead || tick == pcm.LongLength && !flushed) return false;
        if (lastQueuedFace < 0 && tick > 0)
        {
            var zero = frame.Values.ToArray();
            if (preroll is { } earlier)
            {
                var phase = -(double)earlier.At.Value / (tick - (double)earlier.At.Value);
                for (var index = 0; index < zero.Length; index++)
                    zero[index] = (float)(earlier.Values[index] + (zero[index] - earlier.Values[index]) * phase);
            }
            try
            {
                if (!AcceptFace(session.PushDerivedFaceOrigin(ticket.Session, ticket.Generation, zero), 0)) return false;
                queuedDerivedOrigin = true;
            }
            finally { Array.Clear(zero); }
        }
        if (lastQueuedFace >= 0 && !queuedDerivedOrigin && tick - lastQueuedFace < limits.MinimumFaceInterval
            && tick != pcm.LongLength)
            throw new InvalidDataException("Inferred facial timing exceeds the admitted presentation frame rate.");
        if (!AcceptFace(session.PushFace(ticket.Session, ticket.Generation, tick, frame.Values), tick)) return false;
        queuedDerivedOrigin = false;
        ClearPendingFace();
        return true;
    }

    bool AcceptFace(LiveInputResult result, long tick)
    {
        switch (result)
        {
            case LiveInputResult.Accepted:
                lastQueuedFace = tick;
                return true;
            case LiveInputResult.Stale:
                Retire();
                return false;
            default:
                return false;
        }
    }

    void ClearPendingFace()
    {
        if (pendingFace is not null) Array.Clear(pendingFace.Values);
        if (preroll is not null) Array.Clear(preroll.Values);
        pendingFace = preroll = null;
    }

    bool Current(BufferedPerformanceTicket active)
    {
        if (active != ticket || retired) return false;
        if (cancellation.IsCancellationRequested)
        {
            Retire();
            cancellation.ThrowIfCancellationRequested();
        }
        if (time.GetUtcNow() < expiresAt && time.GetElapsedTime(openedAt) < limits.Lifetime) return true;
        Retire();
        return false;
    }

    void Retire()
    {
        if (retired) return;
        Volatile.Write(ref retired, true);
        _ = session.Cancel(ticket.Session, ticket.Generation);
        Array.Clear(pcm);
        Array.Clear(scratch);
        ClearPendingFace();
    }

    void ReleaseRetiredSource()
    {
        if (Volatile.Read(ref retired) && Interlocked.Exchange(ref sourceReleased, 1) == 0)
            source.Dispose();
    }

    int Available() => (int)Math.Min(pcm.LongLength - written, limits.Capacity - (written - Math.Min(solverRead, handed)));
    static bool Normalized(float value) => float.IsFinite(value) && value is >= -1 and <= 1;
    static BufferedAudioAck StaleAck(BufferedPerformanceTicket active) =>
        new(active, LiveInputResult.Stale, 0, new Tick(0), 0, 0);
}
