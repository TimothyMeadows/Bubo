using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;

internal static class ExpressionResidualTests
{
    static Tick At(long value) => new(value);
    static TrackChannel Channel(string id, double neutral, params (long Tick, double? Value)[] keys) =>
        new(id, neutral, keys.Select(key => new TrackKey(At(key.Tick), key.Value)).ToArray());

    internal static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new Clock(24_000, At(2400));
        var reference = new FileIdentity("input.json", new string('a', 64));
        var rig = new Rig("bubo-face-rig/v1", new string('b', 64), [
            new("smile-left", "expression", new("shapeKeyWeight", "Face", "Smile.L"), .2, 0, 1),
            new("smile-right", "expression", new("shapeKeyWeight", "Face", "Smile.R"), .1, 0, 1),
            new("lip-seal", "articulation", new("shapeKeyWeight", "Face", "Seal"), 0, 0, 1),
            new("jaw", "articulation", new("boneRotation", "Rig", "Jaw", [1, 0, 0]), 0, -.5, .8)
        ]);
        var closure = Channel("lip-seal", 0, (0, 0), (500, 0), (501, 1), (502, 0), (1200, 0), (1400, null), (1600, 0), (2400, 0));
        var speech = new Track("bubo-face-track/v1", "speech", clock, [
            Channel("smile-left", .2, (0, .4), (1400, .4), (1600, 0), (1700, null), (2400, .4)), closure,
            Channel("jaw", 0, (0, 0), (1200, .3), (2400, 0))
        ]);
        var authored = new Track("bubo-face-track/v1", "authored", clock, [
            Channel("smile-left", .2, (0, .7), (2400, .7))
        ]);
        var capture = new Track("bubo-face-track/v1", "capture", clock, [
            Channel("smile-left", .2, (0, .2), (600, .6), (2400, .2)),
            Channel("smile-right", .1, (0, .1), (600, 1), (2400, .1)),
            Channel("lip-seal", 0, (0, 0), (600, 1), (2400, 0)),
            Channel("jaw", 0, (0, 0), (600, .75), (2400, 0))
        ]);
        TimeAnchor[] map = [new(At(0), At(0)), new(At(1200), At(600)), new(At(2400), At(2400))];
        var rule = new ExpressionResidualRule("smile-left", "lip-seal", "authored", .5, .75);
        var generated = new Recipe(Mixer.RecipeV2, "generated", reference, clock, new(60, 1), [new(reference), new(reference)],
            new(Mixer.ResidualSchema, [rule]));
        Recipe Configure(ExpressionResidualRule replacement) =>
            generated with { ExpressionResidual = new(Mixer.ResidualSchema, [replacement]) };
        LoadedSource[] generatedSources = [new(speech, null), new(authored, null)];
        static CurveKey[] Keys(Curves value, string name) => value.Channels.Single(channel => channel.Id == name).Keys;
        static bool AtValue(Curves value, string name, long tick, double expected) =>
            Keys(value, name).Any(key => key.Tick.Value == tick && Math.Abs(key.Value - expected) < 1e-12);
        static double Interpolated(Curves value, string name, long tick)
        {
            var keys = Keys(value, name);
            var next = Array.FindIndex(keys, key => key.Tick.Value >= tick);
            if (keys[next].Tick.Value == tick) return keys[next].Value;
            var (left, right) = (keys[next - 1], keys[next]);
            return left.Value + (right.Value - left.Value) * (tick - left.Tick.Value) / (right.Tick.Value - left.Tick.Value);
        }

        var result = Mixer.Compose(generated, rig, generatedSources);
        check(AtValue(result, "smile-left", 500, .55) && AtValue(result, "smile-left", 501, .4)
            && AtValue(result, "smile-left", 502, .55) && AtValue(result, "lip-seal", 501, 1),
            "v2 unsigned expression uses speech headroom and preserves a one-tick closure between output frames");
        check(AtValue(result, "smile-left", 1400, .4) && AtValue(result, "smile-left", 1600, .25)
            && AtValue(result, "smile-left", 1700, .4),
            "missing closure suppresses residual and explicit zero speech weight differs from a missing speech baseline");
        check(AtValue(result, "smile-left", 1201, .4) && AtValue(result, "smile-left", 1599, .002)
            && Math.Abs(Interpolated(result, "smile-left", 1300) - .4) < 1e-12
            && Math.Abs(Interpolated(result, "smile-left", 1500) - .2) < 1e-12,
            "unchanged closure weights still preserve availability boundaries and the interpolated missing-closure baseline");

        var ramp = Channel("lip-seal", 0, (0, 0), (400, 0), (404, 1), (408, 0), (2400, 0));
        var changed = speech with { Channels = [speech.Channels[0], ramp, speech.Channels[2]] };
        var crossing = Mixer.Compose(generated, rig, [new(changed, null), new(authored, null)]);
        check(AtValue(crossing, "smile-left", 403, .4) && AtValue(crossing, "smile-left", 405, .4),
            "closure threshold crossings become exact protected samples at both sides of a subframe seal");
        var fractional = Mixer.Compose(Configure(rule with { ClosureThreshold = .625 }), rig,
            [new(changed, null), new(authored, null)]);
        check(AtValue(fractional, "smile-left", 402, .43) && AtValue(fractional, "smile-left", 403, .4)
            && AtValue(fractional, "smile-left", 405, .4) && AtValue(fractional, "smile-left", 406, .43),
            "fractional threshold boundaries keep the last eligible and first protected master samples");

        var biasedSeal = Channel("lip-seal", .5, (0, 0), (400, 1), (2400, 1));
        var biasedSpeech = speech with { Channels = [speech.Channels[0], biasedSeal, speech.Channels[2]] };
        var gainedSeal = rig with { Channels = [rig.Channels[0], rig.Channels[1], rig.Channels[2] with { Gain = 2 }, rig.Channels[3]] };
        var mismatched = authored with { Channels = [Channel("smile-left", .2, (0, .7), (240, .7), (310, .7), (2400, .7))] };
        var calibrated = Mixer.Compose(Configure(rule with { ClosureThreshold = .5 }), gainedSeal,
            [new(biasedSpeech, null), new(mismatched, null)]);
        check(AtValue(calibrated, "lip-seal", 200, 0) && Interpolated(calibrated, "lip-seal", 300) == .5
            && AtValue(calibrated, "smile-left", 300, .4)
            && AtValue(calibrated, "smile-left", 240, .49) && AtValue(calibrated, "smile-left", 310, .4),
            "nonunit closure calibration emits clamp knots and masks mismatched-grid expression against the delivered seal");

        var seal = gainedSeal.Channels[2];
        var twinRig = rig with { Channels = [rig.Channels[0], seal,
            seal with { Id = "other-seal", Target = seal.Target with { Name = "OtherSeal" } }] };
        var pulse = Channel("lip-seal", 0, (0, 0), (400, 1), (800, 0), (2400, 0));
        var twins = speech with { Channels = [pulse, pulse with { Id = "other-seal" }] };
        LoadedSource[] twinSources = [new(twins, null), new(authored, null)];
        var firstMask = Mixer.Compose(generated, twinRig, twinSources);
        var secondMask = Mixer.Compose(Configure(rule with { ClosureChannel = "other-seal" }), twinRig, twinSources);
        var noMask = Mixer.Compose(generated with { SchemaVersion = Mixer.RecipeV1, ExpressionResidual = null }, twinRig, twinSources);
        check(new[] { firstMask, secondMask, noMask }.All(curves =>
            Keys(curves, "lip-seal").SequenceEqual(Keys(noMask, "lip-seal"))
            && Keys(curves, "other-seal").SequenceEqual(Keys(noMask, "lip-seal")))
            && AtValue(noMask, "lip-seal", 200, 1) && AtValue(noMask, "lip-seal", 600, 1)
            && AtValue(firstMask, "smile-left", 150, .2) && AtValue(secondMask, "smile-left", 650, .2),
            "swapping or removing an expression mask preserves both calibrated articulation curves key for key");

        var inverted = rig with { Channels = [rig.Channels[3] with { Gain = -1, Maximum = .5 }] };
        var signed = capture with { Clock = new(30_000, At(3000)),
            Channels = [Channel("jaw", 0, (0, -1), (400, 1), (3000, 1))] };
        var captured = new Recipe(Mixer.RecipeV1, "captured", reference, clock, new(60, 1), [new(reference)]);
        TimeAnchor[] signedMap = [new(At(0), At(0)), new(At(180), At(90)), new(At(390), At(450)), new(At(2400), At(3000))];
        var signedResult = Mixer.Compose(captured, inverted, [new(signed, signedMap)]);
        check(Enumerable.Range(0, 401).All(tick =>
        {
            var input = tick <= 180 ? tick / 2d : 90 + (tick - 180) * 360d / 210;
            var expected = Math.Clamp(1 - input / 200, -.5, .5);
            return Math.Abs(Interpolated(signedResult, "jaw", tick) - expected) < 1e-12;
        }), "negative gain preserves both signed fractional limits across retime segments on different clocks");
        var preroll = signed with { Channels = [Channel("jaw", 0, (-100, -1), (400, 1), (3000, 1))] };
        var clipped = Mixer.Compose(captured, inverted, [new(preroll, null)]);
        var muted = Mixer.Compose(captured, inverted with { Channels = [inverted.Channels[0] with { Gain = 0 }] }, [new(preroll, null)]);
        check(AtValue(clipped, "jaw", 20, .5) && AtValue(clipped, "jaw", 220, -.5)
            && Keys(muted, "jaw").All(key => key.Value == 0),
            "signed preroll preserves in-range clamps after clock conversion and zero gain stays at rest");
        var rounded = signed with { Channels = [Channel("jaw", 0, (0, -1), (127, 0), (252, 1), (3000, 1))] };
        var projected = Mixer.Compose(captured, inverted, [new(rounded, null)]);
        check(Enumerable.Range(0, 401).All(tick =>
        {
            var input = tick == 102 ? 127 : tick * 1.25;
            var expected = Math.Clamp(input < 127 ? 1 - input / 127 : (127 - input) / 125, -.5, .5);
            return Math.Abs(Interpolated(projected, "jaw", tick) - expected) < 1e-12;
        }), "a rounded event between clamps keeps its exact value without shifting either neighboring slope");
        var neutralSeal = rig with { Channels = [rig.Channels[0], rig.Channels[1], rig.Channels[2] with { Neutral = .5 }, rig.Channels[3]] };
        var neutralMask = Mixer.Compose(generated, neutralSeal, [new(biasedSpeech, null), new(authored, null)]);
        check(AtValue(neutralMask, "smile-left", 200, .55) && AtValue(neutralMask, "smile-left", 300, .4)
            && Math.Abs(Interpolated(neutralMask, "smile-left", 100) - .55) < 1e-12
            && Math.Abs(Interpolated(neutralMask, "smile-left", 250) - .475) < 1e-12,
            "the calibrated nonzero closure neutral protects the onset of residual suppression");

        var targetGain = rig with { Channels = [rig.Channels[0] with { Neutral = .5, Gain = 2 }, .. rig.Channels[1..]] };
        var speechRamp = Channel("smile-left", .5, (0, 0), (400, 1), (2400, 1));
        var closedSpeech = speech with { Channels = [speechRamp, Channel("lip-seal", 0, (0, 1), (2400, 1)), speech.Channels[2]] };
        var suppressed = Mixer.Compose(generated, targetGain, [new(closedSpeech, null), new(authored, null)]);
        check(AtValue(suppressed, "smile-left", 100, 0) && AtValue(suppressed, "smile-left", 300, 1)
            && Math.Abs(Interpolated(suppressed, "smile-left", 50)) < 1e-12
            && Math.Abs(Interpolated(suppressed, "smile-left", 350) - 1) < 1e-12,
            "fully closed lips preserve the speech-only weight baseline through both calibration clamps");

        var openSpeech = speech with { Channels = [Channel("smile-left", .2, (0, .4), (2400, .4)),
            Channel("lip-seal", 0, (0, 0), (2400, 0)), speech.Channels[2]] };
        var authoredRamp = authored with { Channels = [Channel("smile-left", .5, (0, 0), (400, 1), (2400, 1))] };
        var authoredMask = Mixer.Compose(generated, rig, [new(openSpeech, null), new(authoredRamp, null)]);
        check(AtValue(authoredMask, "smile-left", 200, .4)
            && Math.Abs(Interpolated(authoredMask, "smile-left", 100) - .4) < 1e-12
            && Math.Abs(Interpolated(authoredMask, "smile-left", 300) - .475) < 1e-12,
            "authored expression crossing retains its interpolated dead zone when closure is measured open");

        var jointRamp = speech with { Channels = [Channel("smile-left", 0, (0, 0), (400, 1), (2400, 1)),
            Channel("lip-seal", 0, (0, 0), (400, 1), (2400, 1)), speech.Channels[2]] };
        var independent = authored with { Channels = [Channel("smile-left", 0, (0, 1), (2400, 1)),
            Channel("smile-right", .1, (0, .1), (333, .8), (2400, .1))] };
        var zeroSmile = rig with { Channels = [rig.Channels[0] with { Neutral = 0 }, .. rig.Channels[1..]] };
        var curved = Mixer.Compose(Configure(rule with { ClosureThreshold = 1 }), zeroSmile, [new(jointRamp, null), new(independent, null)]);
        check(AtValue(curved, "smile-left", 200, .625) && AtValue(curved, "smile-right", 333, .8)
            && Enumerable.Range(0, 401).All(tick =>
            {
                var progress = tick / 400d;
                var expected = progress + .5 * Math.Pow(1 - progress, 2);
                return Math.Abs(Interpolated(curved, "smile-left", tick) - expected) <= .00025;
            }), "interacting speech headroom and closure preserve the bounded residual at rendered and unrelated morph samples");

        var hybrid = Configure(rule with { ExpressionSource = "capture" }) with { Mode = "hybrid" };
        var dubbed = Mixer.Compose(hybrid, rig, [new(speech, null), new(capture, map)]);
        var retimedGain = rig with { Channels = [rig.Channels[0] with { Gain = 2 }, .. rig.Channels[1..]] };
        var retimedSpeech = openSpeech with { Channels = [Channel("smile-left", .2, (0, .3), (2400, .3)),
            openSpeech.Channels[1], openSpeech.Channels[2]] };
        var captureRamp = capture with { Channels = [Channel("smile-left", .25, (0, 0), (200, 1), (2400, 1))] };
        TimeAnchor[] clampMap = [new(At(0), At(0)), new(At(180), At(90)), new(At(290), At(200)), new(At(2400), At(2400))];
        var retimedMask = Mixer.Compose(hybrid, retimedGain, [new(retimedSpeech, null), new(captureRamp, clampMap)]);
        check(AtValue(retimedMask, "smile-left", 100, .4) && AtValue(retimedMask, "smile-left", 240, .7)
            && Math.Abs(Interpolated(retimedMask, "smile-left", 50) - .4) < 1e-12
            && Math.Abs(Interpolated(retimedMask, "smile-left", 190) - .55) < 1e-12
            && Math.Abs(Interpolated(retimedMask, "smile-left", 350) - .7) < 1e-12,
            "retimed capture places expression onset and saturation on separate destination segments");

        var shortClock = new Clock(24_000, At(400));
        var shortSpeech = speech with { Clock = shortClock, Channels = [Channel("lip-seal", 0,
            (0, .5), (50, .5), (150, .491), (400, .491))] };
        var fractionalCapture = capture with { Clock = new(24_000, At(500)), Channels = [Channel("smile-left", 0,
            (0, .2), (62, .2), (187, .8), (500, .8))] };
        var fractionalRecipe = Configure(rule with { ExpressionSource = "capture", MaximumResidual = 1, ClosureThreshold = 1 })
            with { Mode = "hybrid", Clock = shortClock };
        var fractionalRetime = Mixer.Compose(fractionalRecipe, zeroSmile,
            [new(shortSpeech, null), new(fractionalCapture, [new(At(0), At(0)), new(At(400), At(500))])]);
        static double FractionalExpectation(int tick)
        {
            var input = tick switch { 50 => 62, 150 => 187, _ => tick * 1.25 };
            var shape = .2 + .6 * Math.Clamp((input - 62) / 125, 0, 1);
            var seal = .5 - .009 * Math.Clamp((tick - 50) / 100d, 0, 1);
            return shape * (1 - seal);
        }
        check(AtValue(fractionalRetime, "smile-left", 51, .104218756)
            && Enumerable.Range(0, 401).All(tick => Math.Abs(Interpolated(fractionalRetime, "smile-left", tick)
                - FractionalExpectation(tick)) <= .00025),
            "fractionally retimed source overrides preserve every rendered sample around both neighboring intervals");

        const double tooClose = .5000000000000003;
        var nearNeutralRig = zeroSmile with { Channels = [zeroSmile.Channels[0], zeroSmile.Channels[1],
            zeroSmile.Channels[2] with { Neutral = .5 }, zeroSmile.Channels[3]] };
        var redundantExpression = authored with { Clock = shortClock, Channels = [Channel("smile-left", 0, (0, 1), (251, 1), (400, 1))] };
        var steadyExpression = redundantExpression with { Channels = [Channel("smile-left", 0, (0, 1), (400, 1))] };
        Track CalibratedClosure(double peak, double neutral = .5) => shortSpeech with
            { Channels = [Channel("lip-seal", neutral, (0, neutral), (300, peak), (400, peak))] };
        Recipe CalibratedRecipe(double threshold) => Configure(rule with { MaximumResidual = 1, ClosureThreshold = threshold })
            with { Clock = shortClock };
        foreach (var expression in new[] { steadyExpression, redundantExpression })
        {
            var narrowCalibrationRejected = false;
            try { Mixer.Compose(CalibratedRecipe(tooClose), nearNeutralRig, [new(CalibratedClosure(tooClose), null), new(expression, null)]); }
            catch (InvalidOperationException error) when (error.Message.Contains("at least 0.001 above calibrated neutral"))
            { narrowCalibrationRejected = true; }
            check(narrowCalibrationRejected, "equivalent expression tracks reject the same sub-precision closure calibration");
        }
        const double calibratedThreshold = .501;
        var sampledSteady = Mixer.Compose(CalibratedRecipe(calibratedThreshold), nearNeutralRig,
            [new(CalibratedClosure(calibratedThreshold), null), new(steadyExpression, null)]);
        var sampledRedundant = Mixer.Compose(CalibratedRecipe(calibratedThreshold), nearNeutralRig,
            [new(CalibratedClosure(calibratedThreshold), null), new(redundantExpression, null)]);
        check(Enumerable.Range(0, 401).All(tick =>
        {
            var expected = 1 - Math.Min(tick / 300d, 1);
            return Math.Abs(Interpolated(sampledSteady, "smile-left", tick) - expected) <= .00025
                && Math.Abs(Interpolated(sampledRedundant, "smile-left", tick) - expected) <= .00025;
        }), "equivalent expression tracks near the usable closure boundary preserve every master sample");
        foreach (var (roundingNeutral, inclusiveLimit) in new[] { (.01, .011), (.029, .030), (.999, 1),
            (1.0842034648544941e-13, .0010000000001084205) })
        {
            var roundingRig = nearNeutralRig with { Channels = [nearNeutralRig.Channels[0], nearNeutralRig.Channels[1],
                nearNeutralRig.Channels[2] with { Neutral = roundingNeutral }, nearNeutralRig.Channels[3]] };
            foreach (var expression in new[] { steadyExpression, redundantExpression })
            {
                var calibratedSpeech = CalibratedClosure(inclusiveLimit, roundingNeutral);
                var admitted = Mixer.Compose(CalibratedRecipe(inclusiveLimit), roundingRig, [new(calibratedSpeech, null), new(expression, null)]);
                check(Enumerable.Range(0, 401).All(tick => Math.Abs(Interpolated(admitted, "smile-left", tick)
                    - (1 - Math.Min(tick / 300d, 1))) <= .00025), "both equivalent inputs admit the decimal inclusive closure span");
                reject(() => Mixer.Compose(CalibratedRecipe(Math.BitDecrement(inclusiveLimit)), roundingRig,
                    [new(calibratedSpeech, null), new(expression, null)]), "the nearest representable threshold below the inclusive span is rejected");
            }
        }
        const double almostSealed = .9990000000000001;
        var invalidUpperRig = nearNeutralRig with { Channels = [nearNeutralRig.Channels[0], nearNeutralRig.Channels[1],
            nearNeutralRig.Channels[2] with { Neutral = almostSealed }, nearNeutralRig.Channels[3]] };
        reject(() => Mixer.Compose(CalibratedRecipe(1), invalidUpperRig,
            [new(CalibratedClosure(1, almostSealed), null), new(steadyExpression, null)]),
            "a decimal span below .001 cannot pass by rounding the minimum closure threshold to 1");
        var prior = Mixer.Compose(hybrid with { SchemaVersion = Mixer.RecipeV1, ExpressionResidual = null }, rig,
            [new(speech, null), new(capture, map)]);
        check(Keys(dubbed, "jaw").SequenceEqual(Keys(prior, "jaw")) && AtValue(dubbed, "jaw", 1200, .3)
            && AtValue(dubbed, "lip-seal", 1200, 0) && AtValue(dubbed, "smile-left", 1200, .52)
            && AtValue(dubbed, "smile-right", 1200, .1) && AtValue(prior, "smile-right", 1200, 1),
            "hybrid v2 retains only the declared retimed residual, with no old audible-range jaw, seal or unselected smile");

        var saturated = speech with { Channels = [Channel("smile-left", .2, (0, 1), (2400, 1)), closure, speech.Channels[2]] };
        var limited = Mixer.Compose(generated, rig, [new(saturated, null), new(authored, null)]);
        check(AtValue(limited, "smile-left", 400, 1)
            && Keys(limited, "smile-left").All(key => key.Value is >= 0 and <= 1), "expression cannot exceed a saturated speech target");
        reject(() => Mixer.Compose(Configure(rule with { Channel = "jaw" }), rig, generatedSources),
            "expression residual cannot write an articulating jaw bone");
        reject(() => Mixer.Compose(Configure(rule with { ClosureChannel = "smile-right" }), rig, generatedSources),
            "a different expression shape is ineligible as the speech closure");
        reject(() => Mixer.Compose(Configure(rule with { ExpressionSource = "capture" }), rig, generatedSources),
            "generated residual rejects a captured expression source");
        reject(() => Mixer.Compose(Configure(rule with { MaximumResidual = double.NaN }), rig, generatedSources),
            "residual upper limits must be finite and normalized");
        reject(() => Mixer.Compose(generated, rig, [new(speech with { Channels = [speech.Channels[0], speech.Channels[2]] }, null),
            new(authored, null)]), "a separate closure signal must actually belong to the replacement speech");
        reject(() => Mixer.Compose(generated, rig, [new(speech with { Clock = new Clock(48_000, At(4800)) }, null), new(authored, null)]),
            "v2 residual speech must use the exact master rate even when another rate matches the duration");
        reject(() => Mixer.Compose(generated, rig, [new(speech, null),
            new(authored with { Channels = [Channel("smile-left", 0, (0, -.2))] }, null)]),
            "v2 residual use rejects a signed selected source");

        var longClock = new Clock(24_000, At(60_000 * 128));
        var denseClosure = new TrackChannel("lip-seal", 0, Enumerable.Range(0, 60_001)
            .Select(index => new TrackKey(At(index * 128), index % 2)).ToArray());
        var rules = Enumerable.Range(0, Mixer.MaximumResidualRules).Select(index => new ExpressionResidualRule(
            $"expression-{index}", "lip-seal", "authored", .5, (4 * index + 1.5) / 128)).ToArray();
        var boundedRig = rig with { Channels = [rig.Channels[2], .. rules.Select(option => new RigChannel(option.Channel,
            "expression", new("shapeKeyWeight", "Face", option.Channel), 0, 0, 1))] };
        var manyClosures = speech with { Clock = longClock, Channels = [denseClosure] };
        var manyExpressions = authored with { Clock = longClock, Channels = [.. rules.Select(option =>
            Channel(option.Channel, 0, (0, 1), (longClock.Length.Value, 1)))] };
        var bounded = generated with { Clock = longClock, FrameRate = new(1, 1), ExpressionResidual = new(Mixer.ResidualSchema, rules) };
        var stoppedAtCrossingBudget = false;
        try { Mixer.Compose(bounded, boundedRig, [new(manyClosures, null), new(manyExpressions, null)]); }
        catch (InvalidOperationException error) when (error.Message.Contains("calibrated curve exceeds the output key budget"))
        { stoppedAtCrossingBudget = true; }
        check(stoppedAtCrossingBudget,
            "oversized combined closure crossings exhaust the global key budget before materializing an expanded result");

        var versionOne = generated with { SchemaVersion = Mixer.RecipeV1, ExpressionResidual = null };
        var hybridOne = versionOne with { Mode = "hybrid" };
        var unrelated = speech with { Channels = [speech.Channels[0]] };
        reject(() => Mixer.Compose(versionOne, rig, [new(unrelated, null), new(authored, null)]),
            "v1 generated speech cannot be entirely discarded while the authored expression animates");
        reject(() => Mixer.Compose(hybridOne, rig, [new(unrelated, null), new(capture, map)]),
            "v1 hybrid capture articulation cannot substitute for an unrelated replacement speech track");
        var missing = speech with { Channels = [Channel("jaw", 0, (-100, .3), (0, null), (2400, .3))] };
        reject(() => Mixer.Compose(hybridOne, rig, [new(missing, null), new(capture, map)]),
            "preroll and terminal speech samples alone cannot own a missing playable articulation interval");
        var silent = speech with { Channels = [Channel("jaw", 0, (0, 0), (2400, 0))] };
        var quietGenerated = Mixer.Compose(versionOne, rig, [new(silent, null), new(authored, null)]);
        var quietHybrid = Mixer.Compose(hybridOne, rig, [new(silent, null), new(capture, map)]);
        check(Keys(quietGenerated, "jaw").All(key => key.Value == 0) && Keys(quietHybrid, "jaw").All(key => key.Value == 0)
            && AtValue(quietHybrid, "smile-right", 1200, 1),
            "explicit silence owns v1 generated and hybrid articulation while eligible captured expression survives");
        var v1 = JsonNode.Parse(PerformanceJson.Encode(versionOne))!.AsObject();
        var v2 = JsonNode.Parse(PerformanceJson.Encode(generated))!.AsObject();
        check(!v1.ContainsKey("expressionResidual") && Decode(v1).SchemaVersion == Mixer.RecipeV1
            && Decode(v2).ExpressionResidual?.Rules[0] == rule, "v1 wire fields are unchanged and v2 opts into its ordered profile");
        v1["expressionResidual"] = null;
        reject(() => Decode(v1), "v1 explicitly null expression residual is an unsupported old-contract property");
        v1["expressionResidual"] = v2["expressionResidual"]!.DeepClone();
        reject(() => Decode(v1), "v1 rejects v2 residual fields before authoring");
        v2.Remove("expressionResidual");
        reject(() => Decode(v2), "v2 cannot silently fall back to the v1 mixer");
    }

    static Recipe Decode(JsonObject value) => PerformanceJson.Decode<Recipe>(
        PerformanceJson.Encode(value), PerformanceRequests.ValidateRecipeShape);
}
