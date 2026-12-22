using System.Buffers.Binary;
using System.Text;
using Bubo.Performance.Domain;

static class Audio2FaceStreamTests
{
    readonly record struct Frame(long Start, long Next, float Tongue, float Jaw, float Unmapped = 0);

    // packetRoot is the bounded/ result from the standalone C++ packet fixture.
    public static void RunNativeWide(string packetRoot, Action<bool, string> check)
    {
        const int width = 512, admittedFrames = 1953, rate = 48_000, interval = rate / 60;
        const int samples = admittedFrames * interval, lastBatch = 7, batchHeaderBytes = 20, frameBytes = 16 + 4 * width;
        var map = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "weight0", "jaw", 0)]);
        using var open = File.OpenRead(Path.Combine(packetRoot, "open.bin"));
        var decoder = Audio2FaceStreamDecoder.Open(open, new Clock(rate, new Tick(samples)), rate, samples, map);
        check(decoder.FrameRate == new FrameRate(60, 1) && decoder.UnmappedNames.Count == width - 1,
            "the managed decoder opens the actual wide native solver layout at exact 60 Hz");
        int[] counts = [256, 256, 256, 256, 256, 256, 161, 256];
        var callbackCount = 0;
        var extra = new byte[batchHeaderBytes + frameBytes];
        for (var sequence = 0; sequence < counts.Length; sequence++)
        {
            using var packet = File.OpenRead(Path.Combine(packetRoot, $"frames-{sequence:D8}.bin"));
            var batch = decoder.ReadBatch(packet);
            check(batch.Sequence == sequence && batch.CallbackCount == counts[sequence]
                && batch.AcceptedSourceSamples == samples && batch.AcceptedAtMaster == new Tick(samples)
                && batch.Frames.Count == counts[sequence]
                && batch.Frames.Select((frame, index) =>
                    frame.Tick == new Tick((callbackCount + index) * interval)
                    && frame.Values.Span.Length == 1 && frame.Values.Span[0] == .5f).All(exact => exact),
                $"native wide batch {sequence} satisfies managed cadence, timeline and mapped weight");
            callbackCount += batch.CallbackCount;
            if (sequence != lastBatch) continue;

            // Extend only the final native callback by one legal padding interval while keeping the packet size legal.
            packet.Seek(-frameBytes, SeekOrigin.End);
            packet.ReadExactly(extra.AsSpan(batchHeaderBytes));
        }
        "BUBOAFB1"u8.CopyTo(extra);
        BinaryPrimitives.WriteInt32LittleEndian(extra.AsSpan(8), lastBatch + 1);
        BinaryPrimitives.WriteInt32LittleEndian(extra.AsSpan(12), samples);
        BinaryPrimitives.WriteInt32LittleEndian(extra.AsSpan(16), 1);
        BinaryPrimitives.WriteInt64LittleEndian(extra.AsSpan(batchHeaderBytes), samples);
        BinaryPrimitives.WriteInt64LittleEndian(extra.AsSpan(batchHeaderBytes + 8), samples + interval);
        using var overCap = new MemoryStream(extra, writable: false);
        var rejectedValueBudget = false;
        try { decoder.ReadBatch(overCap); }
        catch (InvalidOperationException error) when (
            error.Message == "Audio2Face callback count exceeds its admitted frame or value budget.")
        {
            rejectedValueBudget = true;
        }
        check(rejectedValueBudget, "one extra otherwise valid wide native callback exceeds the managed aggregate value budget");
        using var complete = File.OpenRead(Path.Combine(packetRoot, "complete.bin"));
        var end = decoder.Complete(complete);
        check(decoder.IsComplete && callbackCount == admittedFrames && end.CallbackCount == admittedFrames
            && end.BatchCount == counts.Length && end.FirstCallback == 0 && end.FinalCallbackEnd == samples
            && end.CoveredMasterEnd == new Tick(samples) && end.TerminalFrame?.Tick == new Tick(samples),
            "the exact native wide sequence reaches the full playable endpoint after the rejected overflow");
    }

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new Clock(24_000, new Tick(2_400));
        var map = new Audio2FaceMap("bubo-audio2face-map/v1",
            [new("tongue", "TongueOut", "tongue", 0), new("skin", "JawOpen", "jaw", .1, .5)]);
        Audio2FaceStreamDecoder Open() => Audio2FaceStreamDecoder.Open(OpenPacket(1600), clock, 16_000, 1_600, map);
        var stream = Open();
        check(stream.Channels.SequenceEqual(new[] { "jaw", "tongue" }) && stream.Neutral.Span.SequenceEqual(new[] { .1f, 0f })
            && stream.UnmappedNames.SequenceEqual(new[] { "skin/Unmapped" }) && stream.FrameRate == new FrameRate(60, 1),
            "stream binds the verified solver names to a canonical channel order and neutral layout");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1601), clock, 16_000, 1_600, map),
            "stream rejects a different provider PCM length in the open packet");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1600), clock, 24_000, 1_600, map),
            "stream rejects an unadmitted provider PCM rate");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1600, frameNumerator: 30), clock, 16_000, 1_600, map),
            "stream uses the same admitted regression cadence as batch inference");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1600, lastName: "JawOpen"), clock, 16_000, 1_600, map),
            "stream rejects duplicate provider names in the open packet");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1600, jawName: "AnotherJaw"), clock, 16_000, 1_600, map),
            "stream rejects missing mapped names before yielding any callbacks");
        reject(() => Audio2FaceStreamDecoder.Open(OpenPacket(1600, lastName: new string('a', 129)), clock, 16_000, 1_600, map),
            "stream rejects a provider name beyond the native byte bound");

        Frame[] callbacks =
        [
            new(-267, 0, -.1f, .1f), new(0, 267, 0, .05f), new(267, 533, .2f, .5f),
            new(533, 800, .6f, .8f), new(800, 1067, .4f, .5f), new(1067, 1333, .15f, .3f),
            new(1333, 1600, .1f, .2f)
        ];
        var first = stream.ReadBatch(Batch(0, 533, callbacks[..2]));
        check(first.Sequence == 0 && first.AcceptedSourceSamples == 533 && first.AcceptedAtMaster == new Tick(800)
            && first.Frames.Select(frame => frame.Tick.Value).SequenceEqual(new long[] { -401, 0 }),
            "ready callbacks retain signed preroll and the converted input watermark does not claim facial coverage");
        reject(() => stream.Complete(Complete(1, 2, 1600)), "an explicit completion marker cannot cure partial facial coverage");
        check(!stream.IsComplete, "partial output remains uncompleted before a verified completion marker");
        reject(() => stream.ReadBatch(Batch(2, 533, [callbacks[2]])), "a missing packet cannot be skipped");
        reject(() => stream.ReadBatch(Batch(1, 532, [callbacks[2]])), "an accepted PCM watermark cannot regress");
        reject(() => stream.ReadBatch(Batch(1, 533, [callbacks[3]])), "a timestamp gap cannot cross a batch boundary");
        reject(() => stream.ReadBatch(Batch(1, 533, [callbacks[1]])), "a repeated callback cannot cross a batch boundary");
        reject(() => stream.ReadBatch(Batch(1, 533, [callbacks[2], callbacks[3] with { Unmapped = float.NaN }])),
            "a malformed unmapped weight rejects the entire packet before exposing earlier valid callbacks");
        reject(() => stream.ReadBatch(Batch(1, 533, callbacks[2..5])), "a callback cannot precede availability of its source PCM");
        using var trailing = Batch(1, 533, [callbacks[2]]);
        using var oversized = new MemoryStream([.. trailing.ToArray(), 0]);
        reject(() => stream.ReadBatch(oversized), "a complete callback packet cannot carry a trailing byte");

        var second = stream.ReadBatch(Batch(1, 533, [callbacks[2]]));
        check(second.AcceptedAtMaster == first.AcceptedAtMaster && second.Frames[0].Tick == new Tick(401),
            "a repeated watermark is valid for successive packets and rejected packets preserve sequencing");
        reject(() => stream.ReadBatch(Batch(2, 1600, callbacks[3..]), new CancellationToken(true)),
            "cancellation cannot advance the packet sequence");
        var third = stream.ReadBatch(Batch(2, 1600, callbacks[3..]));
        reject(() => stream.Complete(Complete(3, 6, 1600)), "completion must match the total observed callback count");
        reject(() => stream.Complete(Complete(3, 7, 1599)), "completion must match the exact admitted input count");
        var end = stream.Complete(Complete(3, 7, 1600));
        check(stream.IsComplete && end.BatchCount == 3 && end.FirstCallback == -267 && end.FinalCallbackEnd == 1600
            && end.CoveredMasterEnd == clock.Length && end.TerminalFrame?.Tick == clock.Length,
            "only exact EOF acknowledges completion and emits the last observed pose at the covered terminal tick");
        reject(() => stream.Complete(Complete(3, 7, 1600)), "a completed stream cannot be completed twice");
        reject(() => stream.ReadBatch(Batch(3, 1600, [callbacks[6]])), "no worker packet can advance a completed stream");

        using var offline = WritePacket(writer =>
        {
            WriteOpen(writer, "BUBOA2F1"u8, 1600, 60, callbacks.Length);
            WriteFrames(writer, callbacks);
        });
        var expected = Audio2FaceTrack.Decode(offline, clock, 16_000, 1_600, map).Track.Channels;
        var streamed = first.Frames.Concat(second.Frames).Concat(third.Frames).Append(end.TerminalFrame!).ToArray();
        check(expected.All(channel => channel.Keys.Select(key => key.Tick).SequenceEqual(streamed.Select(frame => frame.Tick)))
            && expected.Select((channel, index) => channel.Keys.Select((key, frame) =>
                Math.Abs(key.Value!.Value - streamed[frame].Values.Span[index]) < 1e-6).All(equal => equal)).All(equal => equal),
            "incremental callback positions and normalized names agree with offline decoding across packet boundaries");

        var shorter = Open();
        shorter.ReadBatch(Batch(0, 1600, [.. callbacks[..6], callbacks[^1] with { Next = 1500 }]));
        var shortEnd = shorter.Complete(Complete(1, callbacks.Length, 1600));
        check(shortEnd.CoveredMasterEnd == new Tick(2250) && shortEnd.TerminalFrame?.Tick == new Tick(2250),
            "bounded final coverage follows the actual provider end instead of manufacturing a frame at the admitted PCM end");
        var silent = Open();
        silent.ReadBatch(Batch(0, 1600, callbacks.Select(frame => frame with { Jaw = 0, Tongue = 0 }).ToArray()));
        reject(() => silent.Complete(Complete(1, callbacks.Length, 1600)), "completion cannot qualify a silent articulation track");
        var roundedClock = clock with { Length = new Tick(2401) };
        var rounded = Audio2FaceStreamDecoder.Open(OpenPacket(1601), roundedClock, 16_000, 1601, map);
        check(rounded.ReadBatch(Batch(0, 1601, callbacks)).AcceptedAtMaster == roundedClock.Length,
            "the final accepted PCM frame rounds on the bounded master clock without extending the admitted interval");
        var padded = Open();
        var paddedBatch = padded.ReadBatch(Batch(0, 1600,
            [.. callbacks, new(1600, 1867, .05f, .1f), new(1867, 2133, .05f, .1f)]));
        var paddedEnd = padded.Complete(Complete(1, 9, 1600));
        check(paddedBatch.CallbackCount == 9 && paddedBatch.Frames.Count == 8 && paddedBatch.Frames[^1].Tick == clock.Length
            && paddedEnd.FinalCallbackEnd == 2133 && paddedEnd.TerminalFrame is null,
            "bounded full-input padding is counted without exposing beyond-end frames or duplicating the exact terminal frame");
        BatchSizeBoundary(check, map);
        MotionBoundaries(check, reject, map);
    }

    static void BatchSizeBoundary(Action<bool, string> check, Audio2FaceMap map)
    {
        const int rate = 48_000, interval = 800, maximum = 256;
        const int samples = (maximum + 1) * interval;
        using var open = OpenPacket(samples, providerRate: rate);
        var decoder = Audio2FaceStreamDecoder.Open(open, new Clock(rate, new Tick(samples)), rate, samples, map);
        var frames = Enumerable.Range(0, maximum + 1)
            .Select(index => new Frame(index * interval, (index + 1) * interval, .2f, .5f)).ToArray();
        using var oversized = Batch(0, samples, frames);
        var rejectedCount = false;
        try { decoder.ReadBatch(oversized); }
        catch (InvalidOperationException error) when (error.Message ==
            "Audio2Face stream sequence, accepted sample watermark or batch count is invalid.")
        {
            rejectedCount = true;
        }
        check(rejectedCount, "257 otherwise valid unique callbacks reject specifically at the single packet count bound");

        using var maximumBatch = Batch(0, samples, frames[..maximum]);
        using var finalBatch = Batch(1, samples, frames[maximum..]);
        check(decoder.ReadBatch(maximumBatch).CallbackCount == maximum
            && decoder.ReadBatch(finalBatch).Frames.Single().Tick == new Tick(maximum * interval),
            "the exact same callbacks are valid when split at the 256-frame packet limit");
    }

    static void MotionBoundaries(Action<bool, string> check, Action<Action, string> reject, Audio2FaceMap map)
    {
        const int providerRate = 48_000;
        const int inputSamples = 4_800;
        var clock = new Clock(16_000, new Tick(1_600));

        Audio2FaceStreamDecoder Read(Frame[] callbacks, out Audio2FaceStreamBatch batch)
        {
            using var open = OpenPacket(inputSamples, providerRate: providerRate);
            var decoder = Audio2FaceStreamDecoder.Open(open, clock, providerRate, inputSamples, map);
            using var packet = Batch(0, inputSamples, callbacks);
            batch = decoder.ReadBatch(packet);
            return decoder;
        }

        var preroll = Enumerable.Range(0, 6).Select(index => new Frame(index * 800 - 1, (index + 1) * 800 - 1, 0, 0)).ToArray();
        preroll[0] = preroll[0] with { Jaw = .5f };
        using var prerollEnd = Complete(1, preroll.Length + 1, inputSamples);
        var onlyPreroll = Read([.. preroll, new(4799, 4800, 0, 0)], out var prerollBatch);
        check(prerollBatch.Frames[0].Tick == new Tick(0) && prerollBatch.Frames[0].Values.Span[0] > .1f,
            "cross-rate preroll can retain a nonneutral presentation key rounded to zero");
        reject(() => onlyPreroll.Complete(prerollEnd), "preroll rounded to zero cannot qualify as measured articulation");

        foreach (var start in new[] { 4799, 4800, 4801 })
        {
            var callbacks = Enumerable.Range(0, 5).Select(index => new Frame(index * 800, (index + 1) * 800, 0, 0)).ToArray();
            using var completion = Complete(1, callbacks.Length + 2, inputSamples);
            var decoder = Read([.. callbacks, new(4000, start, 0, 0), new(start, 5600, 0, .5f)], out var batch);
            check(batch.Frames[^1].Tick == clock.Length && batch.Frames[^1].Values.Span[0] > .1f,
                $"provider sample {start} reaches the same rounded terminal presentation tick");
            if (start < inputSamples)
                check(decoder.Complete(completion).CoveredMasterEnd == clock.Length,
                    "in-interval articulation remains measured even when its presentation key rounds to the terminal tick");
            else
                reject(() => decoder.Complete(completion),
                    $"provider sample {start} lies outside the playable PCM and cannot qualify as measured articulation");
        }
    }

    internal static Audio2FaceStreamBatch RoundedStartupBatch()
    {
        const int rate = 24_000;
        const int samples = 2_400;
        using var open = OpenPacket(samples, providerRate: rate);
        var map = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "JawOpen", "jaw-open", .1)]);
        var decoder = Audio2FaceStreamDecoder.Open(open, new Clock(rate, new Tick(samples)), rate, samples, map);
        using var packet = Batch(0, samples,
        [
            new(1, 400, 0, .2f), new(400, 800, 0, .5f), new(800, 1200, 0, .8f),
            new(1200, 1600, 0, .7f), new(1600, 2000, 0, .5f), new(2000, 2400, 0, .3f)
        ]);
        return decoder.ReadBatch(packet);
    }

    static MemoryStream OpenPacket(int input, int frameNumerator = 60, string jawName = "JawOpen", string lastName = "Unmapped",
        int providerRate = 16_000) =>
        WritePacket(writer => WriteOpen(writer, "BUBOAFS1"u8, input, frameNumerator, null, jawName, lastName, providerRate));

    static void WriteOpen(BinaryWriter writer, ReadOnlySpan<byte> magic, int input, int frameNumerator, int? count,
        string jawName = "JawOpen", string lastName = "Unmapped", int providerRate = 16_000)
    {
        writer.Write(magic);
        writer.Write(providerRate);
        writer.Write(frameNumerator);
        writer.Write(1);
        writer.Write(input);
        writer.Write(3);
        if (count is { } frames) writer.Write(frames);
        WriteName(writer, 1, "TongueOut");
        WriteName(writer, 0, jawName);
        WriteName(writer, 0, lastName);
    }

    static void WriteName(BinaryWriter writer, byte group, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        writer.Write(group);
        writer.Write(checked((byte)bytes.Length));
        writer.Write(bytes);
    }

    static MemoryStream Batch(int sequence, int accepted, Frame[] frames) => WritePacket(writer =>
    {
        writer.Write("BUBOAFB1"u8);
        writer.Write(sequence);
        writer.Write(accepted);
        writer.Write(frames.Length);
        WriteFrames(writer, frames);
    });

    static void WriteFrames(BinaryWriter writer, Frame[] frames)
    {
        foreach (var frame in frames)
        {
            writer.Write(frame.Start);
            writer.Write(frame.Next);
            writer.Write(frame.Tongue);
            writer.Write(frame.Jaw);
            writer.Write(frame.Unmapped);
        }
    }

    static MemoryStream Complete(int batches, int frames, int input) => WritePacket(writer =>
    {
        writer.Write("BUBOAFC1"u8);
        writer.Write(batches);
        writer.Write(frames);
        writer.Write(input);
    });

    static MemoryStream WritePacket(Action<BinaryWriter> write)
    {
        var packet = new MemoryStream();
        using (var writer = new BinaryWriter(packet, Encoding.UTF8, leaveOpen: true)) write(writer);
        packet.Position = 0;
        return packet;
    }
}
