using System.Text;

namespace Bubo.Performance.Domain;

public sealed record Audio2FaceStreamFrame(Tick Tick, ReadOnlyMemory<float> Values);

public sealed record Audio2FaceStreamBatch(int Sequence, int AcceptedSourceSamples, Tick AcceptedAtMaster,
    int CallbackCount, IReadOnlyList<Audio2FaceStreamFrame> Frames);

public sealed record Audio2FaceStreamCompletion(int BatchCount, int CallbackCount, int InputSampleCount,
    long FirstCallback, long FinalCallbackEnd, Tick CoveredMasterEnd, Audio2FaceStreamFrame? TerminalFrame);

/// <summary>Validates one regression stream against the approved playable clock and named mapping.</summary>
/// <remarks>The caller owns the process and captures immutable packet contents before handing them to this decoder.</remarks>
public sealed class Audio2FaceStreamDecoder
{
    const int OpenHeaderBytes = 28;
    const int BatchHeaderBytes = 20;
    const int CompletionBytes = 20;
    const int MaximumNameBytes = 128;
    const int MaximumBatchFrames = 256;
    public const int MaximumOpenBytes = OpenHeaderBytes + Audio2FaceTrack.WeightLimit * (2 + MaximumNameBytes);
    public const int MaximumBatchBytes = BatchHeaderBytes + MaximumBatchFrames * (16 + 4 * Audio2FaceTrack.WeightLimit);
    public const int MaximumCompletionBytes = CompletionBytes;

    readonly Clock master;
    readonly Audio2FaceTrack.CallbackFormat format;
    readonly Audio2FaceBinding?[] layout;
    readonly int[] targetIndices;
    Audio2FaceTrack.CallbackTiming timing;
    int nextSequence, acceptedSamples, callbackCount, emittedKeys;
    bool measuredMotion;
    Audio2FaceStreamFrame? lastReady;

    Audio2FaceStreamDecoder(Clock master, Audio2FaceTrack.CallbackFormat format, Audio2FaceBinding?[] layout,
        string[] unmapped)
    {
        this.master = master;
        this.format = format;
        this.layout = layout;
        timing = new(master, format);
        var bindings = layout.OfType<Audio2FaceBinding>().OrderBy(binding => binding.Channel, StringComparer.Ordinal).ToArray();
        Channels = Array.AsReadOnly(bindings.Select(binding => binding.Channel).ToArray());
        Neutral = bindings.Select(binding => (float)binding.Neutral).ToArray();
        UnmappedNames = Array.AsReadOnly(unmapped);
        var indices = bindings.Select((binding, index) => (binding.Channel, Index: index))
            .ToDictionary(entry => entry.Channel, entry => entry.Index, StringComparer.Ordinal);
        targetIndices = layout.Select(binding => binding is null ? -1 : indices[binding.Channel]).ToArray();
    }

    public int ProviderRate => format.Rate;
    public FrameRate FrameRate => format.FrameRate;
    public int InputSampleCount => format.SampleCount;
    public long? FirstCallback => callbackCount == 0 ? null : timing.First;
    public IReadOnlyList<string> Channels { get; }
    public ReadOnlyMemory<float> Neutral { get; }
    public IReadOnlyList<string> UnmappedNames { get; }
    public bool IsComplete { get; private set; }

    public static Audio2FaceStreamDecoder Open(Stream packet, Clock master, int expectedProviderRate,
        int sentProviderSamples, Audio2FaceMap map)
    {
        var bindings = Audio2FaceTrack.IndexForClock(map, master);
        CheckPacket(packet, OpenHeaderBytes, MaximumOpenBytes);
        using var reader = new BinaryReader(packet, Encoding.UTF8, leaveOpen: true);
        RequireMagic(reader, "BUBOAFS1"u8);
        var format = Audio2FaceTrack.ValidateFormat(master, expectedProviderRate, sentProviderSamples,
            reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        try
        {
            var (layout, unmapped) = Audio2FaceTrack.ReadBindings(reader, format.Width, bindings, MaximumNameBytes);
            RequireEnd(packet);
            return new(master, format, layout, unmapped);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidOperationException("Audio2Face stream name inventory is truncated.", error);
        }
    }

    public Audio2FaceStreamBatch ReadBatch(Stream packet, CancellationToken cancellation = default)
    {
        EnsurePending();
        cancellation.ThrowIfCancellationRequested();
        CheckPacket(packet, BatchHeaderBytes, MaximumBatchBytes);
        using var reader = new BinaryReader(packet, Encoding.UTF8, leaveOpen: true);
        RequireMagic(reader, "BUBOAFB1"u8);
        var sequence = reader.ReadInt32();
        var accepted = reader.ReadInt32();
        var count = reader.ReadInt32();
        if (sequence != nextSequence || accepted < Math.Max(1, acceptedSamples) || accepted > InputSampleCount
            || count is < 1 or > MaximumBatchFrames)
            throw new InvalidOperationException("Audio2Face stream sequence, accepted sample watermark or batch count is invalid.");
        Audio2FaceTrack.ValidateCallbackCount(format.Width, callbackCount + count);
        if (packet.Length != BatchHeaderBytes + (16 + 4L * format.Width) * count)
            throw new InvalidOperationException("Audio2Face stream frame packet is truncated or has extra bytes.");

        // Hold changes until the entire packet passes, so no partially checked frame can reach playback.
        var candidate = timing;
        var nextEmittedKeys = emittedKeys;
        var nextMeasuredMotion = measuredMotion;
        var frames = new List<Audio2FaceStreamFrame>(count);
        for (var frame = 0; frame < count; frame++)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = reader.ReadInt64();
            var end = reader.ReadInt64();
            var position = candidate.Accept(start, end);
            if (candidate.First > format.Interval || (start > accepted && accepted != InputSampleCount))
                throw new InvalidOperationException("Audio2Face stream frame is outside the accepted PCM or starts late.");

            // Rounded master ticks can place preroll at zero or padding at the
            // terminal key. Only callbacks inside the provider PCM measure motion.
            var startsInPlayableAudio = start >= 0 && start < InputSampleCount;
            var values = position <= master.Length.Value ? new float[Channels.Count] : null;
            for (var channel = 0; channel < layout.Length; channel++)
            {
                var value = Audio2FaceTrack.ReadWeight(reader);
                if (values is null || layout[channel] is not { } binding) continue;
                if (++nextEmittedKeys > Mixer.MaximumKeys)
                    throw new InvalidOperationException("Audio2Face stream exceeded its admitted mapped key budget.");
                var bound = Audio2FaceTrack.ProjectWeight(binding, value);
                if (startsInPlayableAudio && Audio2FaceTrack.HasMotion(binding, bound)) nextMeasuredMotion = true;
                values[targetIndices[channel]] = (float)bound;
            }
            if (values is not null) frames.Add(new(new Tick(position), values));
        }
        RequireEnd(packet);
        cancellation.ThrowIfCancellationRequested();
        nextSequence++;
        acceptedSamples = accepted;
        callbackCount += count;
        timing = candidate;
        emittedKeys = nextEmittedKeys;
        measuredMotion = nextMeasuredMotion;
        if (frames.Count != 0) lastReady = frames[^1];
        // This watermark accounts for input. Only the validated frames establish facial coverage.
        var acceptedAtMaster = Math.Min(master.Length.Value, Timeline.Convert(accepted, ProviderRate, master.Rate));
        return new(sequence, accepted, new Tick(acceptedAtMaster), count, frames.AsReadOnly());
    }

    public Audio2FaceStreamCompletion Complete(Stream packet)
    {
        EnsurePending();
        CheckPacket(packet, CompletionBytes, CompletionBytes);
        using var reader = new BinaryReader(packet, Encoding.UTF8, leaveOpen: true);
        RequireMagic(reader, "BUBOAFC1"u8);
        if (reader.ReadInt32() != nextSequence || reader.ReadInt32() != callbackCount
            || reader.ReadInt32() != InputSampleCount || lastReady is not { } last)
            throw new InvalidOperationException("Audio2Face stream completion does not match its observed packet counts or input.");
        RequireEnd(packet);
        timing.ValidateCoverage(measuredMotion);
        var covered = new Tick(timing.CoveredMasterEnd);
        Audio2FaceStreamFrame? terminal = null;
        if (last.Tick.Value < covered.Value)
        {
            timing.ValidateTerminalBudget(emittedKeys, Channels.Count);
            terminal = last with { Tick = covered };
        }
        IsComplete = true;
        return new(nextSequence, callbackCount, InputSampleCount, timing.First, timing.Next, covered, terminal);
    }

    void EnsurePending()
    {
        if (IsComplete) throw new InvalidOperationException("Audio2Face stream already completed.");
    }

    static void CheckPacket(Stream packet, int minimumBytes, int maximumBytes)
    {
        if (!packet.CanRead || !packet.CanSeek || packet.Position != 0 || packet.Length < minimumBytes || packet.Length > maximumBytes)
            throw new InvalidOperationException("Audio2Face stream packet is missing, truncated or exceeds its byte ceiling.");
    }

    static void RequireMagic(BinaryReader reader, ReadOnlySpan<byte> expected)
    {
        if (!reader.ReadBytes(expected.Length).AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Unexpected Audio2Face stream packet version.");
    }

    static void RequireEnd(Stream packet)
    {
        if (packet.Position != packet.Length || packet.ReadByte() != -1)
            throw new InvalidOperationException("Audio2Face stream packet contains unexpected data.");
    }
}
