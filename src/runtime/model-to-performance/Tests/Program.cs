using System.Text.Json;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

if (args is ["gpu-guardian", "run", ..])
    return await GnmDispatchFixtures.ServeClosureGuardian(args[2..]);
if (Audio2FaceOfflineGuardianFixture.IsWorker)
    return Audio2FaceOfflineGuardianFixture.Worker(args);
if (args is ["--gnm-process-fixture", var processMarker])
    return await GnmOwnedProcessFixture.Worker(processMarker);
if (args is ["--gnm-closed-tool-fixture", var closedToolMarker])
{
    File.WriteAllText(closedToolMarker, "launched");
    return 0;
}
if (args is ["-I", "-B", "-S", _, "3.12.1", _, _, _, var gnmRequest, var gnmTrack, var gnmEvidence, var gnmRequestSha]
    && Path.GetFileName(gnmRequest) == "worker-request.json" && Path.GetFileName(gnmTrack) == "worker-track.json"
    && Path.GetFileName(gnmEvidence) == "worker-evidence.json"
    && (Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(gnmRequest))) == "production-owner"
        || gnmRequest.Replace('\\', '/').Contains("/tasks/" + GnmDispatchFixtures.ReservedClosureTask + "/performance-inference/gnm/attempts/", StringComparison.Ordinal))
    && Workspace.Hash(gnmRequest) == gnmRequestSha)
{
    File.WriteAllText(gnmTrack, "{\"fixture\":\"native owned\"}");
    File.WriteAllText(gnmEvidence, "{}");
    return 0;
}
if (args is ["--capture-process-fixture", var captureScenario])
    return await PreparedCaptureProcessFixtures.Worker(captureScenario);
if (args is ["--gnm-child-fixture"])
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("Failed: " + name);
    assertions++;
    Console.WriteLine("PASS: " + name);
}
void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception error) when (error is InvalidOperationException or JsonException or OverflowException or OperationCanceledException)
    {
        Check(true, name);
        return;
    }
    throw new Exception("Expected rejection: " + name);
}

static Tick At(long value) => new(value);
if (args is ["--provider-bundle-fixtures"])
{
    ProviderBundleTests.Run(Check, Reject);
    await ProviderBundleCommitTests.Run(Check);
    Console.WriteLine($"PASS: {assertions} provider bundle assertions.");
    return 0;
}
if (args is ["--audio2face-cooperative-stop-fixture"])
{
    await Audio2FaceOfflineGuardianFixture.RunCooperativeStop(Check);
    if (assertions == 0) return 77;
    Console.WriteLine($"PASS: {assertions} cooperative Audio2Face stop fixture assertions.");
    return 0;
}
if (args is ["--audio2face-live-service-fixtures"])
{
    await Audio2FaceLiveServiceTests.Run(Check);
    Console.WriteLine($"PASS: {assertions} Audio2Face live service assertions.");
    return 0;
}
if (args is ["--audio2face-native-wide", var packetRoot])
{
    Audio2FaceStreamTests.RunNativeWide(Path.GetFullPath(packetRoot), Check);
    Console.WriteLine($"PASS: {assertions} assertions on actual native Audio2Face wide packets.");
    return 0;
}

var clock = new Clock(24_000, At(96_000));
var film = new FrameRate(60, 1);
Check(Timeline.Samples(clock, film).SequenceEqual(Enumerable.Range(0, 241).Select(frame => frame * 400L)), "four seconds at 60 Hz includes the terminal sample");
Check(Timeline.Samples(clock, new FrameRate(30_000, 1001)).Take(5).SequenceEqual(new long[] { 0, 801, 1602, 2402, 3203 }), "absolute NTSC sample ticks use exact rational arithmetic");
Check(Timeline.Convert(8_000, 16_000, 24_000) == 12_000, "provider sample positions convert without drift");
Check(Timeline.Convert(-1, 2, 1) == -1 && Timeline.Convert(1, 2, 1) == 1, "positive and negative half ties round away from zero");
var longClock = new Clock(24_000, At(14_400_001));
var samples = Timeline.Samples(longClock, new FrameRate(30_000, 1001)).ToArray();
Check(samples[^1] == longClock.Length.Value && samples[^2] < samples[^1], "ten-minute fractional frame keeps the exact playable endpoint");
Check(samples[17_979] == (17_979L * 24_000 * 1001 + 15_000) / 30_000, "long-running sampling does not incrementally accumulate error");
Check(JsonSerializer.Serialize(At(long.MaxValue)) == "\"9223372036854775807\"" && JsonSerializer.Deserialize<Tick>("\"-1\"") == At(-1), "tick representation survives JavaScript integer range");
Reject(() => JsonSerializer.Deserialize<Tick>("1"), "floating/JSON numeric ticks cannot change clock accuracy");
Reject(() => JsonSerializer.Deserialize<Tick>("\"01\""), "noncanonical tick strings are rejected");
Reject(() => Timeline.Convert(long.MaxValue, 1, 2), "clock conversion detects overflow");
Reject(() => Timeline.Samples(new Clock(24_000, At(86_400_000)), new FrameRate(240, 1)).ToArray(), "excessive frame allocation is rejected");
Reject(() => Timeline.ValidateMap(clock, clock, [new(At(0), At(0)), new(At(90_000), At(10)), new(At(96_000), At(96_000))]), "invalid retime velocity is rejected");

var input = new FileIdentity("inputs/rig.json", new string('a', 64));
var rig = new Rig("bubo-face-rig/v1", new string('b', 64), [
    new("jaw", "articulation", new("boneRotation", "Rig", "Jaw", [1, 0, 0]), 0, -.5, .8),
    new("lid-left", "upper-face", new("shapeKeyWeight", "Face", "Wink_L"), .1, 0, 1),
    new("lip-seal", "articulation", new("shapeKeyWeight", "Face", "LipSeal"), 0, 0, 1),
    new("smile-left", "expression", new("shapeKeyWeight", "Face", "Smile_L"), 0, 0, 1)
]);
Recipe Recipe(string mode, int sources) => new("bubo-performance-recipe/v1", mode, input, clock, film,
    Enumerable.Range(0, sources).Select(_ => new SourceBinding(input)).ToArray());
Track Track(string kind, params TrackChannel[] channels) => new("bubo-face-track/v1", kind, clock, channels);
var authored = Track("authored", new TrackChannel("lid-left", 0, [new(At(5000), 0), new(At(5001), .7), new(At(5002), 0)]));
var directed = Mixer.Compose(Recipe("directed", 1), rig, [new(authored, null)]);
CurveChannel Channel(Curves value, string name) => value.Channels.Single(channel => channel.Id == name);
double Value(Curves value, string name, long tick) => Channel(value, name).Keys.Single(key => key.Tick == At(tick)).Value;
CalibrationPeak[] peaks = [new("lid-left", .65), new("jaw", .45)];
CalibrationPair[] pairs = [new("close-and-jaw", ["lid-left", "jaw"])];
var calibration = Calibration.Compile(rig, peaks, pairs);
var neutralPose = calibration.Poses[0];
var eyelidPose = calibration.Poses[1];
var pairedPose = calibration.Poses[3];
Check(neutralPose.Id == "neutral" && eyelidPose.Id == "peak/lid-left" && pairedPose.Id == "pair/close-and-jaw"
    && calibration.Curves.Clock.Length == pairedPose.EndTick, "calibration emits ordered neutral, isolated and paired poses with an exact endpoint");
Check(Value(calibration.Curves, "lid-left", neutralPose.HoldStartTick.Value) == .1
    && Value(calibration.Curves, "lid-left", eyelidPose.HoldStartTick.Value) == .65
    && Value(calibration.Curves, "jaw", eyelidPose.HoldStartTick.Value) == 0
    && Value(calibration.Curves, "jaw", pairedPose.HoldEndTick.Value) == .45
    && Value(calibration.Curves, "lid-left", pairedPose.HoldEndTick.Value) == .65
    && Value(calibration.Curves, "lid-left", pairedPose.EndTick.Value) == .1,
    "isolated calibration leaves other channels neutral and the declared pair returns both to neutral");
Reject(() => Calibration.Compile(rig, [new("lid-left", .1)], []), "calibration rejects a nominal peak at neutral");
Reject(() => Calibration.Compile(rig, [new("jaw", 1)], []), "calibration rejects a peak outside the inspected range");
Reject(() => Calibration.Compile(rig, [new("wrong-channel", .5)], []), "calibration rejects an unmapped control");
Reject(() => Calibration.Compile(rig, peaks, [new("unexpected", ["lid-left", "lip-seal"])]), "calibration pairs need both isolated peaks");
Reject(() => Calibration.Compile(rig, peaks, [pairs[0], new("duplicate-reversed", ["jaw", "lid-left"])]), "calibration rejects a duplicate reversed pair");
Check(Math.Abs(Value(directed, "lid-left", 5001) - .8) < 1e-12, "an asymmetric subframe wink retains its authored peak");
Check(Value(directed, "lid-left", 0) == .1 && Value(directed, "lid-left", 96_000) == .1, "directed unowned endpoints return to calibrated neutral");
Check(Channel(directed, "jaw").Keys.All(key => key.Value == 0), "unowned jaw does not change");
var speech = Track("speech",
    new TrackChannel("jaw", 0, [new(At(0), 0), new(At(48_000), .25), new(At(96_000), 0)]),
    new TrackChannel("lip-seal", 0, [new(At(0), 0), new(At(47_999), 1), new(At(48_000), 0), new(At(96_000), 0)]));
var capture = Track("capture",
    new TrackChannel("jaw", 0, [new(At(0), 0), new(At(24_000), .75), new(At(96_000), 0)]),
    new TrackChannel("lid-left", .1, [new(At(0), .1), new(At(24_000), .6), new(At(96_000), .1)]),
    new TrackChannel("smile-left", 0, [new(At(0), 0), new(At(24_000), .4), new(At(96_000), 0)]));
var map = new TimeAnchor[] { new(At(0), At(0)), new(At(48_000), At(24_000)), new(At(96_000), At(96_000)) };
var hybrid = Mixer.Compose(Recipe("hybrid", 2), rig, [new(speech, null), new(capture, map)]);
Check(Value(hybrid, "jaw", 48_000) == .25, "hybrid discards the original captured jaw articulation");
Check(Value(hybrid, "lip-seal", 47_999) == 1, "replacement plosive seal survives the subframe timeline");
Check(Value(hybrid, "lid-left", 48_000) == .6 && Value(hybrid, "smile-left", 48_000) == .4, "approved retime anchors preserve captured expression");
var coarseClock = new Clock(10, At(10));
var coarseRecipe = Recipe("captured", 1) with { Clock = coarseClock, FrameRate = new(1, 1) };
var ramp = Track("capture", new TrackChannel("lid-left", 0, [new(At(0), 0), new(At(10), 1)])) with { Clock = coarseClock };
var bent = Mixer.Compose(coarseRecipe, rig, [new(ramp, [new(At(0), At(0)), new(At(5), At(2)), new(At(10), At(10))])]);
Check(Math.Abs(Value(bent, "lid-left", 5) - .3) < 1e-12, "retime anchors preserve destination slope changes between output frames");
var sourceClock = new Clock(1, At(1));
var fineClock = new Clock(60, At(60));
var coarseRamp = ramp with { Clock = sourceClock, Channels = [new("lid-left", 0, [new(At(0), 0), new(At(1), 1)])] };
var fineRecipe = Recipe("captured", 1) with { Clock = fineClock };
var upsampled = Mixer.Compose(fineRecipe, rig, [new(coarseRamp, null)]);
Check(Math.Abs(Value(upsampled, "lid-left", 30) - .6) < 1e-12, "interpolation keeps fractional source positions on a finer master clock");
var wordRetime = new TimeAnchor[] { new(At(0), At(0)), new(At(40), At(1)), new(At(60), At(2)) };
var retimed = Mixer.Compose(fineRecipe, rig, [new(coarseRamp with { Clock = new(2, At(2)),
    Channels = [new("lid-left", 0, [new(At(0), 0), new(At(2), 1)])] }, wordRetime)]);
Check(Math.Abs(Value(retimed, "lid-left", 20) - .35) < 1e-12, "piecewise retime preserves fractional source positions");
var sparseClock = new Clock(1000, At(1000));
var sparseRecipe = Recipe("directed", 1) with { Clock = sparseClock, FrameRate = new(1, 1) };
var isolatedPeak = authored with { Clock = sparseClock, Channels = [new("lid-left", 0, [new(At(500), .7)])] };
var sparse = Mixer.Compose(sparseRecipe, rig, [new(isolatedPeak, null)]);
Check(Math.Abs(Value(sparse, "lid-left", 500) - .8) < 1e-12 && Value(sparse, "lid-left", 499) == .1
    && Value(sparse, "lid-left", 501) == .1, "linear delivery cannot extend an isolated authored value into unowned time");
var lateClock = new Clock(48_000, At(600 * 48_000));
var lateRecipe = Recipe("directed", 1) with { Clock = lateClock, FrameRate = new(1, 1) };
var flatFrom = 550L * 48_000;
var lateReturn = authored with { Clock = lateClock, Channels = [new("lid-left", 0,
    [new(At(0), 0), new(At(flatFrom - 12_000), .65), new(At(flatFrom), 0)])] };
var late = Channel(Mixer.Compose(lateRecipe, rig, [new(lateReturn, null)]), "lid-left");
Check(late.Keys.Any(key => key.Tick == At(flatFrom) && key.Value == .1)
    && late.Keys.All(key => key.Tick != At(flatFrom + 1)),
    "the authored return stays exact while a redundant neutral ownership guard is omitted");
var overrideTrack = Track("authored", new TrackChannel("smile-left", 0, [new(At(48_000), 0), new(At(49_000), null)]));
var revised = Mixer.Compose(Recipe("hybrid", 3), rig, [new(speech, null), new(capture, map), new(overrideTrack, null)]);
Check(Value(revised, "smile-left", 48_000) == 0 && Value(revised, "smile-left", 49_000) > 0, "authored zero differs from a missing masked expression");
Check(Channel(revised, "jaw").Keys.SequenceEqual(Channel(hybrid, "jaw").Keys), "smile revision leaves all articulation samples intact");
Check(Value(Mixer.Compose(Recipe("generated", 1), rig, [new(speech, null)]), "jaw", 48_000) == .25, "generated mode uses the selected speech track");
Check(Value(Mixer.Compose(Recipe("captured", 1), rig, [new(capture, null)]), "jaw", 24_000) == .75, "captured original articulation stays aligned");
Reject(() => Mixer.Compose(Recipe("hybrid", 1), rig, [new(capture, null)]), "hybrid never falls back to the old speech track");
Reject(() => Mixer.Compose(Recipe("generated", 1), rig, [new(speech, map)]), "replacement speech cannot be retimed");
Reject(() => Mixer.Compose(Recipe("hybrid", 2), rig, [new(speech, null), new(speech, null)]), "duplicate source provider kind");
Reject(() => Mixer.ValidateRig(rig with { Channels = [rig.Channels[0], rig.Channels[0] with { Id = "jaw-copy" }] }), "duplicate target binding");
var bad = Track("authored", new TrackChannel("lid-left", 0, [new(At(1), 1), new(At(1), 0)]));
Reject(() => Mixer.Compose(Recipe("directed", 1), rig, [new(bad, null)]), "duplicate source ticks");
var nan = Track("authored", new TrackChannel("lid-left", 0, [new(At(1), double.NaN)]));
Reject(() => Mixer.Compose(Recipe("directed", 1), rig, [new(nan, null)]), "nonfinite source sample");
Reject(() => Mixer.Compose(Recipe("directed", 1), rig, [new(authored, null)], new CancellationToken(true)), "cancelled mixer cannot stage outputs");

using var wave = CreateWave(Enumerable.Range(0, 2_400).Select(index =>
    (Left: (float)Math.Sin(index * Math.Tau * 2_000 / 24_000) * .5f, Right: 0f)).ToArray());
var decoded = PcmWave.Decode(wave, 0, 2_400);
Check(decoded.Rate == 24_000 && decoded.Channels == 2 && Math.Abs(decoded.Samples[3] - .25f) < 1e-6f,
    "exact WAV float stereo downmix preserves input sample positions");
wave.Position = 0;
var trimmed = PcmWave.Decode(wave, 10, 241);
Check(trimmed.OriginalFrames == 2_400 && trimmed.Samples.SequenceEqual(decoded.Samples[10..241]),
    "approved playable interval has exact trim with no implied padding");
var downsample = PcmWave.Resample(decoded, 16_000);
Check(downsample.Length == 1_600 && PcmWave.Resample(trimmed, 16_000).Length == 154
    && Math.Abs(downsample[82] - .25f) < .002f, "antialiased absolute-phase rational resampling preserves duration and passband");
var high = Enumerable.Range(0, 2400).Select(index => (float)(.8 * Math.Sin(index * Math.Tau * 11_000 / 24_000))).ToArray();
var filtered = PcmWave.Resample(decoded with { Samples = high }, 16_000);
Check(filtered[64..^64].Max(Math.Abs) < .01f, "resampling attenuates energy above the new Nyquist rate");
using var corruptWave = CreateWave([(float.NaN, 0), (0, 0)]);
Reject(() => PcmWave.Decode(corruptWave, 1, 2), "WAV decoder verifies every sample including bytes outside the playable interval");
using var pcmPacket = new MemoryStream();
Audio2FaceTrack.WritePcm(pcmPacket, 16_000, downsample);
Check(pcmPacket.Length == 16 + 4 * downsample.Length && pcmPacket.ToArray().AsSpan(0, 8).SequenceEqual("BUBOPCM1"u8),
    "bounded worker PCM packet has the expected little-endian wire format");
var longOfflineAudio = new DecodedWave(16_000, 1, 1_600_000, new float[1_600_000]);
Reject(() => PcmWave.Resample(longOfflineAudio, 48_000, default, 16 * 1024 * 1024),
    "offline upsampling rejects a combined PCM allocation above the host budget before allocating its output");
Reject(() => PcmWave.Resample(longOfflineAudio, 16_000, default, 8 * 1024 * 1024),
    "same-rate offline copying also reserves the original PCM and its derived copy");

var speechMap = new Audio2FaceMap("bubo-audio2face-map/v1", [
    new("skin", "jawOpen", "jaw", 0),
    new("tongue", "TongueOut", "tongue", 0)
]);
Reject(() => Audio2FaceTrack.ValidateMap(speechMap with { Bindings = [speechMap.Bindings[0], speechMap.Bindings[0]] }, clock),
    "duplicate provider bindings fail the pre-launch mapping check");
var largeSpeechMap = new Audio2FaceMap("bubo-audio2face-map/v1",
    Enumerable.Range(1, 100).Select(index => new Audio2FaceBinding("skin", "pose" + index, "pose-" + index, 0)).ToArray());
Reject(() => Audio2FaceTrack.ValidateMap(largeSpeechMap, new Clock(24_000, At(2_400_000))),
    "retained Audio2Face preroll fits the composition budget before any attempt");
var maximumSpeechMap = new Audio2FaceMap("bubo-audio2face-map/v1",
    Enumerable.Range(1, 256).Select(index => new Audio2FaceBinding("skin", "pose" + index, "pose-" + index, 0)).ToArray());
Audio2FaceTrack.ValidateMap(maximumSpeechMap, new Clock(24_000, At(216_400)));
Reject(() => Audio2FaceTrack.ValidateMap(maximumSpeechMap, new Clock(24_000, At(216_401))),
    "a partial Audio2Face frame interval counts against speech admission");
using var callbackBytes = CreateCallbacks();
var projected = Audio2FaceTrack.Decode(callbackBytes, new Clock(24_000, At(2400)), 16_000, 1600, speechMap);
Check(projected.Track.Kind == "speech" && projected.FirstCallback == -267 && projected.FinalCallbackEnd == 1600
    && projected.Track.Channels[0].Keys[0].Tick == At(-401) && projected.Track.Channels[0].Keys[3].Tick == At(800),
    "named provider frames retain signed pre-roll and absolute master time");
Audio2FacePacketCaptureFixtures.VerifyOwnedCallbacks(callbackBytes.ToArray(), speechMap, Check);
Check(Math.Abs(projected.Track.Channels[0].Keys[3].Value!.Value - .375) < 1e-6
    && Math.Abs(projected.Track.Channels[1].Keys[3].Value!.Value - .1875) < 1e-6,
    "skin and tongue maps resolve actual names across a different provider array order");
var speechRig = rig with { Channels = [rig.Channels[0],
    new("tongue", "articulation", new("shapeKeyWeight", "Face", "Tongue"), 0, 0, 1)] };
var deliveredSpeech = Mixer.Compose(Recipe("generated", 1) with { Clock = projected.Track.Clock }, speechRig,
    [new(projected.Track, null)]);
Check(projected.Track.Channels[0].Keys[^1].Tick == At(2400) && Value(deliveredSpeech, "jaw", 2400) == .75
    && Channel(deliveredSpeech, "jaw").Keys.All(key => key.Tick != At(2001)),
    "the final Audio2Face callback value survives through its covered interval in the composed result");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(duplicate: true), new Clock(24_000, At(2400)), 16_000, 1600, speechMap),
    "duplicate callback timing is rejected");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(dropEnd: true), new Clock(24_000, At(2400)), 16_000, 1600, speechMap),
    "truncated output cannot cover the final playable interval");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(silent: true), new Clock(24_000, At(2400)), 16_000, 1600, speechMap),
    "predicted silent motion is not accepted for expected speech");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(), new Clock(24_000, At(2400)), 16_000, 1600,
    speechMap with { Bindings = [speechMap.Bindings[0] with { Name = "wrongName" }] }), "missing provider pose name is rejected");
var diffusionClock = new Clock(24_000, At(2400));
using var diffusionBytes = CreateCallbacks(cadence: new(60, 2));
var diffusion = Audio2FaceTrack.Decode(diffusionBytes, diffusionClock, 16_000, 1600, speechMap, new(30, 1), default);
Check(diffusion.FirstCallback == -533 && diffusion.FinalCallbackEnd == 1600 && diffusion.FrameCount == 4
    && diffusion.Track.Channels[0].Keys.Select(key => key.Tick.Value).SequenceEqual([-800, 0, 800, 1601, 2400]),
    "explicit offline cadence verifies an equivalent packet fraction and preserves real callbacks with a fractional interval");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(cadence: new(30, 1)), diffusionClock, 16_000, 1600, speechMap),
    "a diffusion packet cannot enter the existing regression timing contract");
Reject(() => Audio2FaceTrack.Decode(CreateCallbacks(), diffusionClock, 16_000, 1600, speechMap, new(30, 1), default),
    "a regression packet cannot be relabelled as the selected diffusion cadence");
var wideDiffusionMap = maximumSpeechMap with { Bindings = maximumSpeechMap.Bindings.Take(160).ToArray() };
var wideDiffusionClock = new Clock(24_000, At(960_000));
using var wideDiffusionBytes = CreateWideCallbacks(wideDiffusionMap, 30, 960_000);
var wideDiffusion = Audio2FaceTrack.Decode(wideDiffusionBytes, wideDiffusionClock, 24_000, 960_000,
    wideDiffusionMap, new(30, 1), default);
Check(wideDiffusion.FrameRate == new FrameRate(30, 1) && wideDiffusion.FrameCount == 1200
    && wideDiffusion.Track.Channels.Length == 160 && wideDiffusion.Track.Channels.All(channel =>
        channel.Keys.Length == 1201 && channel.Keys[1].Tick == At(800) && channel.Keys[^1].Tick == At(960_000)),
    "offline decode admits the registered 30 Hz key budget and preserves the 160-channel callback interval");
using var wideRegressionBytes = CreateWideCallbacks(wideDiffusionMap, 60, 960_000);
try
{
    _ = Audio2FaceTrack.Decode(wideRegressionBytes, wideDiffusionClock, 24_000, 960_000, wideDiffusionMap);
    Check(false, "the same width and duration must exceed the 60 Hz offline key budget");
}
catch (InvalidOperationException error) when (error.Message.Contains("composition source key budget", StringComparison.Ordinal))
{
    Check(true, "the same width and duration exceed the 60 Hz offline key budget before decoding");
}

ProviderBundleTests.Run(Check, Reject);
await ProviderBundleCommitTests.Run(Check);
Audio2FaceStreamTests.Run(Check, Reject);
await Audio2FacePacketCaptureFixtures.Run(Check);
await Audio2FaceOfflineGuardianFixture.Run(Check);
Audio2FaceElfDependencyTests.Run(Check);
PerformanceLiveTests.Run(Check, Reject);
await DirectoryMoveTests.Run(Check);
RigPublicationTests.Run(Check, Reject);
ExpressionResidualTests.Run(Check, Reject);
await Audio2FaceRegistrationTests.Run(Check);
await Audio2EmotionConditioningTests.Run(Check, Reject);
await Audio2FaceLiveServiceTests.Run(Check);
await GnmDispatchFixtures.Run(Check);
PreparedCaptureFixtures.Run(Check, Reject);
ContactTimingFixtures.Run(Check, Reject);
await PreparedCaptureProtectionFixtures.Run(Check);
var streamCli = args is ["--stream-cli", var selectedCli] ? Path.GetFullPath(selectedCli) : null;
BufferedPerformanceTests.Run(Check, Reject, streamCli);
await SpeechMetadataCapFixtures.Run(Check, streamCli);
Console.WriteLine($"PASS: {assertions} model-to-performance CPU assertions.");
return 0;

static MemoryStream CreateWave((float Left, float Right)[] samples)
{
    var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
    writer.Write("RIFF"u8);
    writer.Write(36 + samples.Length * 8);
    writer.Write("WAVEfmt "u8);
    writer.Write(16);
    writer.Write((ushort)3);
    writer.Write((ushort)2);
    writer.Write(24_000);
    writer.Write(192_000);
    writer.Write((ushort)8);
    writer.Write((ushort)32);
    writer.Write("data"u8);
    writer.Write(samples.Length * 8);
    foreach (var (left, right) in samples)
    {
        writer.Write(left);
        writer.Write(right);
    }
    stream.Position = 0;
    return stream;
}

static MemoryStream CreateCallbacks(bool duplicate = false, bool dropEnd = false, bool silent = false, FrameRate? cadence = null)
{
    var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
    writer.Write("BUBOA2F1"u8);
    writer.Write(16_000);
    writer.Write(cadence?.Numerator ?? 60);
    writer.Write(cadence?.Denominator ?? 1);
    writer.Write(1600);
    writer.Write(2);
    long[] positions = cadence is null ? [-267, 0, 267, 533, 800, 1067, 1333, 1600] : [-533, 0, 533, 1067, 1600];
    var count = positions.Length - (dropEnd ? 3 : 1);
    writer.Write(count);
    writer.Write((byte)1);
    writer.Write((byte)9);
    writer.Write("TongueOut"u8);
    writer.Write((byte)0);
    writer.Write((byte)7);
    writer.Write("jawOpen"u8);
    for (var index = 0; index < count; index++)
    {
        writer.Write(duplicate && index == 2 ? positions[index - 1] : positions[index]);
        writer.Write(positions[index + 1]);
        writer.Write(silent ? 0f : index * .0625f);
        writer.Write(silent ? 0f : index * .125f);
    }
    stream.Position = 0;
    return stream;
}

static MemoryStream CreateWideCallbacks(Audio2FaceMap map, int framesPerSecond, int samples)
{
    const int rate = 24_000;
    var step = rate / framesPerSecond;
    var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
    writer.Write("BUBOA2F1"u8);
    foreach (var value in new[] { rate, framesPerSecond, 1, samples, map.Bindings.Length, samples / step })
        writer.Write(value);
    foreach (var binding in map.Bindings)
    {
        var name = System.Text.Encoding.UTF8.GetBytes(binding.Name);
        writer.Write((byte)0);
        writer.Write((byte)name.Length);
        writer.Write(name);
    }
    for (long start = 0; start < samples; start += step)
    {
        writer.Write(start);
        writer.Write(start + step);
        foreach (var _ in map.Bindings) writer.Write(.5f);
    }
    stream.Position = 0;
    return stream;
}
