using System.Globalization;
using System.Numerics;

namespace Bubo.Performance.Domain;

public static partial class Mixer
{
    public const string RecipeV1 = "bubo-performance-recipe/v1";
    public const string RecipeV2 = "bubo-performance-recipe/v2";
    public const string ResidualSchema = "bubo-performance-expression-residual/v1";
    public const int MaximumResidualRules = 32;
    const int MinimumClosureDecimalPlaces = 3;
    const double MaximumResidualInterpolationError = .00025;

    static void ValidateResidualProfile(Recipe recipe)
    {
        var profile = recipe.ExpressionResidual;
        if (recipe.SchemaVersion == RecipeV1 && profile is null) return;
        if (recipe.SchemaVersion != RecipeV2 || recipe.Mode is not ("generated" or "hybrid")
            || profile?.SchemaVersion != ResidualSchema || profile.Rules is not { Length: >= 1 and <= MaximumResidualRules })
            throw new InvalidOperationException("Expression residuals need an explicit v2 generated or hybrid recipe and a bounded profile.");
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in profile.Rules)
        {
            if (rule is null || !IsSemanticId(rule.Channel) || !IsSemanticId(rule.ClosureChannel) || rule.Channel == rule.ClosureChannel
                || !unique.Add(rule.Channel) || rule.ExpressionSource != "authored"
                    && !(rule.ExpressionSource == "capture" && recipe.Mode == "hybrid")
                || !(rule.MaximumResidual is > 0 and <= 1) || !(rule.ClosureThreshold is > 0 and <= 1))
                throw new InvalidOperationException("Expression residual rules need unique targets, separate closure channels, eligible sources and normalized limits.");
        }
    }

    static Dictionary<string, BoundResidual> BindResiduals(Recipe recipe, IReadOnlyDictionary<string, RigChannel> rig,
        IReadOnlyDictionary<string, SourceData> sources)
    {
        var result = new Dictionary<string, BoundResidual>(StringComparer.Ordinal);
        if (recipe.ExpressionResidual is not { } profile) return result;
        var speech = sources["speech"];
        if (speech.Track.Clock != recipe.Clock)
            throw new InvalidOperationException("Expression residuals need replacement speech on the exact master clock.");
        foreach (var rule in profile.Rules)
        {
            if (!rig.TryGetValue(rule.Channel, out var target) || !UnsignedShape(target, "expression")
                || !rig.TryGetValue(rule.ClosureChannel, out var closure) || !UnsignedShape(closure, "articulation"))
                throw new InvalidOperationException("The residual target and independent speech closure must be calibrated unsigned rig shape keys.");
            if (!speech.Channels.TryGetValue(rule.ClosureChannel, out var closureTrack)
                || rule.ClosureThreshold <= closure.Neutral || rule.ClosureThreshold > MapWeight(closure, closureTrack, 1))
                throw new InvalidOperationException("The declared speech closure signal must support the selected threshold above calibrated neutral.");
            // Avoid turning the float precision of the delivered weight into a
            // large discontinuity in the residual mask near calibrated neutral.
            if (!HasMinimumClosureSpan(closure.Neutral, rule.ClosureThreshold))
                throw new InvalidOperationException("The speech closure threshold must be at least 0.001 above calibrated neutral.");
            if (!sources.TryGetValue(rule.ExpressionSource, out var expression)
                || !expression.Channels.TryGetValue(rule.Channel, out var expressionTrack))
                throw new InvalidOperationException("The selected source must explicitly contain the expression residual channel.");
            var speechTrack = speech.Channels.GetValueOrDefault(rule.Channel);
            RequireUnsigned(closureTrack);
            RequireUnsigned(expressionTrack);
            if (speechTrack is not null) RequireUnsigned(speechTrack);
            result.Add(rule.Channel, new BoundResidual(rule, closure, speech, closureTrack, speechTrack, expression, expressionTrack));
        }
        return result;
    }

    static bool HasMinimumClosureSpan(double neutral, double threshold)
    {
        // Compare the round-trip decimal values without rounding their difference back to a double.
        var (baseValue, basePlaces) = RoundTripDecimal(neutral);
        var (limitValue, limitPlaces) = RoundTripDecimal(threshold);
        var scale = Math.Max(MinimumClosureDecimalPlaces, Math.Max(basePlaces, limitPlaces));
        var difference = limitValue * BigInteger.Pow(10, scale - limitPlaces) - baseValue * BigInteger.Pow(10, scale - basePlaces);
        return difference >= BigInteger.Pow(10, scale - MinimumClosureDecimalPlaces);
    }

    static (BigInteger Value, int DecimalPlaces) RoundTripDecimal(double value)
    {
        var culture = CultureInfo.InvariantCulture;
        var scientific = value.ToString("R", culture).Split('E');
        var exponent = scientific.Length == 1 ? 0 : int.Parse(scientific[1], culture);
        var significand = scientific[0].Split('.');
        var fraction = significand.Length == 1 ? string.Empty : significand[1];
        var decimalPlaces = fraction.Length - exponent;
        return (BigInteger.Parse(significand[0] + fraction, culture), decimalPlaces);
    }

    static bool UnsignedShape(RigChannel channel, string region) => channel.Region == region
        && channel.Target.Kind == "shapeKeyWeight" && channel.Minimum == 0 && channel.Maximum == 1 && channel.Gain > 0;

    static void RequireUnsigned(TrackChannel track)
    {
        if (track.Neutral < 0 || track.Keys.Any(key => key.Value < 0))
            throw new InvalidOperationException("The expression residual profile only accepts unsigned weights on its selected signals.");
    }

    static Dictionary<string, DeliveredClosure> BuildClosureCurves(IEnumerable<BoundResidual> residuals,
        Clock clock, long[] frames, CancellationToken cancellation)
    {
        var result = new Dictionary<string, DeliveredClosure>(StringComparer.Ordinal);
        var total = 0;
        foreach (var group in residuals.GroupBy(binding => binding.Closure.Id, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            var source = group.First();
            var ticks = new SortedSet<long>(frames);
            var guards = new HashSet<long>();
            var events = IncludeSourceKeys(ticks, guards, clock, source.Speech, source.ClosureTrack);
            var remaining = MaximumKeys - total;
            CheckResidualBudget(ticks, remaining);
            var levels = group.Select(binding => binding.Rule.ClosureThreshold)
                .Append(source.Closure.Neutral).Append(source.Closure.Minimum).Append(source.Closure.Maximum).Distinct();
            foreach (var level in levels)
                IncludeThresholdCrossings(ticks, clock, source.Speech, source.ClosureTrack,
                    UnmapWeight(source.Closure, source.ClosureTrack, level), remaining, cancellation);
            guards.ExceptWith(ticks);
            ticks.UnionWith(guards);
            CheckResidualBudget(ticks, remaining);
            var keys = new List<CurveKey>(ticks.Count);
            var evaluated = 0;
            foreach (var tick in ticks)
            {
                if ((evaluated++ & 255) == 0) cancellation.ThrowIfCancellationRequested();
                var raw = SampleAt(tick, clock, source.Speech, source.ClosureTrack, events);
                var weight = raw is double value ? MapWeight(source.Closure, source.ClosureTrack, value) : source.Closure.Neutral;
                AppendKey(keys, guards, new CurveKey(new Tick(tick), weight));
            }
            total += keys.Count;
            result.Add(group.Key, new DeliveredClosure([.. keys], guards));
        }
        return result;
    }

    static double UnmapWeight(RigChannel target, TrackChannel track, double level) =>
        track.Neutral + (level - target.Neutral) / target.Gain;

    static void CheckResidualBudget(SortedSet<long> ticks, int remaining)
    {
        if (ticks.Count > remaining)
            throw new InvalidOperationException("The calibrated expression residual exceeds the output key budget.");
    }

    static void IncludeThresholdCrossings(SortedSet<long> ticks, Clock clock, SourceData source, TrackChannel track,
        double threshold, int remaining, CancellationToken cancellation)
    {
        if (threshold is < 0 or > 1) return;
        var anchors = source.TimeMap;
        var segment = 0;
        for (var index = 1; index < track.Keys.Length; ++index)
        {
            if ((index & 255) == 1) cancellation.ThrowIfCancellationRequested();
            var before = track.Keys[index - 1];
            var after = track.Keys[index];
            if (before.Value is not double start || after.Value is not double end || (start >= threshold) == (end >= threshold))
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
            CheckResidualBudget(ticks, remaining);
        }
    }

    static Func<long, double> RefineResidual(SortedSet<long> ticks, Func<long, double> evaluate, int remaining,
        CancellationToken cancellation)
    {
        CheckResidualBudget(ticks, remaining);
        var boundaries = ticks.ToArray();
        var samples = new Dictionary<long, double>();
        for (var index = 1; index < boundaries.Length; ++index)
            Refine(boundaries[index - 1], boundaries[index]);
        return SampleOnce;

        double SampleOnce(long tick)
        {
            if (samples.TryGetValue(tick, out var existing)) return existing;
            if ((samples.Count & 255) == 0) cancellation.ThrowIfCancellationRequested();
            if (samples.Count >= MaximumKeys * 3)
                throw new InvalidOperationException("The calibrated expression residual exceeds its sampling budget.");
            var value = evaluate(tick);
            samples.Add(tick, value);
            return value;
        }

        void Refine(long left, long right)
        {
            var duration = right - left;
            if (duration < 2) return;
            var delta = Math.Max(1, duration / 3);
            var first = left + delta;
            var last = right - delta;
            var start = SampleOnce(left);
            var change = SampleOnce(right) - start;
            var p = (double)(first - left) / duration;
            var firstError = SampleOnce(first) - (start + change * p);
            var bound = Math.Abs(firstError);
            if (first != last)
            {
                // The headroom, expression and closure are each linear between
                // their knots. The product minus its chord is t(1-t) times a line.
                var q = (double)(last - left) / duration;
                var lastError = SampleOnce(last) - (start + change * q);
                var near = firstError / (p * (1 - p));
                var far = lastError / (q * (1 - q));
                var slope = (far - near) / (q - p);
                bound = .25 * Math.Max(Math.Abs(near - p * slope), Math.Abs(far + (1 - q) * slope));
            }
            if (bound <= MaximumResidualInterpolationError) return;
            var middle = left + duration / 2;
            ticks.Add(middle);
            CheckResidualBudget(ticks, remaining);
            Refine(left, middle);
            Refine(middle, right);
        }
    }

    sealed record DeliveredClosure(CurveKey[] Keys, HashSet<long> AvailabilityGuards)
    {
        internal double Sample(long tick)
        {
            var left = 0;
            var right = Keys.Length - 1;
            while (right - left > 1)
            {
                var middle = left + (right - left) / 2;
                if (Keys[middle].Tick.Value <= tick) left = middle;
                else right = middle;
            }
            var a = Keys[left];
            var b = Keys[right];
            if (tick == a.Tick.Value) return a.Value;
            if (tick == b.Tick.Value) return b.Value;
            var fraction = (double)(tick - a.Tick.Value) / (b.Tick.Value - a.Tick.Value);
            return a.Value + (b.Value - a.Value) * fraction;
        }
    }

    sealed record BoundResidual(ExpressionResidualRule Rule, RigChannel Closure, SourceData Speech, TrackChannel ClosureTrack,
        TrackChannel? SpeechTrack, SourceData Expression, TrackChannel ExpressionTrack)
    {
        internal Func<long, double> Prepare(RigChannel channel, Clock clock, DeliveredClosure delivered,
            SortedSet<long> ticks, HashSet<long> guards, int remaining, CancellationToken cancellation)
        {
            var expressionEvents = IncludeSourceKeys(ticks, guards, clock, Expression, ExpressionTrack);
            var projected = 0;
            foreach (var (tick, sourceTick) in expressionEvents)
            {
                if ((projected++ & 255) == 0) cancellation.ThrowIfCancellationRequested();
                var actual = Timeline.Map(tick, clock, Expression.Track.Clock, Expression.TimeMap);
                if (actual.Tick == sourceTick && actual.Fraction == 0) continue;
                // A rounded source event keeps its original value at its owned
                // tick. Isolate that override from continuous retime on both sides.
                if (tick > 0) ticks.Add(tick - 1);
                if (tick < clock.Length.Value) ticks.Add(tick + 1);
                CheckResidualBudget(ticks, remaining);
            }
            var speechEvents = SpeechTrack is null ? null : IncludeSourceKeys(ticks, guards, clock, Speech, SpeechTrack);
            foreach (var key in delivered.Keys) ticks.Add(key.Tick.Value);
            // Equal articulation weights can still separate observed and missing closure.
            ticks.UnionWith(delivered.AvailabilityGuards);
            CheckResidualBudget(ticks, remaining);
            if (SpeechTrack is { } track)
            {
                IncludeThresholdCrossings(ticks, clock, Speech, track, UnmapWeight(channel, track, channel.Minimum), remaining, cancellation);
                IncludeThresholdCrossings(ticks, clock, Speech, track, UnmapWeight(channel, track, channel.Maximum), remaining, cancellation);
            }
            IncludeThresholdCrossings(ticks, clock, Expression, ExpressionTrack, ExpressionTrack.Neutral, remaining, cancellation);
            IncludeThresholdCrossings(ticks, clock, Expression, ExpressionTrack, ExpressionTrack.Neutral + 1 / channel.Gain, remaining, cancellation);
            return Evaluate;

            double Evaluate(long tick)
            {
                var speechValue = SpeechTrack is null ? null : SampleAt(tick, clock, Speech, SpeechTrack, speechEvents!);
                var baseline = speechValue is double weight ? MapWeight(channel, SpeechTrack!, weight) : channel.Neutral;
                var expression = SampleAt(tick, clock, Expression, ExpressionTrack, expressionEvents);
                var closure = Sample(ClosureTrack.Keys, new SourcePosition(tick));
                if (expression is null || closure is null) return baseline;
                var closureWeight = delivered.Sample(tick);
                if (closureWeight >= Rule.ClosureThreshold) return baseline;
                var closureMask = 1 - Math.Clamp((closureWeight - Closure.Neutral) / (Rule.ClosureThreshold - Closure.Neutral), 0, 1);
                var amount = Math.Clamp((expression.Value - ExpressionTrack.Neutral) * channel.Gain, 0, 1);
                return baseline + (1 - baseline) * amount * Rule.MaximumResidual * closureMask;
            }
        }
    }
}
