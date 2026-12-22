using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

internal static class PreparedCaptureFixtures
{
    internal static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var requestType = typeof(PerformanceRequest);
        var originalConstructor = requestType.GetConstructors().SingleOrDefault(constructor => constructor.GetParameters().Length == 21);
        check(originalConstructor is not null && originalConstructor.GetParameters()[^1].ParameterType == typeof(PerformanceDirectoryMove)
            && requestType.GetMethod("Deconstruct", originalConstructor.GetParameters()
                .Select(parameter => parameter.ParameterType.MakeByRefType()).ToArray()) is not null,
            "prepare-capture preserves the original performance request constructor and deconstruction");
        CheckConsentExpiry(check, reject);
        var baseRoot = Path.GetFullPath(".bubo/test-temp");
        Directory.CreateDirectory(baseRoot);
        var root = Path.Combine(baseRoot, "prepared-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var original = new FileIdentity("original/clip.mov", new string('a', 64));
            var first = new CapturePreparationFrame(new Tick(50), "before", [1, 0, 3, 2]);
            var missing = new CapturePreparationFrame(new Tick(151), "before", null);
            var later = new CapturePreparationFrame(new Tick(399), "after", [0, 0, 2, 2]);
            var selection = new CapturePreparationSelection(PerformanceService.CaptureSelectionSchema, original,
                "synthetic-performer", 0, 3, 2, new(1, 1000), new(20), new(10), new(24_000, new(24_000)), true,
                [later, first, missing]);
            var frameBytes = PreparedCaptureLayout.FrameBytes(selection);
            byte[] SyntheticRgb(byte color) => Enumerable.Repeat(color, frameBytes).ToArray();
            var raw = Path.Combine(root, "frames.rgb");
            var trace = Path.Combine(root, "decoded.txt");
            var npy = Path.Combine(root, "capture.npy");
            File.WriteAllBytes(raw, [..SyntheticRgb(3), ..SyntheticRgb(7), ..SyntheticRgb(12)]);
            var timestamps = $"0 2 399 1/1000 {frameBytes}\n1 0 50 1/1000 {frameBytes}\n2 1 151 1/1000 {frameBytes}\n";
            File.WriteAllText(trace, timestamps);
            PreparedCaptureDecoded DecoderIdentity() => new(Workspace.Hash(raw), Workspace.Hash(trace));
            var ordered = PreparedCaptureLayout.Write(selection, raw, trace, DecoderIdentity(), npy, default);
            var array = File.ReadAllBytes(npy);
            var header = 10 + BinaryPrimitives.ReadUInt16LittleEndian(array.AsSpan(8));
            check(array[0] == 0x93 && Encoding.ASCII.GetString(array.AsSpan(1, 5)) == "NUMPY"
                && header % 64 == 0 && Encoding.ASCII.GetString(array.AsSpan(10, header - 10)).Contains("(3, 2, 3, 3)")
                && array[header..].SequenceEqual((byte[])[..SyntheticRgb(7), ..SyntheticRgb(12), ..SyntheticRgb(3)]),
                "unsorted VFR decoder PTS reorder the actual RGB frames in a uint8 NPY");
            check(ordered.Frames.SequenceEqual([first, missing, later]) && ordered.Sha256 == Workspace.Hash(npy)
                && JsonSerializer.SerializeToElement(missing, WorkspaceJson())
                .TryGetProperty("roi", out var roi) && roi.ValueKind == JsonValueKind.Null,
                "caller ROIs, explicit loss and the declared hard cut survive PTS pairing");
            var changedNpy = Path.Combine(root, "changed-in-place.npy");
            var written = PreparedCaptureLayout.Write(selection, raw, trace, DecoderIdentity(), changedNpy, default, file =>
            {
                file.Position = header;
                file.WriteByte(0xff);
                file.Flush(flushToDisk: true);
            });
            check(written.Sha256 == ordered.Sha256 && written.Sha256 != Workspace.Hash(changedNpy),
                "an in-place NPY edit during conversion cannot redefine the expected source-derived digest");
            reject(() => PreparedCaptureLayout.VerifyOutput(changedNpy, written.Bytes, written.Sha256, default),
                "prepared capture never verifies a same-length NPY edit that was made while the writer was open");
            reject(() => PreparedCaptureLayout.Validate(selection with { Frames = [first, later, missing with { Pts = new(550) }] }),
                "prepared capture rejects a shot that returns after a cut");
            reject(() => PreparedCaptureLayout.Validate(selection with { Frames = [first, first] }),
                "prepared capture rejects duplicate selected timestamps");
            reject(() => PreparedCaptureLayout.Validate(selection with { Frames = [first with { Roi = [0, 0, 4, 2] }] }),
                "prepared capture checks ROIs against the declared oriented raster");
            foreach (var corrupt in new[]
            {
                timestamps.Replace("151 1/1000", "50 1/1000"), timestamps.Replace("151 1/1000", "152 1/1000"),
                timestamps.Replace("151 1/1000", "151 1/2000"), timestamps.Replace("2 1 151", "2 2 151"),
                timestamps + $"3 3 500 1/1000 {frameBytes}\n", timestamps.Replace("151", long.MaxValue.ToString())
            })
            {
                var absent = Path.Combine(root, "must-not-exist.npy");
                File.WriteAllText(trace, corrupt);
                reject(() => PreparedCaptureLayout.Write(selection, raw, trace, DecoderIdentity(), absent, default),
                    "prepared capture rejects missing, substituted or incompatible FFmpeg timestamps");
                check(!File.Exists(absent), "invalid decode evidence is rejected before creating an RGB array");
            }
            var skipped = Path.Combine(root, "skipped-ordinal.npy");
            File.WriteAllText(trace, $"0 0 399 1/1000 {frameBytes}\n1 2 50 1/1000 {frameBytes}\n2 3 151 1/1000 {frameBytes}\n");
            reject(() => PreparedCaptureLayout.Write(selection, raw, trace, DecoderIdentity(), skipped, default),
                "complete PTS and pixel coverage cannot hide a skipped FFmpeg decoder input ordinal");
            check(!File.Exists(skipped), "a decoder ordinal gap cannot create a prepared capture");
            var request = new PreparedCaptureDecode("ffmpeg", "source.mov", "mov", 2, 40, 30, 4,
                "out.rgb", "time.txt", "decode.log");
            var arguments = FfmpegPreparedCapture.Arguments(request).ToArray();
            var scale = arguments.Single(argument => argument.Contains("scale=", StringComparison.Ordinal));
            check(scale.Contains("[0:V:2]", StringComparison.Ordinal)
                && arguments.Contains("-an") && arguments.Contains("-copyts")
                && arguments.Contains("passthrough") && scale.Contains("metadata@bubo_capture_frame", StringComparison.Ordinal)
                && scale.Contains("showinfo@bubo_capture_guard", StringComparison.Ordinal) && !arguments.Contains(request.Timestamps)
                && arguments.Contains("-enable_drefs") && arguments.Contains("-protocol_whitelist")
                && scale.Contains("reset_sar=1", StringComparison.Ordinal)
                && arguments.Contains("file") && !arguments.Contains("-noautorotate"),
                "fixed local FFmpeg invocation retains display rotation and source PTS and disables audio and external MOV references");
            Telemetry(check, reject);
            OutputOwnership(root, check);
            if (PerformanceDirectoryMove.NativePlatformSupported) CompletionOwnership(root, check);
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root)) == baseRoot) Directory.Delete(root, recursive: true);
        }
    }

    static void CheckConsentExpiry(Action<bool, string> check, Action<Action, string> reject)
    {
        var digest = new string('a', 64);
        CapturePreparationAuthorization Decode(string expiresAt) => PerformanceJson.Decode<CapturePreparationAuthorization>(
            PerformanceJson.Encode(new
            {
                schemaVersion = PerformanceService.CaptureConsentSchema, task = "fixture", purpose = "model-to-performance",
                scope = "prepare-gnm-capture", original = new FileIdentity("input/clip.mov", digest),
                selection = new FileIdentity("input/selection.json", digest), performer = "synthetic", decoderSha256 = digest,
                expiresAt, authorized = true
            }));

        foreach (var invalid in new[] { "2026-12-21", "2026-12-21T22:00:00", "2026-12-21T22:00:00.125", "2026-12-21T22:00Z" })
            reject(() => Decode(invalid), "capture consent rejects an expiry missing a clock component or explicit offset");

        var utc = Decode("2026-12-21T22:00:00.125Z");
        var east = Decode("2026-12-22T03:30:00.125+05:30");
        var west = Decode("2026-12-21T14:00:00.125-08:00");
        check(utc.ExpiresAt == east.ExpiresAt && utc.ExpiresAt == west.ExpiresAt,
            "capture consent normalizes explicit UTC, positive and negative offsets to the same instant");
        check(PerformanceJson.Decode<CapturePreparationAuthorization>(PerformanceJson.Encode(east)).ExpiresAt == utc.ExpiresAt,
            "a typed capture consent expiry round trip preserves its authorized instant");
    }

    static void CompletionOwnership(string root, Action<bool, string> check)
    {
        var workspace = new Workspace(root);
        IPreparedCaptureCompletionStore store = new NativePerformanceDirectoryMover();
        var expected = PerformanceJson.Encode(new { schemaVersion = "private-fixture", value = "correct" });
        var foreign = PerformanceJson.Encode(new { schemaVersion = "private-fixture", value = "foreign" });
        byte[] original = [1, 2, 3], replacement = [1, 2, 4];
        var artifacts = new[] { "capture.npy", "frames.rgb", "decoded-timestamps.txt", "timeline.json" };
        var mutations = new[] { PreparedCaptureCompletion.Checkpoint.Staged, PreparedCaptureCompletion.Checkpoint.Published }
            .SelectMany(phase => artifacts.Select(name => (Phase: phase, Name: name)));
        foreach (var (phase, name) in mutations)
        {
            var attempt = CreateAttempt(phase + "-" + name);
            var refused = Rejected(() => Publish(attempt, checkpoint: (current, _) =>
            {
                if (current == phase) File.WriteAllBytes(workspace.ResolveWrite(attempt + "/" + name), replacement);
            }));
            check(refused && !File.Exists(Completed(attempt)), $"same-length {name} substitution at {phase} cannot leave a capture completion");
        }

        var valid = CreateAttempt("valid");
        var result = Publish(valid);
        check(result.Path == valid + "/completed.json" && result.Sha256 == Workspace.Hash(Completed(valid))
            && File.ReadAllBytes(Completed(valid)).SequenceEqual(expected), "the physical capture marker publishes the exact valid completion");

        var early = CreateAttempt("early");
        File.WriteAllBytes(workspace.ResolveWrite(early + "/timeline.json"), replacement);
        check(Rejected(() => Publish(early, checkpoint: (_, _) => throw new Exception("The invalid attempt reached staging.")))
            && Directory.GetFiles(workspace.Resolve(early)).Length == artifacts.Length,
            "an invalid timeline leaves no staged or published capture completion");

        var staged = CreateAttempt("displaced-stage");
        string? foreignPath = null;
        var stageRejected = Rejected(() => Publish(staged, checkpoint: (phase, file) =>
        {
            if (phase != PreparedCaptureCompletion.Checkpoint.Verified) return;
            if (OperatingSystem.IsWindows()) File.Move(file, file + ".displaced");
            foreignPath = file;
            File.WriteAllBytes(file, foreign);
        }));
        check(stageRejected && foreignPath is not null && File.ReadAllBytes(foreignPath).SequenceEqual(foreign)
            && (!OperatingSystem.IsWindows() || !File.Exists(Completed(staged))),
            "substitution after staged verification cannot publish foreign bytes or damage a competing entry");

        if (OperatingSystem.IsWindows())
        {
            var exposed = CreateAttempt("exposed-stage");
            var moved = false;
            var exposedRejected = Rejected(() => Publish(exposed, checkpoint: (phase, file) =>
            {
                if (phase != PreparedCaptureCompletion.Checkpoint.Verified) return;
                File.Move(file, Completed(exposed));
                moved = true;
            }));
            check(moved && exposedRejected && !File.Exists(Completed(exposed)),
                "a verified staged Windows receipt exposed before publication is invalidated and retired");
        }

        var published = CreateAttempt("displaced-final");
        var consentChecks = 0;
        var publishedRejected = Rejected(() => Publish(published, consent: () =>
        {
            if (++consentChecks != 3) return;
            var file = Completed(published);
            File.Move(file, file + ".displaced");
            File.WriteAllBytes(file, expected);
        }));
        check(publishedRejected && File.ReadAllBytes(Completed(published)).SequenceEqual(expected)
            && new FileInfo(Completed(published) + ".displaced").Length == 0,
            "the displaced owned marker is invalidated and a same-byte replacement keeps its own identity");

        var expired = CreateAttempt("expired");
        var authorityChecks = 0;
        check(Rejected(() => Publish(expired, authority: () =>
        {
            if (++authorityChecks == 3) throw new InvalidOperationException("Fixture changed authority.");
        })) && !File.Exists(Completed(expired)), "a failed final authority check retires the owned completion");
        using var canceled = new CancellationTokenSource();
        var canceledAttempt = CreateAttempt("canceled");
        check(Rejected(() => Publish(canceledAttempt, canceled.Token, checkpoint: (phase, _) =>
        {
            if (phase == PreparedCaptureCompletion.Checkpoint.Published) canceled.Cancel();
        })) && !File.Exists(Completed(canceledAttempt)), "cancellation after publishing retires the owned completion");

        string Completed(string attempt) => workspace.ResolveWrite(attempt + "/completed.json");
        string CreateAttempt(string label)
        {
            var attempt = "completion-" + label;
            Directory.CreateDirectory(workspace.ResolveWrite(attempt));
            foreach (var name in artifacts) PreparedCaptureCompletion.WritePrivate(workspace.ResolveWrite(attempt + "/" + name), original);
            return attempt;
        }
        FileIdentity Publish(string attempt, CancellationToken cancellation = default, Action? authority = null, Action? consent = null,
            Action<PreparedCaptureCompletion.Checkpoint, string>? checkpoint = null)
        {
            return PreparedCaptureCompletion.Publish(workspace, attempt, store, expected, () =>
            {
                foreach (var name in artifacts)
                    PreparedCaptureLayout.VerifyOutput(workspace.Resolve(attempt + "/" + name), original.Length, PerformanceJson.Hash(original), cancellation);
            }, authority ?? (() => { }), consent ?? (() => { }), cancellation, checkpoint);
        }
        static bool Rejected(Action work)
        {
            try { work(); return false; }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { return true; }
        }
    }

    static void Telemetry(Action<bool, string> check, Action<Action, string> reject)
    {
        var records = new CaptureDecoderRecords(2, 12);
        records.Accept("[metadata@bubo_capture_fr");
        records.Accept("ame @ 0xabc] frame:0    pts:-7      pts_time:-0.007\r");
        records.Accept("\n[showinfo@bubo_capture_guard @ 0xdef] config in time_base: 1/1000, frame_rate: 25/1\n"
            + "[showinfo@bubo_capture_guard @ 0xdef] n:   0 pts:     -7 pts_time:-0.007 duration: 40\n"
            + "[metadata@bubo_capture_frame @ 0xabc] frame:1    pts:30      pts_time:0.03\n");
        check(Encoding.ASCII.GetString(records.Complete()) == "0 0 -7 1/1000 12\n1 1 30 1/1000 12\n",
            "owned stderr parsing accepts fragmented signed records and keeps only canonical timestamp evidence");
        records.Accept("[showinfo@bubo_capture_guard @ 0xdef] n:   1 pts:    100 pts_time:0.1 duration: 40\n");
        reject(() => records.Complete(), "a late overflow marker still invalidates complete bounded RGB and timestamps");
        var oversized = new CaptureDecoderRecords(1, 12);
        reject(() => oversized.Accept("[metadata@bubo_capture_frame @ 0xabc] frame:" + new string('0', 600) + "\n"),
            "decoder telemetry records cannot grow unbounded");
        var unexpected = new CaptureDecoderRecords(1, 12);
        unexpected.Accept("private decoder diagnostic\n");
        reject(() => unexpected.Complete(), "unrelated capture diagnostics cannot become timestamp evidence");
        var partial = new CaptureDecoderRecords(1, 12);
        partial.Accept("[metadata@bubo_capture_frame @ 0xabc] frame:0    pts:0       pts_time:0");
        reject(() => partial.Complete(), "an unterminated decoder telemetry record cannot be admitted");
    }

    static void OutputOwnership(string root, Action<bool, string> check)
    {
        var scope = Path.Combine(root, "owned");
        Directory.CreateDirectory(Path.Combine(scope, "input"));
        var paths = new Workspace(scope);
        const string task = "capture-fixture", requestName = "input/request.json", operation = "prepare-capture";
        const string state = ".hephaera/.cache/tasks/" + task + "/performance-capture";
        var substitutions = PerformanceDirectoryMove.NativePlatformSupported ? new[] { "rgb", "timestamps", "timestamp-sink" } :
            ["rgb", "timestamps"];
        var tool = Path.Combine(scope, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        File.WriteAllText(tool, "Synthetic approved decoder identity.");
        File.WriteAllText(paths.ResolveWrite("input/clip.mov"), "Synthetic original.");
        var original = new FileIdentity("input/clip.mov", paths.HashProjectFile("input/clip.mov"));
        var clock = new Clock(1000, new(1000));
        var selected = PerformanceJson.Write(paths, "input/selection.json",
            new CapturePreparationSelection(PerformanceService.CaptureSelectionSchema, original, "fixture",
                0, 2, 2, new(1, 1000), new(0), new(0), clock, false, [new(new(0), "one", [0, 0, 2, 2])]));
        var toolHash = Workspace.Hash(tool);
        var authorization = PerformanceJson.Write(paths, "input/consent.json", new CapturePreparationAuthorization(
            PerformanceService.CaptureConsentSchema, task, "model-to-performance", "prepare-gnm-capture",
            original, selected, "fixture", toolHash, DateTimeOffset.UtcNow.AddMinutes(5), true));
        foreach (var substitutedFile in substitutions)
        {
            var request = PerformanceJson.Write(paths, requestName, new PerformanceRequest("bubo-performance-request/v1",
                substitutedFile, operation) { PrepareCapture = new(original, selected, authorization, tool) });
            var contextRef = PerformanceJson.Write(paths, "context-" + substitutedFile + ".json", new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = scope, task,
                roots = new { state, staging = "stage", inputs = new[] { "input" } },
                policy = new { pipeline = "BLENDER", styleSha256 = new string('a', 64), engine = new
                {
                    effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('b', 64),
                    registrySha256 = new string('c', 64)
                } },
                tools = new[] { new { path = tool, sha256 = toolHash } },
                references = new[] { Ref(original, "input"), Ref(selected, "input"), Ref(authorization, "consent"), Ref(request, "input") },
                budgets = new { timeoutSeconds = 30, maxLogBytes = 8192 }
            });
            var context = HostExecutionContext.Load(scope, contextRef.Path);
            var attempt = state + "/attempts/" + substitutedFile;
            var sink = paths.Resolve(attempt + "/decoded-timestamps.txt");
            var substitutedDecoder = new SubstitutedDecoder(substitutedFile);
            IPreparedCaptureDecoder decoder = substitutedFile == "timestamp-sink"
                ? new FfmpegPreparedCapture(context, () => File.WriteAllText(sink, "A concurrent file owns this name."))
                : substitutedDecoder;
            var service = new PerformanceService(new Workspace(scope, context), context, new string('d', 64),
                null!, null!, null!, null, decoder);
            var rejection = false;
            try { service.Execute(operation, request.Path, default).GetAwaiter().GetResult(); }
            catch (IOException) when (substitutedFile == "timestamp-sink")
            {
                rejection = File.ReadAllText(sink) == "A concurrent file owns this name."
                    && !File.Exists(paths.Resolve(attempt + "/decode.log"));
            }
            catch (InvalidOperationException error) when (substitutedDecoder.Ran &&
                error.Message.Contains("captured decoder bytes", StringComparison.Ordinal))
            {
                rejection = true;
            }
            check(rejection && File.Exists(paths.Resolve(attempt + "/request-receipt.json"))
                && !File.Exists(paths.Resolve(attempt + "/completed.json"))
                && !File.Exists(paths.Resolve(attempt + "/capture.npy")),
                substitutedFile == "timestamp-sink" ? "timestamp sink inserted during source preparation stays untouched and prevents launch" :
                    $"same-length decoded {substitutedFile} replacement cannot complete the protected capture attempt");
            File.Delete(paths.Resolve(requestName));
        }

        static object Ref(FileIdentity reference, string kind) => new { reference.Path, reference.Sha256, kind };
    }

    sealed class SubstitutedDecoder(string substitutedFile) : IPreparedCaptureDecoder
    {
        internal bool Ran { get; private set; }

        public Task<PreparedCaptureDecoded> Decode(PreparedCaptureDecode request, CancellationToken cancellation)
        {
            Ran = true;
            request.BeforeDecoderStart!();
            File.WriteAllBytes(request.Pixels, new byte[12]);
            File.WriteAllText(request.Timestamps, "0 0 0 1/1000 12\n");
            var result = new PreparedCaptureDecoded(Workspace.Hash(request.Pixels), Workspace.Hash(request.Timestamps));
            var target = substitutedFile == "rgb" ? request.Pixels : request.Timestamps;
            File.Move(target, target + ".intact");
            File.WriteAllBytes(target, substitutedFile == "rgb" ? Enumerable.Repeat((byte)1, 12).ToArray() :
                Encoding.ASCII.GetBytes("0 0 1 1/1000 12\n"));
            return Task.FromResult(result);
        }
    }

    static JsonSerializerOptions WorkspaceJson() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
}
