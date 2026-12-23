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
        CheckLipToothContact(clock, single, check, reject);
        if (PerformanceDirectoryMove.NativePlatformSupported) CheckReceiptPublication(check);

        ContactTimingReport Score(IEnumerable<TimingCase> data)
        {
            var items = data.ToArray();
            return ContactTiming.Score(clock, items.Select(c => c.Event).ToArray(), items.Select(c => c.Window).ToArray(),
                items.SelectMany(c => c.Samples).Reverse().ToArray());
        }
    }

    sealed record TimingCase(VisualContactEvent Event, LipContactWindow Window, LipContactSample[] Samples);

    static void CheckLipToothContact(Clock clock, TimingCase lipContact, Action<bool, string> check, Action<Action, string> reject)
    {
        const double minimum = -.0002;
        const double maximum = .001;
        const string probeId = "lower-lip-to-upper-teeth";
        const string windowId = "labiodental-search";
        var probe = JsonSerializer.SerializeToNode(new
        {
            id = probeId,
            kind = ContactTiming.LipToothContactKind,
            first = new { mesh = new { node = 2, name = "LowerLip" }, triangle = 0, vertices = new[] { 0, 1, 2 }, weights = new[] { .25, .25, .5 } },
            teeth = new { node = 3, name = "UpperTeeth" },
            minimumClearance = minimum,
            maximumGap = maximum
        })!.AsObject();
        var spec = new JsonObject
        {
            ["probes"] = new JsonArray(probe),
            ["windows"] = JsonSerializer.SerializeToNode(new[]
                { new { id = windowId, startTick = "0", endTick = "125", stepTicks = "40", probes = new[] { probeId } } })
        };
        var onset = new VisualContactEvent("labiodental-onset", windowId, probeId, "close", new(0), new(40));
        var release = new VisualContactEvent("labiodental-release", windowId, probeId, "open", new(80), new(120));
        var schedule = PerformanceService.LipToothSchedule(spec, clock.Length);
        check(schedule.Keys.Select(key => key.Tick.Value).SequenceEqual(new long[] { 0, 40, 80, 120, 125 }),
            "signed lip-tooth contact QA retains the exact sample schedule including its fractional final interval");
        var oversizedStep = spec.DeepClone().AsObject();
        oversizedStep["windows"]![0]!["stepTicks"] = (clock.Length.Value + 1).ToString();
        reject(() => PerformanceService.LipToothSchedule(oversizedStep, clock.Length),
            "signed lip-tooth contact QA rejects a sampling step beyond the master clock");
        var observations = new JsonArray(Sample(0, .006), Sample(40, minimum), Sample(80, maximum), Sample(120, .004), Sample(125, .006));
        PerformanceService.CheckLipToothObservations(observations, schedule);
        var windows = PerformanceService.TimingWindows(spec, [onset, release]);
        var samples = PerformanceService.TimingSamples(observations, windows, clock, 5);
        var split = spec.DeepClone().AsObject();
        var second = probe.DeepClone();
        second["id"] = "second-tooth";
        second["teeth"]!["node"] = 4;
        split["probes"]!.AsArray().Add(second);
        split["windows"]![0]!["probes"]!.AsArray().Add("second-tooth");
        var events = new[] { onset, onset with { Id = "second-onset", Probe = "second-tooth" } };
        var lip = new string('a', 64);
        var tooth = new string('b', 64);
        var endpoints = new JsonObject();
        foreach (var expected in events)
            endpoints[expected.Probe] = new JsonObject { ["first"] = lip, ["second"] = tooth };
        var repeats = samples.Concat(samples.Select(sample => sample with { Probe = "second-tooth" })).ToArray();
        LipContactWindow[] Measured(bool surface) => PerformanceService.TimingWindows(split, events, sampledPoints: endpoints, sampledTeeth: surface);
        reject(() => ContactTiming.Score(clock, events, Measured(true), repeats),
            "coincident signed tooth surfaces at distinct nodes cannot count one closure twice");
        endpoints["second-tooth"]!["second"] = new string('c', 64);
        check(ContactTiming.Score(clock, events, Measured(true), repeats).MatchedEvents == 2,
            "signed surfaces with different nearest world locations retain separate transitions");
        foreach (var expected in events) endpoints[expected.Probe]!.AsObject().Remove("second");
        reject(() => ContactTiming.Score(clock, events, Measured(false), repeats),
            "a historical signed measurement cannot distinguish overlapping surfaces from their node labels");
        var mixed = ContactTiming.Score(clock, [lipContact.Event, onset, release], [lipContact.Window, .. windows],
            [.. lipContact.Samples, .. samples]);
        check(mixed.MatchedEvents == 3 && mixed.Events[1].Bracket == new MeasuredContactTransition(new(0), new(40))
            && mixed.Events[2].Bracket == new MeasuredContactTransition(new(80), new(120)),
            "bilabial and labiodental timing score distinct onset and release brackets with inclusive signed contact thresholds");
        var penetrating = observations.DeepClone().AsArray();
        penetrating[2] = Sample(80, -.001);
        PerformanceService.CheckLipToothObservations(penetrating, schedule);
        check(penetrating[2]?["passed"]?.GetValue<bool>() == false,
            "negative clearance outside the calibrated band is retained as a failed geometry measurement");
        reject(() => ContactTiming.Score(clock, [release], windows, PerformanceService.TimingSamples(penetrating, windows, clock, 5)),
            "penetration from the contact band cannot count as an opening transition even with an otherwise valid observation");
        penetrating[2]!["passed"] = true;
        reject(() => PerformanceService.CheckLipToothObservations(penetrating, schedule), "penetration cannot be rewritten as contact");
        var missing = observations.DeepClone().AsArray();
        missing.RemoveAt(4);
        reject(() => PerformanceService.CheckLipToothObservations(missing, schedule), "a missing terminal signed observation fails QA coverage");
        var forged = observations.DeepClone().AsArray();
        forged[2]!["minimum"] = -.01;
        reject(() => PerformanceService.CheckLipToothObservations(forged, schedule), "QA refuses an altered signed tolerance");
        reject(() => ContactTiming.Score(clock, [onset], windows, PerformanceService.TimingSamples(forged, windows, clock, 5)),
            "timing refuses an altered signed tolerance");
        forged[2] = Sample(80, maximum);
        forged[2]!["maximum"] = .01;
        reject(() => ContactTiming.Score(clock, [onset], windows, PerformanceService.TimingSamples(forged, windows, clock, 5)),
            "timing refuses an altered maximum lip-tooth gap");
        forged[2] = Sample(80, maximum);
        forged[2]!["kind"] = ContactTiming.LipContactKind;
        reject(() => PerformanceService.TimingSamples(forged, windows, clock, 5), "timing refuses a lip-to-lip observation substituted for a lip-tooth observation");

        var alias = probe.DeepClone().AsObject();
        alias["id"] = "same-contact";
        alias["maximumGap"] = .002;
        alias["first"]!["weights"] = new JsonArray(.5, .25, .25);
        alias["first"]!["vertices"] = new JsonArray(2, 1, 0);
        spec["probes"]!.AsArray().Add(alias);
        spec["windows"]![0]!["probes"]!.AsArray().Add("same-contact");
        var aliasOnset = onset with { Id = "aliased-onset", Probe = "same-contact" };
        windows = PerformanceService.TimingWindows(spec, [onset, aliasOnset]);
        check(windows[0].PhysicalPair == windows[1].PhysicalPair,
            "canonical lip point and tooth node identify signed contact independently of vertex order, tolerance and probe name");
        var aliasSamples = samples.Select(sample => sample with { Probe = "same-contact", MaximumGap = .002 }).ToArray();
        reject(() => ContactTiming.Score(clock, [onset, aliasOnset], windows, [.. samples, .. aliasSamples]),
            "two aliases of the same point-to-tooth transition cannot inflate timing evidence");
        alias["teeth"]!["node"] = 2;
        reject(() => PerformanceService.TimingWindows(spec, [onset, aliasOnset]), "a lip-tooth probe cannot measure its own mesh");
        check(PerformanceService.Capabilities()["contactProbeKinds"]!.AsArray().Select(item => item!.GetValue<string>())
            .SequenceEqual([ContactTiming.LipContactKind, "deformation", "tooth-clearance", ContactTiming.LipToothContactKind]),
            "performance capability discovery advertises the legacy probe kinds and signed lip-tooth contact");

        static JsonObject Sample(long tick, double value)
        {
            var error = Math.Max(0, Math.Max(minimum - value, value - maximum));
            return new() { ["window"] = windowId, ["probe"] = probeId, ["kind"] = ContactTiming.LipToothContactKind,
                ["tick"] = tick.ToString(), ["value"] = value, ["minimum"] = minimum, ["maximum"] = maximum,
                ["error"] = error, ["passed"] = error == 0 };
        }
    }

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
        retained[0]!["first"] = JsonSerializer.SerializeToNode(Point(0, Weights(0)));
        retained[0]!["second"] = JsonSerializer.SerializeToNode(Point(0, Weights(1)));
        reject(() => PerformanceService.TimingWindows(spec, events),
            "the timing reader rejects two endpoints that resolve to the same calibrated point");
        retained[0]!["first"] = JsonSerializer.SerializeToNode(Point(0, [.5, .5, 0]));
        retained[0]!["second"] = JsonSerializer.SerializeToNode(Point(0, [.5 + Math.ScaleB(1, -30), .5 - Math.ScaleB(1, -30), 0]));
        reject(() => PerformanceService.TimingWindows(spec, events),
            "the timing reader rejects distinct declared weights that round to the same Blender point");
        for (var index = 0; index < retained.Count; index++)
        {
            var perturbation = Math.ScaleB(index, -35);
            retained[index]!["first"] = JsonSerializer.SerializeToNode(Point(0, [.5 + perturbation, .5 - perturbation, 0]));
            retained[index]!["second"] = JsonSerializer.SerializeToNode(Point(1, [.5, .5, 0]));
        }
        windows = PerformanceService.TimingWindows(spec, events);
        check(windows.Select(item => item.PhysicalPair).Distinct().Count() == 20
            && windows.Select(item => item.EvaluatedPair).Distinct().Count() == 1,
            "distinct authored boundaries can round to one Blender contact identity");
        reject(() => ContactTiming.Score(clock, events, windows, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "twenty Blender-equivalent probes cannot turn one measured crossing into a passing timing report");
        for (var index = 0; index < retained.Count; index++)
        {
            retained[index]!["first"] = JsonSerializer.SerializeToNode(Point(0, [1, 0, 0]));
            retained[index]!["first"]!["vertices"] = new JsonArray(index * 3, index * 3 + 1, index * 3 + 2);
        }
        windows = PerformanceService.TimingWindows(spec, events, (node, row) => node == 0 ? row % 3 : row);
        check(windows.Select(item => item.PhysicalPair).Distinct().Count() == 1,
            "all primitive copies of one editable lip point retain one physical identity");
        reject(() => ContactTiming.Score(clock, events, windows, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "twenty split-vertex aliases cannot turn one physical crossing into a passing timing report");

        windows = PerformanceService.TimingWindows(spec, events);
        reject(() => ContactTiming.Score(clock, events, windows, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "overlapping historical bone-only windows cannot claim distinct imported points without proof");
        var isolated = ContactTiming.Score(clock, [events[0]], [windows[0]], aliases[0].Samples);
        check(isolated.MatchedEvents == 1, "a historical search with a single physical transition remains usable");

        var motionPoints = new JsonObject();
        foreach (var (probe, index) in probes.Select((probe, index) => (probe, index)))
        {
            var first = new string('a', 64);
            var second = new string('b', 64);
            motionPoints[probe.id] = new JsonObject { ["first"] = index % 2 == 0 ? first : second, ["second"] = index % 2 == 0 ? second : first };
        }
        foreach (var rowMap in new Func<int, int, int>?[] { null, (_, row) => row })
        {
            windows = PerformanceService.TimingWindows(spec, events, rowMap, motionPoints);
            check(windows.Select(item => item.MotionPair).Distinct().Count() == 1
                && windows.Select(item => item.PhysicalPair).Distinct().Count() == 20,
                "unchanged imported motion collapses twenty distinct row pairs with either bone-only or editable geometry");
            reject(() => ContactTiming.Score(clock, events, windows, aliases.SelectMany(alias => alias.Samples).ToArray()),
                "the same imported motion cannot earn twenty overlapping timing matches");
        }
        var distinctStatic = new JsonObject();
        foreach (var (probe, index) in probes.Select((probe, index) => (probe, index)))
            distinctStatic[probe.id] = new JsonObject { ["first"] = index.ToString("x64"), ["second"] = new string('f', 64) };
        var commonSamples = PerformanceService.TimingWindows(spec, events, motionPoints: distinctStatic, sampledPoints: motionPoints);
        check(commonSamples.Select(item => item.MotionPair).Distinct().Count() == 20
            && commonSamples.Select(item => item.SampledPair).Distinct().Count() == 1,
            "dormant shape differences never split one sampled trajectory into separate closure pairs");
        reject(() => ContactTiming.Score(clock, events, commonSamples, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "twenty dormant-shape seam copies cannot satisfy p95 score cardinality");
        var distinctSamples = PerformanceService.TimingWindows(spec, events, motionPoints: distinctStatic, sampledPoints: distinctStatic);
        check(ContactTiming.Score(clock, events, distinctSamples, aliases.SelectMany(alias => alias.Samples).ToArray()).Passed,
            "twenty genuinely distinct sampled pairs with measured transitions can still satisfy p95");
        for (var index = 0; index < retained.Count; index++)
            retained[index]!["first"]!["mesh"]!["node"] = index + 2;
        var crossNodeHistorical = PerformanceService.TimingWindows(spec, events, motionPoints: distinctStatic,
            sampledPoints: distinctStatic, worldSamples: false);
        reject(() => ContactTiming.Score(clock, events, crossNodeHistorical, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "historical node-tagged traces cannot establish distinct world motion on overlapping searches");
        var historicalStatic = PerformanceService.TimingWindows(spec, events, motionPoints: distinctStatic);
        reject(() => ContactTiming.Score(clock, events, historicalStatic, aliases.SelectMany(alias => alias.Samples).ToArray()),
            "historical imported identities alone cannot distinguish dormant shapes on overlapping searches");

        motionPoints.Remove(probes[0].id);
        reject(() => PerformanceService.TimingWindows(spec, events, null, motionPoints), "missing imported endpoint evidence is rejected");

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
