using Bubo.Performance.Domain;

internal static class ContactTimingFixtures
{
    internal static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new Clock(1_000, new Tick(30_000));
        var cases = new[]
        {
            Case(0, 250, 100, 248, 250, "close", [false, false, false, true]),
            Case(1, 250, 100, 10, 50, "close", [false, false, true, true]),
            Case(2, 250, 100, 100, 150, "close", [false, true, true, true]),
            Case(3, 250, 100, 0, 100, "open", [true, false, false, false]),
            Case(4, 400, 100, 50, 150, "close", [false, true, false, true, false]),
            Case(5, 250, 100, 120, 220, "close", [true, true, true, true]),
            Case(6, 250, 100, 201, 230, "close", [false, true, true, true]),
        };
        var scored = Score(cases);
        check(scored.AnnotatedEvents == 7 && scored.MatchedEvents == 5 && scored.MissedEvents == 1
            && scored.AmbiguousEvents == 1 && scored.EarlyEvents == 1 && scored.LateEvents == 1,
            "contact timing counts early, late, missed and ambiguous annotations separately");
        check(scored.Events[0].Bracket == new MeasuredContactTransition(new(200), new(250))
            && scored.Events[0].MinimumSignedError == new Tick(-48) && scored.Events[0].MaximumSignedError == new Tick(0)
            && scored.Events[0].Outcome == "uncertain",
            "an irregular terminal cadence preserves a bracket that straddles an expected opening edge");
        check(scored.Events[1].MinimumSignedError == new Tick(50) && scored.Events[1].MaximumSignedError == new Tick(150)
            && scored.Events[6].Outcome == "early" && scored.Events[4].Crossings == 2 && scored.Events[5].Crossings == 0,
            "timing reports conservative signed bounds and refuses to guess when several or no transitions are observed");
        check(scored.Events[2].Outcome == "uncertain" && scored.Events[2].Bracket?.AfterTick == new Tick(2100)
            && scored.Events[3].Outcome == "within" && scored.Events[3].Transition == "open",
            "an exact observed edge with prior uncertainty is distinct from a release bracket wholly inside the annotation");
        check(scored.MedianAbsoluteError is not null && scored.P95AbsoluteError is null && !scored.Passed
            && Score(cases[..4]).MedianAbsoluteError is null,
            "low matched-event coverage suppresses the relevant median and p95 estimates");

        var withinLimits = Enumerable.Range(0, 20).Select(i => i switch
        {
            18 => Case(i, 120, 40, 0, 0, "close", [false, false, true, true]),
            19 => Case(i, 120, 40, 0, 0, "close", [false, false, false, true]),
            _ => Case(i, 120, 40, 40, 40, "close", [false, false, true, true])
        }).ToArray();
        var all = Score(withinLimits);
        check(all.Passed && all.MatchedEvents == 20 && all.MedianAbsoluteError == new TimingRange(0, 40)
            && all.P95AbsoluteError == new TimingRange(40, 80),
            "twenty matching events give nearest-rank p95 and exact inclusive median and p95 upper thresholds");
        withinLimits[18] = Case(18, 81, 40, 0, 0, "close", [false, false, false, true]);
        check(!Score(withinLimits).Passed && Score(withinLimits).P95AbsoluteError == new TimingRange(80, 81),
            "a one-tick increase above the conservative p95 limit fails the technical criterion");
        withinLimits[18] = Case(18, 120, 40, 0, 0, "close", [true, true, true, true]);
        check(!Score(withinLimits).Passed && Score(withinLimits).MissedEvents == 1 && Score(withinLimits).P95AbsoluteError is null,
            "a missed event cannot be hidden by a favorable percentile across the remaining matches");

        var trial = cases[0];
        reject(() => ContactTiming.Score(clock, [trial.Event], [trial.Window], trial.Samples[..^1]),
            "a missing terminal measurement cannot become an apparent contact transition");
        reject(() => ContactTiming.Score(clock, [trial.Event], [trial.Window],
            [.. trial.Samples[..^1], trial.Samples[^2]]), "duplicate probe samples cannot conceal a missing scheduled tick");
        reject(() => ContactTiming.Score(clock, [trial.Event], [trial.Window],
            [.. trial.Samples[..^1], trial.Samples[^1] with { Tick = new Tick(249) }]), "an off-grid sample cannot move a contact timing bracket");
        reject(() => ContactTiming.Score(clock, [trial.Event], [trial.Window],
            [.. trial.Samples[..^1], trial.Samples[^1] with { Contact = false }]), "a tampered contact result cannot disagree with the observed numeric distance");
        reject(() => ContactTiming.Score(clock, [trial.Event], [trial.Window],
            [.. trial.Samples[..^1], trial.Samples[^1] with { MaximumGap = .02 }]), "a tampered report cannot replace the original calibrated contact threshold");
        reject(() => ContactTiming.Score(clock, [trial.Event, trial.Event with { Id = "duplicated-transition" }], [trial.Window], trial.Samples),
            "the same physical transition cannot supply two outcomes for percentile coverage");

        ContactTimingReport Score(IEnumerable<TimingCase> data)
        {
            var items = data.ToArray();
            return ContactTiming.Score(clock, items.Select(c => c.Event).ToArray(), items.Select(c => c.Window).ToArray(),
                items.SelectMany(c => c.Samples).Reverse().ToArray());
        }
    }

    sealed record TimingCase(VisualContactEvent Event, LipContactWindow Window, LipContactSample[] Samples);

    static TimingCase Case(int index, long end, long step, long earliest, long latest, string transition, bool[] states)
    {
        var start = index * 1_000;
        var window = new LipContactWindow($"search-{index}", "seal", new(start), new(start + end), new(step), .01);
        var annotation = new VisualContactEvent($"event-{index}", window.Id, window.Probe, transition,
            new(start + earliest), new(start + latest));
        var samples = states.Select((contact, value) => new LipContactSample(window.Id, window.Probe,
            new(start + Math.Min(end, value * step)), contact ? .01 : .02, window.MaximumGap, contact)).ToArray();
        return new TimingCase(annotation, window, samples);
    }
}
