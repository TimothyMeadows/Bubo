using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed record BufferedPerformanceTicket(Guid Session, long Generation);

public sealed record BufferedPerformanceOpen(string SchemaVersion, bool OptIn, BufferedPerformanceTicket Ticket,
    FileIdentity Wav, FileIdentity Face, FileIdentity Admission, Tick PlayableStart, Tick PlayableEnd,
    LivePerformanceLimits Limits);

public sealed record BufferedPerformanceAdmission(string SchemaVersion, string Task, string Purpose, bool Authorized,
    DateTimeOffset ExpiresAt, FileIdentity Wav, FileIdentity Face, Tick PlayableStart, Tick PlayableEnd);

public sealed record BufferedFaceFrame(Tick At, float[] Values);

public sealed record BufferedFaceTake(string SchemaVersion, string RigFingerprint, Clock Clock, string[] Channels,
    float[] Neutral, BufferedFaceFrame[] Frames);

public sealed record BufferedPerformanceInfo(BufferedPerformanceTicket Ticket, Clock Clock, string RigFingerprint,
    IReadOnlyList<string> Channels, int AudioChannels, int MaximumBlock, TimeSpan Lifetime);

public sealed record BufferedAudioAck(BufferedPerformanceTicket Ticket, LiveInputResult Status, long NextSequence, Tick NextStart,
    int AcceptedFrames, int AvailableFrames);

public sealed record BufferedPerformanceProgress(Tick Queued, Tick HandedToPlayback, Tick Presented);

/// <summary>A local, prepared-take port for one approved PCM line and its verified face timeline.</summary>
public sealed class BufferedPerformanceTransport : IDisposable
{
    const string Purpose = "model-to-performance-buffered-live";
    readonly object gate = new();
    readonly BufferedPerformanceTicket ticket;
    readonly LivePerformanceLimits limits;
    readonly TimeProvider time;
    readonly long openedAt;
    readonly DateTimeOffset expiresAt;
    readonly PerformanceLiveSession session;
    readonly float[] pcm, scratch, neutral;
    readonly BufferedFaceFrame[] frames;
    long nextSequence, written, read, presented;
    int nextFace, poseSegment;
    bool flushed, retired, closed;

    BufferedPerformanceTransport(BufferedPerformanceOpen request, BufferedPerformanceAdmission admission,
        BufferedFaceTake take, float[] pcm, TimeProvider time)
    {
        this.pcm = pcm;
        neutral = take.Neutral;
        frames = take.Frames;
        ticket = request.Ticket;
        limits = request.Limits;
        this.time = time;
        expiresAt = admission.ExpiresAt;
        openedAt = time.GetTimestamp();
        session = new PerformanceLiveSession(ticket.Session, ticket.Generation, limits, neutral, time);
        scratch = new float[limits.MaximumBlock];
        Info = new BufferedPerformanceInfo(ticket, take.Clock, take.RigFingerprint,
            Array.AsReadOnly(take.Channels), limits.AudioChannels, limits.MaximumBlock, limits.Lifetime);
    }

    public BufferedPerformanceInfo Info { get; }

    /// <summary>Bind the exact local source and current host-scoped receiving decision before decoding private PCM.</summary>
    public static BufferedPerformanceTransport Open(Workspace workspace, FileIdentity requestRef, TimeProvider? time = null,
        CancellationToken cancellation = default)
    {
        var context = workspace.HostContext ?? throw new InvalidOperationException("Buffered playback requires protected host admission.");
        if (context.InspectionOnly || context.MediaOnly)
            throw new InvalidOperationException("Buffered playback requires the full art host context.");
        time ??= TimeProvider.System;
        cancellation.ThrowIfCancellationRequested();
        var memory = new WorkingMemory(context.MaxPrivateBytes);
        var request = ReadRegistered<BufferedPerformanceOpen>(workspace, requestRef, "input", 65_536, memory, cancellation);
        if (request.SchemaVersion != "bubo-buffered-live-open/v1" || !request.OptIn
            || request.Ticket.Session == Guid.Empty || request.Ticket.Generation < 1
            || request.Limits.AudioChannels != 1 || request.PlayableStart.Value < 0
            || request.PlayableEnd.Value <= request.PlayableStart.Value)
            throw new InvalidOperationException("Select an explicit buffered live session with an exact mono playable interval.");
        var admission = ReadRegistered<BufferedPerformanceAdmission>(workspace, request.Admission, "rights", 65_536, memory, cancellation);
        if (admission.SchemaVersion != "bubo-buffered-live-admission/v1" || admission.Task != context.TaskId
            || admission.Purpose != Purpose || !admission.Authorized || admission.ExpiresAt <= time.GetUtcNow()
            || admission.Wav != request.Wav || admission.Face != request.Face
            || admission.PlayableStart != request.PlayableStart || admission.PlayableEnd != request.PlayableEnd)
            throw new InvalidOperationException("Buffered playback is missing a current decision for the exact prepared take and PCM interval.");

        var take = ReadRegistered<BufferedFaceTake>(workspace, request.Face, "input", 16 * 1024 * 1024, memory, cancellation);
        var length = request.PlayableEnd.Value - request.PlayableStart.Value;
        PerformanceLiveSession.ValidateProfile(request.Ticket.Session, request.Ticket.Generation, request.Limits, take.Neutral);
        CheckTake(take, request.Limits, length);
        memory.Reserve((length + request.Limits.Capacity + request.Limits.MaximumBlock) * sizeof(float)
            + (request.Limits.FacialCapacity + 1L) * (128 + (long)take.Channels.Length * sizeof(float)), "decoded PCM and playback queues");
        PerformanceJson.ValidateIdentity(request.Wav);
        if (!request.Wav.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected buffered WAV differs from its registered input identity.");
        context = PerformanceAudioContext.EnsureWaveCustody(context, cancellation, metadata: new Dictionary<FileIdentity, long>
        {
            [requestRef] = 65_536,
            [request.Admission] = 65_536,
            [request.Face] = 16 * 1024 * 1024
        });
        var maximumWave = context.RegisteredReferenceByteLimit(request.Wav.Path, "input", request.Wav.Sha256, PcmWave.MaximumBytes);
        void VerifyAdmission()
        {
            cancellation.ThrowIfCancellationRequested();
            CheckExpiry();
            context.VerifyContextIdentity(cancellation);
            context.VerifyBoundedReference(request.Admission.Path, "rights", request.Admission.Sha256, 65_536, cancellation);
            CheckExpiry();
        }
        void CheckExpiry()
        {
            if (admission.ExpiresAt <= time.GetUtcNow())
                throw new InvalidOperationException("Buffered playback authorization expired while the exact audio was loaded.");
        }
        VerifyAdmission();
        using var stream = context.OpenRegisteredReference(request.Wav.Path, "input", request.Wav.Sha256, cancellation);
        VerifyAdmission();
        var initialWaveBytes = stream.Length;
        if (initialWaveBytes < 44 || initialWaveBytes > maximumWave)
            throw new InvalidOperationException("The private buffered WAV exceeds its byte bounds.");
        long? decodeBudget = context.MaxPrivateBytes is null ? null : memory.Remaining + length * sizeof(float);
        var loaded = DecodeWave(stream, request.PlayableStart.Value, request.PlayableEnd.Value,
            admission.ExpiresAt, time, cancellation, request.Wav.Sha256, VerifyAdmission, decodeBudget, maximumWave);
        try
        {
            if (loaded.Rate != take.Clock.Rate || loaded.Channels != 1 || loaded.Samples.LongLength != length)
                throw new InvalidOperationException("The exact prepared face clock and decoded mono WAV interval differ.");
            context.ValidateFresh(cancellation);
            VerifyAdmission();
            context.VerifyBoundedReference(request.Wav.Path, "input", request.Wav.Sha256, maximumWave,
                cancellation, minimumBytes: 44, beforeBody: VerifyAdmission);
            cancellation.ThrowIfCancellationRequested();
            var remaining = admission.ExpiresAt - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException("Buffered playback authorization expired while the exact audio was loaded.");
            if (remaining < request.Limits.Lifetime)
                request = request with { Limits = request.Limits with { Lifetime = remaining } };
            return new BufferedPerformanceTransport(request, admission, take, loaded.Samples, time);
        }
        catch
        {
            Array.Clear(loaded.Samples);
            throw;
        }
    }

    internal static DecodedWave DecodeWave(Stream stream, long start, long end, DateTimeOffset expiresAt,
        TimeProvider time, CancellationToken cancellation, string? sha256 = null, Action? revalidate = null,
        long? memoryBudget = null, long maximumWave = PcmWave.MaximumBytes)
    {
        cancellation.ThrowIfCancellationRequested();
        var remaining = expiresAt - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Buffered playback authorization expired before private audio decoding.");
        var timerLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        using var expiry = new CancellationTokenSource(remaining <= timerLimit ? remaining : Timeout.InfiniteTimeSpan, time);
        using var decoding = CancellationTokenSource.CreateLinkedTokenSource(cancellation, expiry.Token);
        return sha256 is null ? PcmWave.Decode(stream, start, end, decoding.Token)
            : PcmWave.DecodeAuthenticated(stream, sha256, start, end, memoryBudget, decoding.Token, revalidate, maximumWave);
    }

    /// <summary>Queue an exact slice of the admitted source; retries after backpressure keep the same sequence.</summary>
    public BufferedAudioAck PushAudio(BufferedPerformanceTicket active, long sequence, Tick start, int count)
    {
        lock (gate)
        {
            if (!Current(active)) return StaleAck(active);
            if (sequence != nextSequence || start.Value != written || flushed || count < 1 || count > limits.MaximumBlock
                || count > pcm.LongLength - written)
                throw new InvalidOperationException("Buffered audio packet repeated, skipped, or exceeded the exact authorized interval.");
            var accepted = session.PushAudio(ticket.Session, ticket.Generation, sequence, start.Value,
                pcm.AsSpan(checked((int)start.Value), count));
            if (accepted == LiveInputResult.Stale)
            {
                Retire();
                return StaleAck(active);
            }
            if (accepted == LiveInputResult.Accepted)
            {
                // This cursor advances over already prepared input. No inference is launched.
                if (session.ReadForSolver(ticket.Session, ticket.Generation, scratch.AsSpan(0, count)) != count)
                {
                    Retire();
                    return StaleAck(active);
                }
                Array.Clear(scratch, 0, count);
                written += count;
                nextSequence++;
                PumpFace();
            }
            return new BufferedAudioAck(ticket, accepted, nextSequence, new Tick(written),
                accepted == LiveInputResult.Accepted ? count : 0, Available());
        }
    }

    public int ReadForPlayback(BufferedPerformanceTicket active, Span<float> target)
    {
        if (target.Length is < 1 || target.Length > limits.MaximumBlock)
            throw new ArgumentException("The audio read exceeds the negotiated sample block.");
        lock (gate)
        {
            target.Clear();
            if (!Current(active)) return 0;
            var copied = session.ReadForPlayback(ticket.Session, ticket.Generation, target);
            read += copied;
            return copied;
        }
    }

    public LivePoseResult Present(BufferedPerformanceTicket active, Tick played, Span<float> pose)
    {
        if (pose.Length != neutral.Length) throw new ArgumentException("The face pose differs from the negotiated channel layout.");
        lock (gate)
        {
            if (!Current(active))
            {
                neutral.AsSpan().CopyTo(pose);
                return LivePoseResult.Stale;
            }
            var result = session.Present(ticket.Session, ticket.Generation, played.Value, pose);
            PumpFace();
            if (result != LivePoseResult.Stale) presented = played.Value;
            if (result is LivePoseResult.Waiting or LivePoseResult.Stale or LivePoseResult.Ended) return result;

            // The complete authorized take is already available. A sparse face interval
            // can outlast the PCM queue without losing its right interpolation endpoint.
            while (poseSegment + 1 < frames.Length && frames[poseSegment + 1].At.Value <= played.Value) poseSegment++;
            var earlier = frames[poseSegment];
            if (poseSegment + 1 == frames.Length || earlier.At == played)
                earlier.Values.AsSpan().CopyTo(pose);
            else
            {
                var later = frames[poseSegment + 1];
                var phase = (double)(played.Value - earlier.At.Value) / (later.At.Value - earlier.At.Value);
                for (var channel = 0; channel < pose.Length; channel++)
                    pose[channel] = (float)(earlier.Values[channel] + (later.Values[channel] - earlier.Values[channel]) * phase);
            }
            return LivePoseResult.Applied;
        }
    }

    public Tick Flush(BufferedPerformanceTicket active)
    {
        lock (gate)
        {
            if (!Current(active)) return new Tick(0);
            if (written != pcm.LongLength)
                throw new InvalidOperationException("Queue the complete admitted buffered audio before flushing.");
            var endpoint = session.Flush(ticket.Session, ticket.Generation);
            flushed = endpoint == written;
            PumpFace();
            return new Tick(endpoint);
        }
    }

    public bool Cancel(BufferedPerformanceTicket active)
    {
        lock (gate)
        {
            if (active != ticket) return false;
            Retire();
            return true;
        }
    }

    public bool Close(BufferedPerformanceTicket active)
    {
        lock (gate)
        {
            if (active != ticket) return false;
            if (!Current(active)) return closed;
            closed = session.Close(ticket.Session, ticket.Generation);
            Retire();
            return closed;
        }
    }

    public void Dispose() => _ = Cancel(ticket);

    internal BufferedPerformanceProgress Progress()
    {
        lock (gate) return new BufferedPerformanceProgress(new Tick(written), new Tick(read), new Tick(presented));
    }

    bool Current(BufferedPerformanceTicket active)
    {
        if (active != ticket || retired) return false;
        if (time.GetUtcNow() < expiresAt && time.GetElapsedTime(openedAt) < limits.Lifetime) return true;
        Retire();
        return false;
    }

    void Retire()
    {
        if (retired) return;
        retired = true;
        _ = session.Cancel(ticket.Session, ticket.Generation);
        Array.Clear(pcm);
        Array.Clear(scratch);
        foreach (var frame in frames) Array.Clear(frame.Values);
    }

    void PumpFace()
    {
        while (nextFace < frames.Length)
        {
            var frame = frames[nextFace];
            if (frame.At.Value > written || !flushed && nextFace == frames.Length - 1) return;
            if (session.PushFace(ticket.Session, ticket.Generation, frame.At.Value, frame.Values) != LiveInputResult.Accepted) return;
            nextFace++;
        }
    }

    int Available() => checked((int)Math.Min(pcm.LongLength - written, limits.Capacity - (written - read)));

    static BufferedAudioAck StaleAck(BufferedPerformanceTicket active) => new(active, LiveInputResult.Stale, 0, new Tick(0), 0, 0);

    static void CheckTake(BufferedFaceTake take, LivePerformanceLimits limits, long length)
    {
        Timeline.ValidateClock(take.Clock);
        if (take.SchemaVersion != "bubo-buffered-face-take/v1" || !Mixer.IsDigest(take.RigFingerprint)
            || take.Clock.Rate != limits.Rate || take.Clock.Rate is < 8000 or > 96000
            || take.Clock.Length.Value != length || length > limits.MaximumFrames
            || length > (long)take.Clock.Rate * PcmWave.MaximumSeconds || take.Channels.Length is < 1 or > Mixer.MaximumChannels
            || take.Channels.Any(id => !Mixer.IsSemanticId(id)) || take.Channels.Distinct(StringComparer.Ordinal).Count() != take.Channels.Length
            || take.Neutral.Length != take.Channels.Length || take.Neutral.Any(value => !Normalized(value))
            || take.Frames.Length is < 2 or > 24_004 || (long)take.Frames.Length * take.Channels.Length > Mixer.MaximumKeys)
            throw new InvalidOperationException("Prepared live face take cannot be bound to the exact selected clock and channel limits.");
        var threshold = Math.Min(limits.LookAhead, length);
        var initialReady = -1;
        long previous = -1;
        for (var index = 0; index < take.Frames.Length; index++)
        {
            var frame = take.Frames[index];
            if (frame is null || frame.Values.Length != take.Channels.Length || frame.Values.Any(value => !Normalized(value))
                || index == 0 && frame.At.Value != 0 || frame.At.Value <= previous || frame.At.Value > length
                || index > 0 && index < take.Frames.Length - 1 && frame.At.Value - previous < limits.MinimumFaceInterval)
                throw new InvalidOperationException("Prepared live face samples are not exact finite ordered poses.");
            if (initialReady < 0 && frame.At.Value >= threshold) initialReady = index;
            previous = frame.At.Value;
        }
        // A producer block is atomic and can end after the first sparse pose that makes playback ready.
        var startupBlockEnd = initialReady < 0 ? long.MaxValue
            : Math.Min(take.Frames[initialReady].At.Value + limits.MaximumBlock - 1L, length);
        if (previous != length || !take.Frames[^1].Values.AsSpan().SequenceEqual(take.Neutral)
            || initialReady >= limits.FacialCapacity || startupBlockEnd > limits.Capacity)
            throw new InvalidOperationException("The buffered take needs a neutral terminal pose and buffers that can reach startup.");
    }

    static bool Normalized(float value) => float.IsFinite(value) && value is >= -1 and <= 1;

    static T ReadRegistered<T>(Workspace workspace, FileIdentity reference, string kind, int limit, WorkingMemory memory,
        CancellationToken cancellation)
    {
        PerformanceJson.ValidateIdentity(reference);
        PerformanceJson.RequireMetadataPath(reference.Path);
        cancellation.ThrowIfCancellationRequested();
        var bytes = new FileInfo(workspace.Resolve(reference.Path)).Length;
        if (bytes is < 1 || bytes > limit)
            throw new InvalidOperationException("The buffered live JSON packet exceeds its declared file bound.");
        memory.Reserve(bytes * 16, "registered JSON packet");
        workspace.HostContext!.VerifyBoundedReference(reference.Path, kind, reference.Sha256, bytes, cancellation);
        return PerformanceJson.LoadRegistered<T>(workspace, reference, kind, (int)bytes, cancellation: cancellation).Value;
    }

    sealed class WorkingMemory
    {
        readonly long limit;
        long reserved;
        internal long Remaining => limit - reserved;

        internal WorkingMemory(long? limit)
        {
            this.limit = limit ?? long.MaxValue;
            Reserve(512 * 1024, "session framing and fixed buffers");
        }

        internal void Reserve(long bytes, string use)
        {
            if (bytes > limit - reserved)
                throw new InvalidOperationException("Buffered playback exceeds the host memory budget for " + use + ".");
            reserved += bytes;
        }
    }

}
