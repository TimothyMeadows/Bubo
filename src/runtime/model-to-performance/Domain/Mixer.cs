using System.Numerics;
using System.Text.RegularExpressions;

namespace Bubo.Performance.Domain;

public static partial class Mixer
{
    public const int MaximumChannels = 256;
    public const int MaximumKeys = 600_000;
    static readonly string[] Regions = ["articulation", "expression", "upper-face", "gaze", "head"];
    public static readonly IReadOnlyList<string> Modes = Array.AsReadOnly(new[] { "directed", "generated", "captured", "hybrid" });

    [GeneratedRegex("^(?=.{1,64}\\z)[a-z][a-z0-9]*(?:[-._][a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SemanticId();
    [GeneratedRegex("^[a-f0-9]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();

    public static bool IsDigest(string? text) => text is not null && Digest().IsMatch(text);
    public static bool IsSemanticId(string? text) => text is not null && SemanticId().IsMatch(text);

    public static Curves Compose(Recipe recipe, Rig rig, IReadOnlyList<LoadedSource> sources,
        CancellationToken cancellation = default)
    {
        ValidateRecipe(recipe);
        var channels = ValidateRig(rig);
        if (sources.Count != recipe.Sources.Length)
            throw new InvalidOperationException("The declared recipe sources must all be loaded.");
        var indexed = new Dictionary<string, SourceData>(StringComparer.Ordinal);
        var keyBudget = 0;
        foreach (var source in sources)
        {
            var track = source.Track;
            if (track is null || track.SchemaVersion != "bubo-face-track/v1"
                || track.Kind is not ("authored" or "speech" or "capture"))
                throw new InvalidOperationException("An explicit canonical face-track schema and kind are required.");
            Timeline.ValidateClock(track.Clock);
            Timeline.ValidateMap(recipe.Clock, track.Clock, source.TimeMap);
            if (track.Kind == "speech" && source.TimeMap is not null)
                throw new InvalidOperationException("Speech articulation must stay on its approved audio clock.");
            var curves = ValidateTrack(track, channels, ref keyBudget);
            if (!indexed.TryAdd(track.Kind, new SourceData(track, source.TimeMap, curves)))
                throw new InvalidOperationException("A source kind can only be selected once.");
        }
        ValidateOwners(recipe.Mode, indexed.Keys);
        var residuals = BindResiduals(recipe, channels, indexed);
        var needsArticulation = recipe.SchemaVersion == RecipeV1 && recipe.Mode is "generated" or "hybrid";

        var frames = Timeline.Samples(recipe.Clock, recipe.FrameRate).ToArray();
        if ((long)frames.Length * channels.Count > MaximumKeys)
            throw new InvalidOperationException("The frame and channel product exceeds the output key budget.");
        // A mask reads the ordinary delivered articulation curve. Only the
        // expression receives extra samples where its mask changes slope.
        var closureIds = residuals.Values.Select(rule => rule.Closure.Id).ToHashSet(StringComparer.Ordinal);
        var closures = new Dictionary<string, DeliveredClosure>(StringComparer.Ordinal);
        var output = new CurveChannel[channels.Count];
        var outputKeys = 0;
        foreach (var index in Enumerable.Range(0, channels.Count).OrderBy(i => residuals.ContainsKey(rig.Channels[i].Id)))
        {
            cancellation.ThrowIfCancellationRequested();
            var channel = rig.Channels[index];
            var ticks = new SortedSet<long>(frames);
            var guards = new HashSet<long>();
            var residual = residuals.GetValueOrDefault(channel.Id);
            var active = residual is not null ? [] : SourcesFor(recipe, channel.Region)
                .Where(indexed.ContainsKey).Select(kind => indexed[kind])
                .Where(source => source.Channels.ContainsKey(channel.Id))
                .Select(source => (Source: source, Track: source.Channels[channel.Id],
                    EventTicks: IncludeSourceKeys(ticks, guards, recipe.Clock, source, source.Channels[channel.Id], cancellation))).ToArray();
            var remaining = MaximumKeys - outputKeys;
            foreach (var (source, track, _) in active)
                IncludeClampCrossings(ticks, channel, recipe.Clock, source, track, remaining, cancellation);
            var evaluateResidual = residual?.Prepare(channel, recipe.Clock, closures[residual.Closure.Id], ticks, guards, remaining, cancellation);
            if (outputKeys + ticks.Count > MaximumKeys)
                throw new InvalidOperationException("The protected source events exceed the output key budget.");
            var keys = new List<CurveKey>(ticks.Count);
            guards.ExceptWith(ticks);
            ticks.UnionWith(guards);
            if (evaluateResidual is not null) evaluateResidual = RefineResidual(ticks, evaluateResidual, remaining, cancellation);
            var evaluated = 0;
            foreach (var tick in ticks)
            {
                if ((evaluated++ & 255) == 0) cancellation.ThrowIfCancellationRequested();
                var value = evaluateResidual?.Invoke(tick) ?? OwnerValue(tick);
                var key = new CurveKey(new Tick(tick), value);
                AppendKey(keys, guards, key);
            }
            outputKeys = checked(outputKeys + keys.Count);
            if (outputKeys > MaximumKeys)
                throw new InvalidOperationException("The protected source events and ownership transitions exceed the output key budget.");
            output[index] = new CurveChannel(channel.Id, channel.Target, channel.Neutral, [.. keys]);
            if (closureIds.Contains(channel.Id))
                closures.Add(channel.Id, new DeliveredClosure(output[index].Keys, guards));

            double OwnerValue(long tick)
            {
                // Explicit zero belongs to the current owner. A missing sample leaves the next owner eligible.
                foreach (var (source, track, events) in active)
                    if (SampleAt(tick, recipe.Clock, source, track, events) is double sample)
                    {
                        if (needsArticulation && channel.Region == "articulation" && source.Track.Kind == "speech"
                            && tick < recipe.Clock.Length.Value)
                            needsArticulation = false;
                        return MapWeight(channel, track, sample);
                    }
                return Math.Clamp(channel.Neutral + 0d * channel.Gain, channel.Minimum, channel.Maximum);
            }
        }
        if (needsArticulation)
            throw new InvalidOperationException("Replacement speech must own at least one mapped articulation sample in the playable interval.");
        return new Curves("bubo-performance-curves/v1", rig.RigFingerprint, recipe.Clock, output);
    }

    public static void ValidateRecipe(Recipe recipe)
    {
        if (recipe is null || recipe.SchemaVersion is not (RecipeV1 or RecipeV2)
            || !Modes.Contains(recipe.Mode, StringComparer.Ordinal)
            || recipe.Sources is null || recipe.Sources.Length is < 1 or > 3
            || recipe.Sources.Any(source => source is null || source.Track is null) || recipe.Rig is null)
            throw new InvalidOperationException("A supported versioned recipe, rig, mode and one to three explicit sources are required.");
        ValidateResidualProfile(recipe);
        _ = Timeline.Samples(recipe.Clock, recipe.FrameRate).First();
    }

    public static IReadOnlyDictionary<string, RigChannel> ValidateRig(Rig rig)
    {
        if (rig is null || rig.SchemaVersion != "bubo-face-rig/v1" || !IsDigest(rig.RigFingerprint)
            || rig.Channels is null || rig.Channels.Length is < 1 or > MaximumChannels)
            throw new InvalidOperationException("A versioned rig map with an exact fingerprint and bounded channel list is required.");
        var names = new Dictionary<string, RigChannel>(StringComparer.Ordinal);
        var targets = new HashSet<(string, string, string)>();
        foreach (var channel in rig.Channels)
        {
            if (channel?.Id is null || !SemanticId().IsMatch(channel.Id) || !Regions.Contains(channel.Region, StringComparer.Ordinal)
                || !names.TryAdd(channel.Id, channel) || !double.IsFinite(channel.Gain) || Math.Abs(channel.Gain) > 16
                || !double.IsFinite(channel.Minimum) || !double.IsFinite(channel.Maximum) || !double.IsFinite(channel.Neutral)
                || channel.Minimum >= channel.Maximum || channel.Neutral < channel.Minimum || channel.Neutral > channel.Maximum)
                throw new InvalidOperationException("Rig channel identity, region, ownership or limits are invalid.");
            var target = channel.Target;
            if (target is null || target.Kind is not ("shapeKeyWeight" or "boneRotation")
                || !BoundName(target.Object) || !BoundName(target.Name) || !targets.Add((target.Kind, target.Object, target.Name)))
                throw new InvalidOperationException("A unique named shape key or bone rotation binding is required.");
            if (target.Kind == "boneRotation")
            {
                if (target.Axis is not { Length: 3 } axis || axis.Any(item => !double.IsFinite(item))
                    || Math.Abs(axis.Sum(item => item * item) - 1) > .000001
                    || channel.Minimum < -Math.Tau || channel.Maximum > Math.Tau)
                    throw new InvalidOperationException("Bone rotation needs a unit local axis and finite radian limits.");
            }
            else if (target.Axis is not null || target.Name == "Basis" || channel.Minimum < -10 || channel.Maximum > 10)
                throw new InvalidOperationException("The keyed shape target and limits are unsupported.");
        }
        return names;
    }

    static bool BoundName(string? value) => value is { Length: > 0 and <= 256 }
        && !string.IsNullOrWhiteSpace(value) && value.All(character => !char.IsControl(character));

    static Dictionary<string, TrackChannel> ValidateTrack(Track track, IReadOnlyDictionary<string, RigChannel> rig, ref int budget)
    {
        if (track.Channels is null || track.Channels.Length is < 1 or > MaximumChannels)
            throw new InvalidOperationException("A source needs a bounded channel list.");
        var channels = new Dictionary<string, TrackChannel>(StringComparer.Ordinal);
        foreach (var channel in track.Channels)
        {
            if (channel?.Id is null || !rig.ContainsKey(channel.Id) || !channels.TryAdd(channel.Id, channel)
                || !Normalized(channel.Neutral) || channel.Keys is null || channel.Keys.Length < 1)
                throw new InvalidOperationException("Source channel is duplicate, unsupported by the rig or missing valid keys.");
            budget = checked(budget + channel.Keys.Length);
            if (budget > MaximumKeys) throw new InvalidOperationException("Source key budget exceeded.");
            var previous = long.MinValue;
            foreach (var key in channel.Keys)
            {
                if (key is null || key.Tick.Value <= previous || key.Tick.Value > track.Clock.Length.Value
                    || key.Tick.Value < -(long)track.Clock.Rate * 30 || key.Value is double value && !Normalized(value))
                    throw new InvalidOperationException("Source keys need strictly increasing bounded ticks and finite normalized values.");
                previous = key.Tick.Value;
            }
        }
        return channels;
    }

    static bool Normalized(double value) => double.IsFinite(value) && value is >= -1 and <= 1;

    static void ValidateOwners(string mode, ICollection<string> kinds)
    {
        var speech = kinds.Contains("speech");
        var capture = kinds.Contains("capture");
        if (mode == "directed" && (kinds.Count != 1 || !kinds.Contains("authored"))
            || mode == "generated" && (!speech || capture)
            || mode == "captured" && (speech || !capture)
            || mode == "hybrid" && (!speech || !capture))
            throw new InvalidOperationException("Selected source kinds do not satisfy the explicit mode.");
    }

    static string[] SourcesFor(Recipe recipe, string region) => (recipe.Mode, region) switch
    {
        ("directed", _) => ["authored"],
        ("generated" or "hybrid", "articulation") => ["speech"],
        ("captured", "articulation") => ["capture"],
        ("generated", _) => ["authored"],
        ("hybrid", "expression") when recipe.SchemaVersion == RecipeV2 => ["authored"],
        (_, _) => ["authored", "capture"]
    };

    static double? SampleAt(long tick, Clock destination, SourceData source, TrackChannel track,
        IReadOnlyDictionary<long, long> events)
    {
        var position = events.TryGetValue(tick, out var exact)
            ? new SourcePosition(exact) : Timeline.Map(tick, destination, source.Track.Clock, source.TimeMap);
        return Sample(track.Keys, position);
    }

    static double MapWeight(RigChannel target, TrackChannel track, double sourceValue) =>
        Math.Clamp(target.Neutral + (sourceValue - track.Neutral) * target.Gain, target.Minimum, target.Maximum);

    static double UnmapWeight(RigChannel target, TrackChannel track, double level) =>
        track.Neutral + (level - target.Neutral) / target.Gain;

    static void IncludeClampCrossings(SortedSet<long> ticks, RigChannel channel, Clock clock, SourceData source,
        TrackChannel track, int remaining, CancellationToken cancellation)
    {
        if (channel.Gain == 0) return;
        IncludeThresholdCrossings(ticks, clock, source, track, UnmapWeight(channel, track, channel.Minimum), remaining, cancellation);
        IncludeThresholdCrossings(ticks, clock, source, track, UnmapWeight(channel, track, channel.Maximum), remaining, cancellation);
    }

    static void IncludeThresholdCrossings(SortedSet<long> ticks, Clock clock, SourceData source, TrackChannel track,
        double threshold, int remaining, CancellationToken cancellation)
    {
        if (!double.IsFinite(threshold) || threshold is <= -1 or >= 1) return;
        var anchors = source.TimeMap;
        var segment = 0;
        for (var index = 1; index < track.Keys.Length; ++index)
        {
            if ((index & 255) == 1) cancellation.ThrowIfCancellationRequested();
            var before = track.Keys[index - 1];
            var after = track.Keys[index];
            if (before.Value is not double start || after.Value is not double end
                || start == threshold || end == threshold || (start < threshold) == (end < threshold))
                continue;
            var input = before.Tick.Value + (after.Tick.Value - before.Tick.Value) * ((threshold - start) / (end - start));
            double crossing;
            if (anchors is null) crossing = clock.Rate == source.Track.Clock.Rate ? input
                : input * clock.Rate / source.Track.Clock.Rate;
            else
            {
                if (input < anchors[0].SourceTick.Value || input > anchors[^1].SourceTick.Value) continue;
                while (input > anchors[segment + 1].SourceTick.Value) segment++;
                var a = anchors[segment];
                var b = anchors[segment + 1];
                crossing = a.DestinationTick.Value + (input - a.SourceTick.Value) * (b.DestinationTick.Value - a.DestinationTick.Value)
                    / (b.SourceTick.Value - a.SourceTick.Value);
            }
            var first = checked((long)Math.Floor(crossing));
            var last = checked((long)Math.Ceiling(crossing));
            if (first >= 0 && first <= clock.Length.Value) ticks.Add(first);
            if (last >= 0 && last <= clock.Length.Value) ticks.Add(last);
            CheckCalibrationBudget(ticks, remaining);
        }
    }

    static void CheckCalibrationBudget(SortedSet<long> ticks, int remaining)
    {
        if (ticks.Count > remaining)
            throw new InvalidOperationException("The calibrated curve exceeds the output key budget.");
    }

    static Dictionary<long, long> IncludeSourceKeys(SortedSet<long> ticks, HashSet<long> guards, Clock destination,
        SourceData source, TrackChannel channel, CancellationToken cancellation)
    {
        var segment = 0;
        var events = new Dictionary<long, long>();
        if (source.TimeMap is { } anchors)
            foreach (var anchor in anchors) ticks.Add(anchor.DestinationTick.Value);
        for (var index = 0; index < channel.Keys.Length; ++index)
        {
            if ((index & 255) == 0) cancellation.ThrowIfCancellationRequested();
            var key = channel.Keys[index];
            var input = key.Tick.Value;
            if (input < 0) continue;
            long result;
            bool rounded;
            if (source.TimeMap is { } points)
            {
                if (input < points[0].SourceTick.Value || input > points[^1].SourceTick.Value) continue;
                while (input > points[segment + 1].SourceTick.Value) segment++;
                var a = points[segment];
                var b = points[segment + 1];
                var numerator = (BigInteger)(input - a.SourceTick.Value) * (b.DestinationTick.Value - a.DestinationTick.Value);
                var denominator = b.SourceTick.Value - a.SourceTick.Value;
                var offset = Timeline.Round(numerator, denominator);
                result = checked(a.DestinationTick.Value + offset);
                rounded = numerator != (BigInteger)offset * denominator;
            }
            else
            {
                result = Timeline.Convert(input, source.Track.Clock.Rate, destination.Rate);
                rounded = (Int128)result * source.Track.Clock.Rate != (Int128)input * destination.Rate;
            }
            if (result > destination.Length.Value) continue;
            if (!events.TryAdd(result, input)) throw new InvalidOperationException("Distinct source events collapse onto the same master tick.");
            ticks.Add(result);
            if (key.Value is not null)
            {
                // A rounded source key owns its exact value only at the selected
                // master tick. Keep the continuous map on either side of it.
                if (result > 0 && (rounded || index == 0 || channel.Keys[index - 1].Value is null)) guards.Add(result - 1);
                if (result < destination.Length.Value && (rounded || index + 1 == channel.Keys.Length || channel.Keys[index + 1].Value is null))
                    guards.Add(result + 1);
            }
        }
        return events;
    }

    static void AppendKey(List<CurveKey> keys, HashSet<long> guards, CurveKey key)
    {
        while (keys.Count > 1 && guards.Contains(keys[^1].Tick.Value) && IsLinearBetween(keys[^2], keys[^1], key))
            keys.RemoveAt(keys.Count - 1);
        keys.Add(key);
    }

    static bool IsLinearBetween(CurveKey left, CurveKey middle, CurveKey right)
    {
        var ratio = (double)(middle.Tick.Value - left.Tick.Value) / (right.Tick.Value - left.Tick.Value);
        return middle.Value == left.Value + (right.Value - left.Value) * ratio;
    }

    static double? Sample(TrackKey[] keys, SourcePosition position)
    {
        var left = 0;
        var right = keys.Length - 1;
        if (position.Tick < keys[left].Tick.Value || position.Tick > keys[right].Tick.Value
            || position.Tick == keys[right].Tick.Value && position.Fraction != 0) return null;
        while (right - left > 1)
        {
            var mid = left + (right - left) / 2;
            if (keys[mid].Tick.Value <= position.Tick) left = mid;
            else right = mid;
        }
        var a = keys[left];
        var b = keys[right];
        if (position.Tick == a.Tick.Value && position.Fraction == 0) return a.Value;
        if (position.Tick == b.Tick.Value && position.Fraction == 0) return b.Value;
        if (a.Value is not double first || b.Value is not double last) return null;
        var ratio = (position.Tick - a.Tick.Value + position.Fraction) / (b.Tick.Value - a.Tick.Value);
        return first + (last - first) * ratio;
    }

    sealed record SourceData(Track Track, TimeAnchor[]? TimeMap, Dictionary<string, TrackChannel> Channels);
}
