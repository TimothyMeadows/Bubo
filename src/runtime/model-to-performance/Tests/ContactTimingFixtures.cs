using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;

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
        var unusualRate = Enumerable.Range(0, 20).Select(index => index switch
        {
            18 => Case(index, 882, 294, 0, 0, "close", [false, false, true, true]),
            19 => Case(index, 882, 294, 0, 0, "close", [false, false, false, true]),
            _ => Case(index, 882, 294, 294, 294, "close", [false, false, true, true])
        }).ToArray();
        var unusualReport = ContactTiming.Score(new Clock(7350, clock.Length), unusualRate.Select(item => item.Event).ToArray(),
            unusualRate.Select(item => item.Window).ToArray(), unusualRate.SelectMany(item => item.Samples).ToArray());
        var serialized = JsonNode.Parse(PerformanceJson.Encode(unusualReport))!;
        check(serialized["passed"]!.GetValue<bool>()
            && serialized["medianAbsoluteError"]!["maximumMilliseconds"]!.GetValue<double>() == 40
            && serialized["p95AbsoluteError"]!["maximumMilliseconds"]!.GetValue<double>() == 80,
            "the 7350 Hz receipt displays the exact inclusive 40 and 80 ms limits used by its technical verdict");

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
        var single = Case(0, 120, 40, 40, 80, "close", [false, false, true, true]);
        var aliases = Enumerable.Range(0, 20).Select(i => Alias(single, i, single.Window.PhysicalPair)).ToArray();
        reject(() => Score(aliases), "twenty differently named after-calibration aliases cannot promote one crossing into p95 coverage");
        check(Score([aliases[0], Alias(single, 1, new string('b', 64))]).MatchedEvents == 2,
            "different calibrated endpoints remain independently measurable in overlapping windows");
        CheckProbeReader(clock, single, check, reject);
        if (PerformanceDirectoryMove.NativePlatformSupported) CheckReceiptPublication(check);

        ContactTimingReport Score(IEnumerable<TimingCase> data)
        {
            var items = data.ToArray();
            return ContactTiming.Score(clock, items.Select(c => c.Event).ToArray(), items.Select(c => c.Window).ToArray(),
                items.SelectMany(c => c.Samples).Reverse().ToArray());
        }
    }

    sealed record TimingCase(VisualContactEvent Event, LipContactWindow Window, LipContactSample[] Samples);

    static void CheckProbeReader(Clock clock, TimingCase single, Action<bool, string> check, Action<Action, string> reject)
    {
        const long scaleBase = 1_200_959_900_632_132;
        int[] firstOffsets = [0, 1, 2, 3, 5];
        int[] secondOffsets = [0, 1, 2, 3];
        var points = (from a in firstOffsets
            from b in secondOffsets
            select new { first = Point(0, Weights(a)), second = Point(1, Weights(b)) }).ToArray();
        var aliases = Enumerable.Range(0, points.Length).Select(index => Alias(single, index, "")).ToArray();
        var probes = aliases.Select((alias, i) => new { id = alias.Window.Probe, kind = "lip-contact", maximumGap = alias.Window.MaximumGap,
            points[i].first, points[i].second }).ToArray();
        var window = new { id = single.Window.Id, startTick = "0", endTick = "120", stepTicks = "40", probes = probes.Select(p => p.id) };
        var events = aliases.Select(alias => alias.Event).ToArray();
        var spec = JsonSerializer.SerializeToNode(new { probes, windows = new[] { window } })!.AsObject();
        var windows = PerformanceService.TimingWindows(spec, events);
        check(windows.Select(w => w.PhysicalPair).Distinct().Count() == 1,
            "the application reader canonicalizes twenty exactly proportional binary64 barycentric pairs");
        reject(() => ContactTiming.Score(clock, events, windows, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "twenty proportional endpoint aliases cannot turn one measured crossing into a technical pass");
        var retained = spec["probes"]!.AsArray();
        retained[0]!["first"] = JsonSerializer.SerializeToNode(Point(0, [.2, .4, .40000001]));
        windows = PerformanceService.TimingWindows(spec, events);
        check(windows[0].PhysicalPair != windows[1].PhysicalPair && windows.Skip(1).Select(w => w.PhysicalPair).Distinct().Count() == 1,
            "the Blender-accepted normalization boundary and genuinely distinct barycentric basis remain admissible");
        retained[0]!["first"] = JsonSerializer.SerializeToNode(Point(0, [.2, .4, .400000010000001]));
        reject(() => PerformanceService.TimingWindows(spec, events),
            "the timing reader rejects a barycentric total immediately outside the calibrated boundary");

        static double[] Weights(int offset) =>
            [Math.ScaleB(4 * (scaleBase + offset), -54), Math.ScaleB(5 * (scaleBase + offset), -54), Math.ScaleB(6 * (scaleBase + offset), -54)];
        static object Point(int node, double[] weights) => new { mesh = new { node }, vertices = new[] { 0, 1, 2 }, weights };
    }

    static TimingCase Alias(TimingCase original, int index, string pair)
    {
        var probe = "alias-" + index;
        var maximumGap = original.Window.MaximumGap + index / 100_000.0;
        var samples = original.Samples.Select(sample => sample with { Probe = probe, MaximumGap = maximumGap }).ToArray();
        return new(original.Event with { Id = probe, Probe = probe },
            original.Window with { Probe = probe, PhysicalPair = pair, MaximumGap = maximumGap }, samples);
    }

    static TimingCase Case(int index, long end, long step, long earliest, long latest, string transition, bool[] states)
    {
        var start = index * 1_000;
        var window = new LipContactWindow($"search-{index}", "seal", new string('a', 64), new(start), new(start + end), new(step), .01);
        var annotation = new VisualContactEvent($"event-{index}", window.Id, window.Probe, transition,
            new(start + earliest), new(start + latest));
        var samples = states.Select((contact, value) => new LipContactSample(window.Id, window.Probe,
            new(start + Math.Min(end, value * step)), contact ? .01 : .02, window.MaximumGap, contact)).ToArray();
        return new TimingCase(annotation, window, samples);
    }

    static void CheckReceiptPublication(Action<bool, string> check)
    {
        var parent = Path.GetFullPath(".bubo/test-temp");
        var root = Path.Combine(parent, "contact-timing-ownership-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var workspace = new Workspace(root);
            IPreparedCaptureCompletionStore store = new NativePerformanceDirectoryMover();
            var expected = Encoding.UTF8.GetBytes("{\"timing\":\"verified\"}\n");
            var foreign = Encoding.UTF8.GetBytes("{\"timing\":\"replaced\"}\n");
            Directory.CreateDirectory(workspace.ResolveWrite("changed"));
            var calls = 0;
            string? replacement = null;
            var rejected = false;
            try
            {
                _ = PerformanceService.PublishContactTiming(workspace, "changed", store, expected, () =>
                {
                    if (++calls != 2) return;
                    // Inject a competing file during the final pre-publication bake verification.
                    if (OperatingSystem.IsWindows())
                    {
                        replacement = Directory.EnumerateFiles(workspace.Resolve("changed"), ".completion-*.pending").Single();
                        File.Move(replacement, replacement + ".displaced");
                    }
                    else replacement = workspace.ResolveWrite("changed/completed.json");
                    using var file = new FileStream(replacement, FileMode.CreateNew, FileAccess.Write);
                    file.Write(foreign);
                }, default);
            }
            catch (IOException) { rejected = true; }
            check(rejected && calls == 2 && replacement is not null && File.ReadAllBytes(replacement).SequenceEqual(foreign)
                && (!OperatingSystem.IsWindows() || !File.Exists(workspace.Resolve("changed/completed.json"))),
                "timing publication preserves the foreign competing entry and does not expose an owned success marker");

            Directory.CreateDirectory(workspace.ResolveWrite("verified"));
            var identity = PerformanceService.PublishContactTiming(workspace, "verified", store, expected, static () => { }, default);
            check(identity.Path == "verified/completed.json" && identity.Sha256 == PerformanceJson.Hash(expected)
                && File.ReadAllBytes(workspace.Resolve(identity.Path)).SequenceEqual(expected),
                "timing publication returns only the exact held and reverified completion bytes");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == parent) Directory.Delete(root, recursive: true);
        }
    }
}
