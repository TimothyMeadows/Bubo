using System.Text;

namespace Bubo.Performance.Domain;

public sealed record Audio2FaceBinding(string Group, string Name, string Channel, double Neutral, double Gain = 1);
public sealed record Audio2FaceMap(string SchemaVersion, Audio2FaceBinding[] Bindings);
public sealed record Audio2FaceProjection(Track Track, int FrameCount, FrameRate FrameRate, int ProviderRate,
    long FirstCallback, long FinalCallbackEnd, string[] UnmappedNames)
{
    public FileIdentity? Callbacks { get; init; }
}

public static class Audio2FaceTrack
{
    internal const int WeightLimit = 512;
    internal const int FrameLimit = 24_004;
    internal const int ValueLimit = 1_000_000;
    const int PrerollSeconds = 30;
    public const int MaximumOutputBytes = 8 * 1024 * 1024;
    internal static readonly FrameRate RegressionCadence = new(60, 1);
    static readonly UTF8Encoding Utf8 = new(false, true);

    public static void WritePcm(Stream output, int rate, float[] samples) => WritePcm(output, rate, samples, default);

    public static void WritePcm(Stream output, int rate, float[] samples, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (rate is < 8000 or > 96000 || samples.Length < 1 || samples.Length > rate * PcmWave.MaximumSeconds)
            throw new InvalidOperationException("PCM worker packet length or rate is unsupported.");
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("BUBOPCM1"u8);
        writer.Write(rate);
        writer.Write(samples.Length);
        for (var index = 0; index < samples.Length; index++)
        {
            if ((index & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            var sample = samples[index];
            if (!float.IsFinite(sample) || Math.Abs(sample) > 1) throw new InvalidOperationException("Invalid PCM worker sample.");
            writer.Write(sample);
        }
    }

    public static Audio2FaceProjection Decode(Stream output, Clock master, int expectedRate, int sentSamples,
        Audio2FaceMap map, CancellationToken cancellation = default) =>
        Decode(output, master, expectedRate, sentSamples, map, RegressionCadence, cancellation);

    public static Audio2FaceProjection Decode(Stream output, Clock master, int expectedRate, int sentSamples,
        Audio2FaceMap map, FrameRate expectedCadence, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(expectedCadence);
        if (!output.CanSeek || output.Position != 0 || output.Length is < 32 or > MaximumOutputBytes)
            throw new InvalidOperationException("Audio2Face output is missing, truncated or exceeds its byte ceiling.");
        var bindings = IndexForClock(map, master, expectedCadence);

        using var reader = new BinaryReader(output, Utf8, leaveOpen: true);
        if (!reader.ReadBytes(8).AsSpan().SequenceEqual("BUBOA2F1"u8))
            throw new InvalidOperationException("Unexpected Audio2Face worker packet.");
        var rate = reader.ReadInt32();
        var numerator = reader.ReadInt32();
        var denominator = reader.ReadInt32();
        var samples = reader.ReadInt32();
        var width = reader.ReadInt32();
        var count = reader.ReadInt32();
        var format = ValidateFormat(master, expectedRate, sentSamples, rate, numerator, denominator, samples, width, expectedCadence);
        ValidateCallbackCount(width, count);

        var (layout, unmapped) = ReadBindings(reader, width, bindings);
        var mapped = new (Audio2FaceBinding Binding, List<TrackKey> Keys)?[width];
        for (var channel = 0; channel < width; channel++)
            if (layout[channel] is { } binding)
                mapped[channel] = (binding, new List<TrackKey>(Math.Min(count, Mixer.MaximumKeys / bindings.Count)));
        if (output.Length - output.Position != (16 + 4L * width) * count)
            throw new InvalidOperationException("Audio2Face callback payload is truncated or has extra bytes.");

        var timing = new CallbackTiming(master, format);
        var measuredMotion = false;
        var emittedKeys = 0;
        for (var frame = 0; frame < count; frame++)
        {
            if ((frame & 127) == 0) cancellation.ThrowIfCancellationRequested();
            var start = reader.ReadInt64();
            var position = timing.Accept(start, reader.ReadInt64());
            for (var channel = 0; channel < width; channel++)
            {
                var value = ReadWeight(reader);
                if (mapped[channel] is not { } target || position > master.Length.Value) continue;
                if (++emittedKeys > Mixer.MaximumKeys)
                    throw new InvalidOperationException("Audio2Face generated more than the supported composition source key budget.");
                var bound = ProjectWeight(target.Binding, value);
                if (start >= 0 && start < format.SampleCount && HasMotion(target.Binding, bound)) measuredMotion = true;
                target.Keys.Add(new(new Tick(position), bound));
            }
        }
        timing.ValidateCoverage(measuredMotion);
        if (mapped.FirstOrDefault(channel => channel is not null) is { } retained
            && retained.Keys[^1].Tick.Value < timing.CoveredMasterEnd)
        {
            timing.ValidateTerminalBudget(emittedKeys, bindings.Count);
            foreach (var target in mapped.OfType<(Audio2FaceBinding Binding, List<TrackKey> Keys)>())
                target.Keys.Add(new TrackKey(new Tick(timing.CoveredMasterEnd), target.Keys[^1].Value));
        }
        var channels = mapped.OfType<(Audio2FaceBinding Binding, List<TrackKey> Keys)>()
            .Select(target => new TrackChannel(target.Binding.Channel, target.Binding.Neutral, [.. target.Keys]))
            .OrderBy(channel => channel.Id, StringComparer.Ordinal).ToArray();
        return new Audio2FaceProjection(new Track("bubo-face-track/v1", "speech", master, channels),
            count, format.FrameRate, rate, timing.First, timing.Next, unmapped);
    }

    internal readonly record struct CallbackFormat(int Rate, FrameRate FrameRate, int SampleCount, int Width, long Interval);

    internal static CallbackFormat ValidateFormat(Clock master, int expectedRate, int sentSamples,
        int rate, int numerator, int denominator, int samples, int width, FrameRate? expectedCadence = null)
    {
        expectedCadence ??= RegressionCadence;
        if (rate is < 8000 or > 96000 || rate != expectedRate || samples != sentSamples || samples < 1
            || samples > rate * PcmWave.MaximumSeconds || numerator is < 1 or > 240000 || denominator is < 1 or > 1001
            || !SameCadence(new FrameRate(numerator, denominator), expectedCadence) || width is < 1 or > WeightLimit)
            throw new InvalidOperationException("Audio2Face worker timing or named dimensions differ from the admitted request.");
        if (samples != (master.Length.Value * rate + master.Rate - 1) / master.Rate)
            throw new InvalidOperationException("Provider input duration does not match the original playable sample interval.");
        return new(rate, new FrameRate(numerator, denominator), samples, width,
            ((long)rate * denominator + numerator - 1) / numerator);
    }

    internal static void ValidateCallbackCount(int width, int count)
    {
        if (count is < 1 or > FrameLimit || (long)width * count > ValueLimit)
            throw new InvalidOperationException("Audio2Face callback count exceeds its admitted frame or value budget.");
    }

    internal static (Audio2FaceBinding?[] Layout, string[] Unmapped) ReadBindings(BinaryReader reader, int width,
        Dictionary<(string, string), Audio2FaceBinding> bindings, int maximumNameBytes = byte.MaxValue)
    {
        var registry = new HashSet<(string, string)>();
        var layout = new Audio2FaceBinding?[width];
        var unmapped = new List<string>();
        for (var channel = 0; channel < width; channel++)
        {
            var group = reader.ReadByte() switch
            {
                0 => "skin",
                1 => "tongue",
                _ => throw new InvalidOperationException("Unknown Audio2Face solver group.")
            };
            var size = reader.ReadByte();
            if (size > maximumNameBytes)
                throw new InvalidOperationException("Audio2Face solver name exceeds its byte bound.");
            var bytes = reader.ReadBytes(size);
            string name;
            try { name = Utf8.GetString(bytes); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidOperationException("Audio2Face solver names must use valid UTF-8.", error);
            }
            if (size != bytes.Length || !NameValid(name) || !registry.Add((group, name)))
                throw new InvalidOperationException("Audio2Face solver names are truncated or ambiguous.");
            if (bindings.TryGetValue((group, name), out var binding)) layout[channel] = binding;
            else unmapped.Add(group + "/" + name);
        }
        if (bindings.Keys.Any(key => !registry.Contains(key)))
            throw new InvalidOperationException("An expected named Audio2Face pose is absent.");
        return (layout, unmapped.ToArray());
    }

    internal struct CallbackTiming(Clock master, CallbackFormat format)
    {
        long previous = long.MinValue;
        long prerollFrames, playableFrames;
        readonly long maximumPlayableFrames = MaximumPlayableFrames(master, format.FrameRate);
        readonly long maximumPrerollCallbacks = MaximumPrerollCallbacks(format.FrameRate);

        internal long First { get; private set; }
        internal long Next { get; private set; } = long.MinValue;
        internal long MasterPosition { get; private set; } = long.MinValue;
        internal long CoveredMasterEnd { get; private set; }

        internal long Accept(long start, long next)
        {
            if (start < -(long)PrerollSeconds * format.Rate || next > format.SampleCount + format.Interval * 2 || start >= next
                || next - start > format.Interval + 1 || start <= previous || previous != long.MinValue && start != Next)
                throw new InvalidOperationException("Audio2Face callback timing contains a duplicate, gap or invalid signed interval.");
            var position = Timeline.Convert(start, format.Rate, master.Rate);
            if (position <= MasterPosition)
                throw new InvalidOperationException("Audio2Face callbacks collapse on the destination clock.");
            if (position < 0 && ++prerollFrames > maximumPrerollCallbacks
                || position >= 0 && position <= master.Length.Value && ++playableFrames > maximumPlayableFrames)
                throw new InvalidOperationException("Audio2Face callback count exceeds its admitted preroll or playable frame budget.");
            if (previous == long.MinValue) First = start;
            previous = start;
            Next = next;
            MasterPosition = position;
            if (position <= master.Length.Value)
                CoveredMasterEnd = Math.Min(master.Length.Value, Timeline.Convert(next, format.Rate, master.Rate));
            return position;
        }

        internal readonly void ValidateCoverage(bool measuredMotion)
        {
            if (First > format.Interval || Next < format.SampleCount - format.Interval || !measuredMotion)
                throw new InvalidOperationException("Audio2Face did not cover the approved line with measurable articulation.");
        }

        internal readonly void ValidateTerminalBudget(int emittedKeys, int channels)
        {
            if (playableFrames + 1 > maximumPlayableFrames || emittedKeys + channels > Mixer.MaximumKeys)
                throw new InvalidOperationException("Audio2Face terminal coverage exceeds its admitted track key budget.");
        }
    }

    internal static float ReadWeight(BinaryReader reader)
    {
        var value = reader.ReadSingle();
        if (!float.IsFinite(value) || Math.Abs(value) > 16)
            throw new InvalidOperationException("Audio2Face worker emitted invalid weights.");
        return value;
    }

    internal static double ProjectWeight(Audio2FaceBinding binding, float value) =>
        Math.Clamp(binding.Neutral + value * binding.Gain, -1, 1);

    internal static bool HasMotion(Audio2FaceBinding binding, double bound) => Math.Abs(bound - binding.Neutral) > .0001;

    public static void ValidateMap(Audio2FaceMap map, Clock clock) => _ = IndexForClock(map, clock);

    public static void ValidateMap(Audio2FaceMap map, Clock clock, FrameRate expectedCadence) =>
        _ = IndexForClock(map, clock, expectedCadence);

    internal static Dictionary<(string, string), Audio2FaceBinding> IndexForClock(Audio2FaceMap map, Clock clock,
        FrameRate? expectedCadence = null)
    {
        expectedCadence ??= RegressionCadence;
        ValidateCadence(expectedCadence);
        var bindings = Index(map);
        Timeline.ValidateClock(clock);
        if ((MaximumPlayableFrames(clock, expectedCadence) + MaximumPrerollCallbacks(expectedCadence)) * bindings.Count > Mixer.MaximumKeys)
            throw new InvalidOperationException("The Audio2Face mapping and playable duration exceed the composition source key budget.");
        return bindings;
    }

    // Include a partial interval and a possible key at the exact playable endpoint.
    static long MaximumPlayableFrames(Clock clock, FrameRate cadence)
    {
        var interval = (long)clock.Rate * cadence.Denominator;
        return (checked(clock.Length.Value * cadence.Numerator) + interval - 1) / interval + 1;
    }

    static long MaximumPrerollCallbacks(FrameRate cadence) =>
        (PrerollSeconds * (long)cadence.Numerator + cadence.Denominator - 1) / cadence.Denominator + 1;

    public static void ValidateCadence(FrameRate cadence)
    {
        ArgumentNullException.ThrowIfNull(cadence);
        if (cadence.Numerator is < 1 or > 240_000 || cadence.Denominator is < 1 or > 1001
            || cadence.Numerator < cadence.Denominator || cadence.Numerator > 60 * cadence.Denominator)
            throw new InvalidOperationException("The installed Audio2Face model cadence is outside the supported frame rate.");
    }

    static bool SameCadence(FrameRate a, FrameRate b) =>
        (long)a.Numerator * b.Denominator == (long)b.Numerator * a.Denominator;

    static Dictionary<(string, string), Audio2FaceBinding> Index(Audio2FaceMap map)
    {
        if (map is null || map.SchemaVersion != "bubo-audio2face-map/v1" || map.Bindings is null
            || map.Bindings.Length is < 1 or > Mixer.MaximumChannels)
            throw new InvalidOperationException("A bounded versioned Audio2Face mapping is required.");
        var bindings = new Dictionary<(string, string), Audio2FaceBinding>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in map.Bindings)
        {
            if (binding is null || binding.Group is not ("skin" or "tongue") || !NameValid(binding.Name)
                || !Mixer.IsSemanticId(binding.Channel) || !ids.Add(binding.Channel)
                || !double.IsFinite(binding.Neutral) || Math.Abs(binding.Neutral) > 1
                || !double.IsFinite(binding.Gain) || Math.Abs(binding.Gain) > 16
                || !bindings.TryAdd((binding.Group, binding.Name), binding))
                throw new InvalidOperationException("Audio2Face mapping names collide or exceed supported control bounds.");
        }
        return bindings;
    }

    static bool NameValid(string? name) => name is { Length: > 0 and <= 128 }
        && name == name.Trim() && name.All(character => !char.IsControl(character));
}
