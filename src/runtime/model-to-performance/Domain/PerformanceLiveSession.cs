namespace Bubo.Performance.Domain;

public enum LiveInputResult { Accepted, Backpressure, Stale }
public enum LivePoseResult { Waiting, Applied, Held, Released, Pause, Stale, Ended }
public enum LiveUnderrun { HoldThenRelease, Pause }

public sealed record LivePerformanceLimits(
    int Rate, int AudioChannels, int Capacity, int MaximumBlock, int FacialCapacity,
    int MinimumFaceInterval, int LookAhead, int Hold, int Release, long MaximumFrames,
    TimeSpan Lifetime, LiveUnderrun Underrun);

/// <summary>Bounded single-line state for local provider and game audio ports.</summary>
public sealed class PerformanceLiveSession
{
    sealed record Face(long Tick, float[] Values);

    readonly object sync = new();
    readonly LivePerformanceLimits limits;
    readonly float[] audio;
    readonly float[] neutral;
    readonly Queue<Face> future;
    readonly TimeProvider clock;
    readonly long openedAt;
    Face? held;
    long position, written, solverRead, playbackRead, lastFace = -1, sequence;
    bool started, flushed, retired, closed;

    public PerformanceLiveSession(Guid session, long generation, LivePerformanceLimits limits,
        ReadOnlySpan<float> neutral, TimeProvider? clock = null)
    {
        ValidateProfile(session, generation, limits, neutral);
        Session = session;
        Generation = generation;
        this.limits = limits;
        this.clock = clock ?? TimeProvider.System;
        openedAt = this.clock.GetTimestamp();
        this.neutral = neutral.ToArray();
        audio = new float[checked(limits.Capacity * limits.AudioChannels)];
        future = new Queue<Face>(limits.FacialCapacity);
    }

    public static void ValidateProfile(Guid session, long generation, LivePerformanceLimits limits, ReadOnlySpan<float> neutral)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (session == Guid.Empty || generation < 1 || limits.Rate is < 8_000 or > 192_000
            || limits.AudioChannels is < 1 or > 2 || limits.Capacity < 2 || limits.Capacity > limits.Rate * 30
            || limits.MaximumBlock < 1 || limits.MaximumBlock > limits.Capacity
            || limits.FacialCapacity is < 2 or > 4096 || limits.LookAhead < 1 || limits.LookAhead > limits.Capacity
            || limits.MinimumFaceInterval < 1 || limits.MinimumFaceInterval > limits.Rate
            || limits.Hold < 0 || limits.Hold > limits.Rate || limits.Release < 1 || limits.Release > limits.Rate
            || limits.MaximumFrames < limits.LookAhead || limits.MaximumFrames > 600L * limits.Rate
            || limits.Lifetime <= TimeSpan.Zero || limits.Lifetime > TimeSpan.FromMinutes(15)
            || !Enum.IsDefined(limits.Underrun) || neutral.IsEmpty || neutral.Length > 256)
            throw new ArgumentException("Invalid bounded live performance profile.");
        var startupFrames = 1L + (limits.LookAhead + (long)limits.MinimumFaceInterval - 1) / limits.MinimumFaceInterval;
        if (limits.FacialCapacity < startupFrames)
            throw new ArgumentException("The facial buffer cannot reach the selected look-ahead at its declared maximum frame rate.");
        var latestStartupTick = limits.LookAhead + (long)limits.MinimumFaceInterval - 1;
        // Admission is atomic for each producer block. The block crossing the ready tick can end later than that tick.
        var latestStartupBlockEnd = latestStartupTick + limits.MaximumBlock - 1;
        if (limits.Capacity < Math.Min(latestStartupBlockEnd, limits.MaximumFrames))
            throw new ArgumentException("The audio buffer cannot admit the entire block that reaches the selected startup look-ahead.");
        CheckNormalized(neutral);
    }

    public Guid Session { get; }
    public long Generation { get; }

    public LiveInputResult PushAudio(Guid session, long generation, long sequence, long start, ReadOnlySpan<float> samples)
    {
        lock (sync)
        {
            if (!Active(session, generation)) return LiveInputResult.Stale;
            var frames = ValidateBlock(samples.Length);
            if (flushed || sequence != this.sequence || start != written || frames > limits.MaximumFrames - written)
                throw new InvalidOperationException("Live audio sequence, position, length or flush state changed.");
            if (frames > limits.Capacity - (written - Math.Min(solverRead, playbackRead)))
                return LiveInputResult.Backpressure;
            CheckNormalized(samples);
            var offset = BufferOffset(written);
            var first = Math.Min(samples.Length, audio.Length - offset);
            samples[..first].CopyTo(audio.AsSpan(offset));
            samples[first..].CopyTo(audio);
            written += frames;
            this.sequence++;
            return LiveInputResult.Accepted;
        }
    }

    public int ReadForSolver(Guid session, long generation, Span<float> target)
    {
        lock (sync) return Active(session, generation) ? ReadAudio(ref solverRead, target) : 0;
    }

    public int ReadForPlayback(Guid session, long generation, Span<float> target)
    {
        lock (sync)
        {
            if (!Active(session, generation)) return 0;
            var threshold = flushed ? Math.Min(limits.LookAhead, written) : limits.LookAhead;
            if (!started && (written < threshold || lastFace < threshold || threshold == 0)) return 0;
            var frames = ReadAudio(ref playbackRead, target);
            started |= frames > 0;
            return frames;
        }
    }

    public LiveInputResult PushFace(Guid session, long generation, long tick, ReadOnlySpan<float> values)
        => PushFace(session, generation, tick, values, derivedStart: false);

    // A held or interpolated origin is a boundary key outside the measured cadence.
    public LiveInputResult PushDerivedFaceOrigin(Guid session, long generation, ReadOnlySpan<float> values)
        => PushFace(session, generation, 0, values, derivedStart: true);

    bool lastFaceWasDerivedOrigin;

    LiveInputResult PushFace(Guid session, long generation, long tick, ReadOnlySpan<float> values, bool derivedStart)
    {
        lock (sync)
        {
            if (!Active(session, generation)) return LiveInputResult.Stale;
            if ((lastFace < 0 && tick != 0) || tick <= lastFace || tick > solverRead || values.Length != neutral.Length
                || (lastFace >= 0 && !lastFaceWasDerivedOrigin && tick - lastFace < limits.MinimumFaceInterval
                    && !(flushed && tick == written)))
                throw new InvalidOperationException("Live facial clock, ordering or channel count changed.");
            if (future.Count >= limits.FacialCapacity) return LiveInputResult.Backpressure;
            CheckNormalized(values);
            future.Enqueue(new Face(tick, values.ToArray()));
            lastFace = tick;
            lastFaceWasDerivedOrigin = derivedStart;
            return LiveInputResult.Accepted;
        }
    }

    public LivePoseResult Present(Guid session, long generation, long played, Span<float> face)
    {
        lock (sync)
        {
            if (!Active(session, generation)) return LivePoseResult.Stale;
            if (face.Length != neutral.Length || played < position || played > playbackRead)
                throw new InvalidOperationException("Live playback must use the monotone presented position of its own audio.");
            position = played;
            if (!started)
            {
                neutral.AsSpan().CopyTo(face);
                return LivePoseResult.Waiting;
            }
            while (future.TryPeek(out var sample) && sample.Tick <= played) held = future.Dequeue();
            if (flushed && played == written)
            {
                neutral.AsSpan().CopyTo(face);
                return LivePoseResult.Ended;
            }
            if (held is not { } previous)
            {
                neutral.AsSpan().CopyTo(face);
                return LivePoseResult.Waiting;
            }
            if (future.TryPeek(out var next))
            {
                Interpolate(previous.Values, next.Values, (double)(played - previous.Tick) / (next.Tick - previous.Tick), face);
                return LivePoseResult.Applied;
            }
            var lost = played - previous.Tick;
            if (lost == 0)
            {
                previous.Values.AsSpan().CopyTo(face);
                return LivePoseResult.Applied;
            }
            if (limits.Underrun == LiveUnderrun.Pause || lost <= limits.Hold)
            {
                previous.Values.AsSpan().CopyTo(face);
                return limits.Underrun == LiveUnderrun.Pause ? LivePoseResult.Pause : LivePoseResult.Held;
            }
            Interpolate(previous.Values, neutral, Math.Min(1, (double)(lost - limits.Hold) / limits.Release), face);
            return LivePoseResult.Released;
        }
    }

    public long Flush(Guid session, long generation)
    {
        lock (sync)
        {
            if (!Active(session, generation)) return 0;
            if (written == 0) throw new InvalidOperationException("An empty live line cannot be flushed.");
            flushed = true;
            return written;
        }
    }

    public bool Cancel(Guid session, long generation)
    {
        lock (sync)
        {
            if (session != Session || generation != Generation) return false;
            Retire();
            return true;
        }
    }

    public bool Close(Guid session, long generation)
    {
        lock (sync)
        {
            if (session != Session || generation != Generation) return false;
            if (!Active(session, generation)) return closed;
            if (!flushed || position != written)
                throw new InvalidOperationException("Flush and drain the live line before closing, or cancel it.");
            closed = true;
            Retire();
            return true;
        }
    }

    bool Active(Guid session, long generation)
    {
        if (retired || session != Session || generation != Generation) return false;
        if (clock.GetElapsedTime(openedAt) < limits.Lifetime) return true;
        Retire();
        return false;
    }

    void Retire()
    {
        if (retired) return;
        retired = true;
        Array.Clear(audio);
        if (held is { } previous) Array.Clear(previous.Values);
        foreach (var pending in future) Array.Clear(pending.Values);
        held = null;
        future.Clear();
    }

    int ReadAudio(ref long cursor, Span<float> target)
    {
        var frames = (int)Math.Min(ValidateBlock(target.Length), written - cursor);
        var count = frames * limits.AudioChannels;
        var offset = BufferOffset(cursor);
        var first = Math.Min(count, audio.Length - offset);
        audio.AsSpan(offset, first).CopyTo(target);
        audio.AsSpan(0, count - first).CopyTo(target[first..]);
        cursor += frames;
        return frames;
    }

    int BufferOffset(long frame) => (int)(frame % limits.Capacity) * limits.AudioChannels;

    int ValidateBlock(int size)
    {
        var frames = size / limits.AudioChannels;
        if (frames < 1 || frames > limits.MaximumBlock || size % limits.AudioChannels != 0)
            throw new ArgumentException("Invalid live audio block dimensions.");
        return frames;
    }

    static void CheckNormalized(ReadOnlySpan<float> values)
    {
        foreach (var value in values)
            if (!float.IsFinite(value) || value is < -1 or > 1)
                throw new ArgumentException("Invalid normalized live sample.");
    }

    static void Interpolate(ReadOnlySpan<float> left, ReadOnlySpan<float> right, double amount, Span<float> output)
    {
        for (var index = 0; index < output.Length; index++)
            output[index] = (float)(left[index] + (right[index] - left[index]) * amount);
    }
}
