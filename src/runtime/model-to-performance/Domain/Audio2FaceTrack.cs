using System.Text;

namespace Bubo.Performance.Domain;

public sealed record Audio2FaceBinding(string Group, string Name, string Channel, double Neutral, double Gain = 1);
public sealed record Audio2FaceMap(string SchemaVersion, Audio2FaceBinding[] Bindings);
public sealed record Audio2FaceProjection(Track Track, int FrameCount, FrameRate FrameRate, int ProviderRate,
    long FirstCallback, long FinalCallbackEnd, string[] UnmappedNames);

public static class Audio2FaceTrack
{
    const int WeightLimit = 512;
    const int FrameLimit = 24_004;
    const int ValueLimit = 1_000_000;
    const int RegressionFramesPerSecond = 60;
    const int PrerollSeconds = 30;
    const int MaximumPrerollCallbacks = PrerollSeconds * RegressionFramesPerSecond + 1;
    public const int MaximumOutputBytes = 8 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);

    public static void WritePcm(Stream output, int rate, float[] samples)
    {
        if (rate is < 8000 or > 96000 || samples.Length < 1 || samples.Length > rate * PcmWave.MaximumSeconds)
            throw new InvalidOperationException("PCM worker packet length or rate is unsupported.");
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("BUBOPCM1"u8);
        writer.Write(rate);
        writer.Write(samples.Length);
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample) || Math.Abs(sample) > 1) throw new InvalidOperationException("Invalid PCM worker sample.");
            writer.Write(sample);
        }
    }

    public static Audio2FaceProjection Decode(Stream output, Clock master, int expectedRate, int sentSamples,
        Audio2FaceMap map, CancellationToken cancellation = default)
    {
        Timeline.ValidateClock(master);
        if (!output.CanSeek || output.Position != 0 || output.Length is < 32 or > MaximumOutputBytes)
            throw new InvalidOperationException("Audio2Face output is missing, truncated or exceeds its byte ceiling.");
        var bindings = Index(map);

        using var reader = new BinaryReader(output, Utf8, leaveOpen: true);
        if (!reader.ReadBytes(8).AsSpan().SequenceEqual("BUBOA2F1"u8))
            throw new InvalidOperationException("Unexpected Audio2Face worker packet.");
        var rate = reader.ReadInt32();
        var numerator = reader.ReadInt32();
        var denominator = reader.ReadInt32();
        var samples = reader.ReadInt32();
        var width = reader.ReadInt32();
        var count = reader.ReadInt32();
        if (rate is < 8000 or > 96000 || rate != expectedRate || samples != sentSamples || samples < 1
            || samples > rate * PcmWave.MaximumSeconds || numerator is < 1 or > 240000 || denominator is < 1 or > 1001
            || numerator != RegressionFramesPerSecond * denominator || width is < 1 or > WeightLimit || count is < 1 or > FrameLimit
            || (long)width * count > ValueLimit)
            throw new InvalidOperationException("Audio2Face worker timing or named dimensions differ from the admitted request.");
        var interval = ((long)rate * denominator + numerator - 1) / numerator;
        if (samples != ((long)master.Length.Value * rate + master.Rate - 1) / master.Rate)
            throw new InvalidOperationException("Provider input duration does not match the original playable sample interval.");

        var registry = new HashSet<(string, string)>();
        var mapped = new (Audio2FaceBinding Binding, List<TrackKey> Keys)?[width];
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
            var bytes = reader.ReadBytes(size);
            var name = Utf8.GetString(bytes);
            if (size != bytes.Length || !NameValid(name) || !registry.Add((group, name)))
                throw new InvalidOperationException("Audio2Face solver names are truncated or ambiguous.");
            if (bindings.TryGetValue((group, name), out var binding))
                mapped[channel] = (binding, new List<TrackKey>(Math.Min(count, Mixer.MaximumKeys / bindings.Count)));
            else unmapped.Add(group + "/" + name);
        }
        if (bindings.Keys.Any(key => !registry.Contains(key)))
            throw new InvalidOperationException("An expected named Audio2Face pose is absent.");
        if (output.Length - output.Position != (16 + 4L * width) * count)
            throw new InvalidOperationException("Audio2Face callback payload is truncated or has extra bytes.");

        long first = 0, previous = long.MinValue, previousNext = long.MinValue, previousMaster = long.MinValue;
        long coveredMasterEnd = 0;
        var measuredMotion = false;
        var emittedKeys = 0;
        long prerollFrames = 0, playableFrames = 0;
        var maximumPlayableFrames = MaximumPlayableFrames(master);
        for (var frame = 0; frame < count; frame++)
        {
            if ((frame & 127) == 0) cancellation.ThrowIfCancellationRequested();
            var start = reader.ReadInt64();
            var next = reader.ReadInt64();
            if (start < -(long)PrerollSeconds * rate || next > samples + interval * 2 || start >= next
                || next - start > interval + 1 || start <= previous || frame > 0 && start != previousNext)
                throw new InvalidOperationException("Audio2Face callback timing contains a duplicate, gap or invalid signed interval.");
            if (frame == 0) first = start;
            previous = start;
            previousNext = next;
            var position = Timeline.Convert(start, rate, master.Rate);
            if (position <= previousMaster)
                throw new InvalidOperationException("Audio2Face callbacks collapse on the destination clock.");
            previousMaster = position;
            if (position < 0 && ++prerollFrames > MaximumPrerollCallbacks
                || position >= 0 && position <= master.Length.Value && ++playableFrames > maximumPlayableFrames)
                throw new InvalidOperationException("Audio2Face callback count exceeds its admitted preroll or playable frame budget.");
            if (position <= master.Length.Value)
                coveredMasterEnd = Math.Min(master.Length.Value, Timeline.Convert(next, rate, master.Rate));
            for (var channel = 0; channel < width; channel++)
            {
                var value = reader.ReadSingle();
                if (!float.IsFinite(value) || Math.Abs(value) > 16)
                    throw new InvalidOperationException("Audio2Face worker emitted invalid weights.");
                if (mapped[channel] is not { } target || position > master.Length.Value) continue;
                if (++emittedKeys > Mixer.MaximumKeys)
                    throw new InvalidOperationException("Audio2Face generated more than the supported composition source key budget.");
                var bound = Math.Clamp(target.Binding.Neutral + value * target.Binding.Gain, -1, 1);
                if (position >= 0 && Math.Abs(bound - target.Binding.Neutral) > .0001) measuredMotion = true;
                target.Keys.Add(new(new Tick(position), bound));
            }
        }
        if (first > interval || previousNext < samples - interval || !measuredMotion)
            throw new InvalidOperationException("Audio2Face did not cover the approved line with measurable articulation.");
        if (mapped.FirstOrDefault(channel => channel is not null) is { } retained
            && retained.Keys[^1].Tick.Value < coveredMasterEnd)
        {
            if (++playableFrames > maximumPlayableFrames || emittedKeys + bindings.Count > Mixer.MaximumKeys)
                throw new InvalidOperationException("Audio2Face terminal coverage exceeds its admitted track key budget.");
            foreach (var target in mapped.OfType<(Audio2FaceBinding Binding, List<TrackKey> Keys)>())
                target.Keys.Add(new TrackKey(new Tick(coveredMasterEnd), target.Keys[^1].Value));
        }
        var channels = mapped.OfType<(Audio2FaceBinding Binding, List<TrackKey> Keys)>()
            .Select(target => new TrackChannel(target.Binding.Channel, target.Binding.Neutral, [.. target.Keys]))
            .OrderBy(channel => channel.Id, StringComparer.Ordinal).ToArray();
        return new Audio2FaceProjection(new Track("bubo-face-track/v1", "speech", master, channels),
            count, new FrameRate(numerator, denominator), rate, first, previousNext, [.. unmapped]);
    }

    public static void ValidateMap(Audio2FaceMap map, Clock clock)
    {
        var bindings = Index(map);
        Timeline.ValidateClock(clock);
        if ((MaximumPlayableFrames(clock) + MaximumPrerollCallbacks) * bindings.Count > Mixer.MaximumKeys)
            throw new InvalidOperationException("The Audio2Face mapping and playable duration exceed the composition source key budget.");
    }

    // Include a partial interval and a possible key at the exact playable endpoint.
    static long MaximumPlayableFrames(Clock clock) =>
        (clock.Length.Value * RegressionFramesPerSecond + clock.Rate - 1) / clock.Rate + 1;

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
