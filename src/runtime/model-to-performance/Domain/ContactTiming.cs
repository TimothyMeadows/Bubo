namespace Bubo.Performance.Domain;

public sealed record VisualContactEvent(string Id, string Window, string Probe, string Transition,
    Tick EarliestTick, Tick LatestTick);

public sealed record LipContactWindow(string Id, string Probe, string PhysicalPair, Tick Start, Tick End, Tick Step, double MaximumGap)
{
    public string Kind { get; init; } = ContactTiming.LipContactKind;
    public double MinimumGap { get; init; }
    public string? EvaluatedPair { get; init; }
    public string? MotionPair { get; init; }
    public string? SampledPair { get; init; }
    public string? UnverifiedMotionScope { get; init; }
}

public sealed record LipContactSample(string Window, string Probe, Tick Tick, double Gap, double MaximumGap, bool Contact)
{
    public double MinimumGap { get; init; }
}

public sealed record MeasuredContactTransition(Tick BeforeTick, Tick AfterTick);

public sealed record ContactEventTiming(string Id, string Window, string Probe, string Transition, Tick EarliestTick,
    Tick LatestTick, string Outcome, int Crossings, MeasuredContactTransition? Bracket = null,
    Tick? MinimumSignedError = null, Tick? MaximumSignedError = null);

public sealed record TimingRange(double MinimumMilliseconds, double MaximumMilliseconds);

public sealed record ContactTimingReport(int AnnotatedEvents, int MatchedEvents, int MissedEvents, int AmbiguousEvents,
    int EarlyEvents, int LateEvents, int WithinEvents, int UncertainEvents,
    TimingRange? MeanSignedError, TimingRange? MedianAbsoluteError, TimingRange? P95AbsoluteError, bool Passed,
    IReadOnlyList<ContactEventTiming> Events);

public static class ContactTiming
{
    public const string LipContactKind = "lip-contact";
    public const string LipToothContactKind = "lip-tooth-contact";
    public const int MaximumEvents = 48;
    public const int MaximumMeasurements = 1024;
    public const int MaximumTicksPerWindow = 240;
    public const int MedianMinimumEvents = 5;
    public const int P95MinimumEvents = 20;
    public const int MedianLimitMs = 40;
    public const int P95LimitMs = 80;

    public static bool IsValidContactBand(string kind, double minimum, double maximum) =>
        double.IsFinite(maximum) && maximum is >= 0 and <= 10 && (kind switch
        {
            LipContactKind => minimum == 0,
            LipToothContactKind => double.IsFinite(minimum) && minimum is >= -.01 and <= 0,
            _ => false
        });

    public static ContactTimingReport Score(Clock clock, IReadOnlyList<VisualContactEvent> events,
        IReadOnlyList<LipContactWindow> windows, IReadOnlyList<LipContactSample> measurements)
    {
        Timeline.ValidateClock(clock);
        if (events.Count is < 1 or > MaximumEvents || windows.Count is < 1 or > MaximumEvents
            || measurements.Count is < 1 or > MaximumMeasurements)
            throw new InvalidOperationException("Contact timing exceeds its bounded event, window or observation inventory.");

        var indexedWindows = new Dictionary<(string Window, string Probe), LipContactWindow>();
        foreach (var window in windows)
        {
            if (window is null || string.IsNullOrEmpty(window.Id) || string.IsNullOrEmpty(window.Probe) || !Mixer.IsDigest(window.PhysicalPair)
                || window.EvaluatedPair is not null && !Mixer.IsDigest(window.EvaluatedPair)
                || window.MotionPair is not null && !Mixer.IsDigest(window.MotionPair)
                || window.SampledPair is not null && !Mixer.IsDigest(window.SampledPair)
                || window.UnverifiedMotionScope is not null && !Mixer.IsDigest(window.UnverifiedMotionScope)
                || window.Start.Value < 0 || window.End.Value <= window.Start.Value || window.End.Value > clock.Length.Value
                || window.Step.Value < 1 || window.Step.Value > clock.Length.Value
                || !IsValidContactBand(window.Kind, window.MinimumGap, window.MaximumGap)
                || !indexedWindows.TryAdd((window.Id, window.Probe), window))
                throw new InvalidOperationException("Invalid or duplicate contact timing window.");
        }
        var sampleGroups = new Dictionary<(string Window, string Probe), List<LipContactSample>>();
        foreach (var sample in measurements)
        {
            if (sample is null || !indexedWindows.TryGetValue((sample.Window, sample.Probe), out var window)
                || sample.MinimumGap != window.MinimumGap || sample.MaximumGap != window.MaximumGap || !double.IsFinite(sample.Gap)
                || sample.Contact != (sample.Gap >= window.MinimumGap && sample.Gap <= window.MaximumGap))
                throw new InvalidOperationException("A timing sample differs from its calibrated contact band or observation scope.");
            if (sample.Gap < window.MinimumGap)
                throw new InvalidOperationException(window.Kind == LipToothContactKind
                    ? "The selected lip-tooth timing window contains penetration below its calibrated minimum clearance."
                    : "A timing sample differs from its calibrated lip-contact threshold or observation scope.");
            if (!sampleGroups.TryGetValue((sample.Window, sample.Probe), out var group))
                sampleGroups.Add((sample.Window, sample.Probe), group = []);
            group.Add(sample);
        }
        foreach (var (name, window) in indexedWindows)
        {
            if (!sampleGroups.TryGetValue(name, out var group))
                throw new InvalidOperationException("A timing window is missing its calibrated contact samples.");
            ValidateSchedule(window, group);
        }

        var eventIds = new HashSet<string>(StringComparer.Ordinal);
        var searches = new Dictionary<(string Pair, string Transition, string Basis), List<LipContactWindow>>();
        var results = new List<ContactEventTiming>(events.Count);
        foreach (var expected in events)
        {
            if (expected is null || !Mixer.IsSemanticId(expected.Id) || !eventIds.Add(expected.Id)
                || expected.Transition is not ("close" or "open")
                || !indexedWindows.TryGetValue((expected.Window, expected.Probe), out var window)
                || expected.EarliestTick.Value < window.Start.Value || expected.LatestTick.Value < expected.EarliestTick.Value
                || expected.LatestTick.Value > window.End.Value)
                throw new InvalidOperationException("A contact timing event must use a unique id and exact bounds inside its measured window.");
            AddSearch((window.PhysicalPair, expected.Transition, "declared"), window);
            if (window.EvaluatedPair is { } evaluated) AddSearch((evaluated, expected.Transition, "evaluated"), window);
            if (window.MotionPair is { } motion) AddSearch((motion, expected.Transition, "motion"), window);
            if (window.SampledPair is { } sampled) AddSearch((sampled, expected.Transition, "sampled"), window);
            if (window.UnverifiedMotionScope is { } scope) AddSearch((scope, expected.Transition, "historical"), window);
            results.Add(Measure(expected, sampleGroups[(expected.Window, expected.Probe)]));
        }

        return Summarize(clock, results);

        void AddSearch((string Pair, string Transition, string Basis) search, LipContactWindow window)
        {
            if (!searches.TryGetValue(search, out var usedWindows)) searches.Add(search, usedWindows = []);
            if (usedWindows.Any(previous => previous.Start.Value < window.End.Value && window.Start.Value < previous.End.Value))
                throw new InvalidOperationException(search.Basis == "historical"
                    ? "Historical contact windows might count the same physical transition. Rerun contact QA to establish independent probe motion."
                    : "Search windows for the same contact transition and physical probe pair must not overlap.");
            usedWindows.Add(window);
        }
    }

    static void ValidateSchedule(LipContactWindow window, List<LipContactSample> group)
    {
        var length = window.End.Value - window.Start.Value;
        var intervals = length / window.Step.Value + (length % window.Step.Value == 0 ? 0 : 1);
        if (intervals >= MaximumTicksPerWindow || group.Count != intervals + 1)
            throw new InvalidOperationException("Contact timing requires complete bounded coverage of the exact probe sample schedule.");
        group.Sort((first, second) => first.Tick.Value.CompareTo(second.Tick.Value));
        for (var index = 0; index < group.Count; index++)
        {
            var expected = index == group.Count - 1 ? window.End.Value : window.Start.Value + index * window.Step.Value;
            if (group[index].Tick.Value != expected)
                throw new InvalidOperationException("Contact timing samples are duplicated, missing or off the exact probe sample schedule.");
        }
    }

    static ContactEventTiming Measure(VisualContactEvent expected, IReadOnlyList<LipContactSample> samples)
    {
        var target = expected.Transition == "close";
        var count = 0;
        MeasuredContactTransition? bracket = null;
        for (var index = 1; index < samples.Count; index++)
        {
            var before = samples[index - 1];
            var after = samples[index];
            if (before.Contact == target || after.Contact != target) continue;
            count++;
            bracket = new(before.Tick, after.Tick);
        }
        if (count != 1 || bracket is null)
            return Result(count == 0 ? "missed" : "ambiguous");

        var first = SignedDistance(bracket.BeforeTick.Value, expected);
        var last = SignedDistance(bracket.AfterTick.Value, expected);
        var outcome = last < 0 ? "early" : first > 0 ? "late" : first == 0 && last == 0 ? "within" : "uncertain";
        return Result(outcome) with { Bracket = bracket, MinimumSignedError = new(first), MaximumSignedError = new(last) };

        ContactEventTiming Result(string outcome) => new(expected.Id, expected.Window, expected.Probe, expected.Transition,
            expected.EarliestTick, expected.LatestTick, outcome, count);
    }

    static long SignedDistance(long tick, VisualContactEvent expected)
    {
        if (tick < expected.EarliestTick.Value) return tick - expected.EarliestTick.Value;
        return tick > expected.LatestTick.Value ? tick - expected.LatestTick.Value : 0;
    }

    static ContactTimingReport Summarize(Clock clock, IReadOnlyList<ContactEventTiming> results)
    {
        var matched = results.Where(result => result.Bracket is not null).ToArray();
        var signedMinimum = Array.ConvertAll(matched, result => result.MinimumSignedError!.Value.Value);
        var signedMaximum = Array.ConvertAll(matched, result => result.MaximumSignedError!.Value.Value);
        var minimum = new long[matched.Length];
        var maximum = new long[matched.Length];
        for (var index = 0; index < matched.Length; index++)
        {
            var a = signedMinimum[index];
            var b = signedMaximum[index];
            minimum[index] = a <= 0 && b >= 0 ? 0 : Math.Min(Math.Abs(a), Math.Abs(b));
            maximum[index] = Math.Max(Math.Abs(a), Math.Abs(b));
        }
        Array.Sort(minimum);
        Array.Sort(maximum);

        double Ms(long tickNumerator, int count = 1) => (double)(tickNumerator * 1000m / (clock.Rate * (decimal)count));
        TimingRange? bias = matched.Length == 0 ? null : new(Ms(signedMinimum.Sum(), matched.Length), Ms(signedMaximum.Sum(), matched.Length));
        TimingRange? median = matched.Length < MedianMinimumEvents ? null : new(Ms(MedianNumerator(minimum), 2), Ms(MedianNumerator(maximum), 2));
        var rank = (matched.Length * 95 + 99) / 100 - 1;
        TimingRange? p95 = matched.Length < P95MinimumEvents ? null : new(Ms(minimum[rank]), Ms(maximum[rank]));
        var passed = matched.Length == results.Count && matched.Length >= P95MinimumEvents
            && MedianNumerator(maximum) * 1000 <= 2L * MedianLimitMs * clock.Rate
            && maximum[rank] * 1000 <= (long)P95LimitMs * clock.Rate;
        int Count(string outcome) => results.Count(result => result.Outcome == outcome);
        return new(results.Count, matched.Length, Count("missed"), Count("ambiguous"), Count("early"), Count("late"),
            Count("within"), Count("uncertain"), bias, median, p95, passed, results);
    }

    static long MedianNumerator(long[] sorted) => sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2];
}
