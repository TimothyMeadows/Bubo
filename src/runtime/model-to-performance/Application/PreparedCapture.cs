using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed record PrepareCaptureRequest(FileIdentity Original, FileIdentity Selection, FileIdentity Authorization, string Ffmpeg);

internal sealed record CapturePreparationAuthorization(string SchemaVersion, string Task, string Purpose, string Scope,
    FileIdentity Original, FileIdentity Selection, string Performer, string DecoderSha256,
    [property: JsonConverter(typeof(CaptureConsentExpiryConverter))] DateTimeOffset ExpiresAt, bool Authorized);

internal sealed class CaptureConsentExpiryConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var timestamp = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        // System.Text.Json accepts offset-free values as local time. A consent grant must identify one instant.
        var hasZone = timestamp?.EndsWith('Z') == true
            || timestamp is { Length: >= 25 } && (timestamp[^6] is '+' or '-') && timestamp[^3] == ':';
        if (timestamp is not { Length: >= 20 } || timestamp[10] != 'T' || timestamp[16] != ':'
            || !hasZone || !reader.TryGetDateTimeOffset(out var expiry))
            throw new JsonException("Capture consent expiry requires an explicit UTC designator or numeric offset.");
        return expiry;
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

internal sealed record CaptureTimeBase(int Numerator, int Denominator);
internal sealed record CapturePreparationFrame(Tick Pts, string Shot,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double[]? Roi);
internal sealed record CapturePreparationSelection(string SchemaVersion, FileIdentity Original, string Performer,
    int VideoStream, int Width, int Height, CaptureTimeBase Timebase, Tick Origin, Tick Offset, Clock Clock, bool Mirrored,
    CapturePreparationFrame[] Frames);

public sealed record PreparedCaptureDecode(string Ffmpeg, string Source, string Format, int VideoStream, int Width, int Height,
    int MaximumFrames, string Pixels, string Timestamps, string Log)
{
    public const int FrameLimit = 6000;
    public const long RgbLimit = 512L * 1024 * 1024;
    public const int TimestampLimit = 512 * 1024;
    public string? SourceSha256 { get; init; }
    public long SourceBytes { get; init; }
    public string? ExecutableSha256 { get; init; }
    public Action? BeforeDecoderStart { get; init; }
}

public sealed record PreparedCaptureDecoded(string RgbSha256, string TimestampsSha256);

public interface IPreparedCaptureDecoder
{
    Task<PreparedCaptureDecoded> Decode(PreparedCaptureDecode request, CancellationToken cancellation);
}

public sealed partial class PerformanceService
{
    internal const string CaptureSelectionSchema = "bubo-performance-capture-selection/v1";
    internal const string CaptureConsentSchema = "bubo-performance-capture-preparation-consent/v1";
    const long MaximumCaptureInput = 2L * 1024 * 1024 * 1024;
    internal Action<PreparedCaptureCompletion.Checkpoint, string>? CaptureCompletionCheckpoint { get; init; }
    internal Action? CaptureFinalRawVerification { get; init; }

    async Task<object> PrepareCapture(PerformanceRequest request, FileIdentity requestIdentity, CancellationToken cancellation)
    {
        var decoder = captureDecoder ?? throw new InvalidOperationException("No protected capture decoder is configured.");
        var input = request.PrepareCapture!;
        if (context.StateRoot != ".hephaera/.cache/tasks/" + context.TaskId + "/performance-capture")
            throw new InvalidOperationException("Capture preparation requires the current task's private capture state root.");
        var executableName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        if (string.IsNullOrEmpty(input.Ffmpeg) || !Path.IsPathFullyQualified(input.Ffmpeg)
            || !Path.GetFileName(input.Ffmpeg).Equals(executableName,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Select the exact registered FFmpeg executable.");
        var authorization = Registered<CapturePreparationAuthorization>(input.Authorization, "consent", 65_536);
        var decoderHash = context.HashToolFile(input.Ffmpeg);
        if (authorization.SchemaVersion != CaptureConsentSchema || authorization.Task != context.TaskId
            || authorization.Purpose != "model-to-performance" || authorization.Scope != "prepare-gnm-capture"
            || authorization.Original != input.Original || authorization.Selection != input.Selection
            || authorization.DecoderSha256 != decoderHash || !authorization.Authorized)
            throw new InvalidOperationException("Capture preparation consent must authorize the exact clip, performer selection and decoder.");
        using var authority = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        void CheckAuthority()
        {
            authority.Token.ThrowIfCancellationRequested();
            if (authorization.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Capture preparation consent expired.");
        }
        CheckAuthority();
        var remaining = authorization.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Capture preparation consent expired.");
        var timeout = TimeSpan.FromSeconds(Math.Min(900, context.TimeoutSeconds));
        authority.CancelAfter(remaining < timeout ? remaining : timeout);

        var selection = Registered<CapturePreparationSelection>(input.Selection, "input", 2_097_152);
        if (selection.Original != input.Original || selection.Performer != authorization.Performer)
            throw new InvalidOperationException("Capture selection differs from the authorized original or performer.");
        PreparedCaptureLayout.Validate(selection);
        PerformanceJson.ValidateIdentity(input.Original);
        var extension = Path.GetExtension(input.Original.Path).ToLowerInvariant();
        var format = extension switch
        {
            ".mp4" or ".mov" => "mov",
            ".mkv" or ".webm" => "matroska",
            _ => throw new InvalidOperationException("Capture preparation requires a local MP4, MOV, MKV or WebM clip.")
        };
        var original = workspace.Resolve(input.Original.Path);
        var sourceSize = new FileInfo(original).Length;
        if (sourceSize < 1 || sourceSize > MaximumCaptureInput || context.HashReference(input.Original.Path, "input") != input.Original.Sha256)
            throw new InvalidOperationException("Capture input is oversized or differs from the exact admitted clip.");
        CheckAuthority();
        var attempt = context.StateRoot + "/attempts/" + request.RequestId;
        if (OperatingSystem.IsLinux())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(workspace.ResolveWrite(attempt), ownerOnly);
            if (File.GetUnixFileMode(workspace.ResolveWrite(attempt)) != ownerOnly)
                throw new InvalidOperationException("The private capture attempt requires an owner-only directory.");
        }
        using var ownership = workspace.Lock(attempt + "/prepare.lock");
        var requestReceipt = PerformanceJson.Encode(new
        {
            request = requestIdentity, task = context.TaskId, input.Original, input.Selection, input.Authorization,
            decoderSha256 = decoderHash, runtimeBuildSha256 = buildSha256, hostContextSha256 = context.ContextSha256
        });
        var claimed = new FileIdentity(attempt + "/request-receipt.json", PerformanceJson.Hash(requestReceipt));
        PreparedCaptureCompletion.WritePrivate(workspace.ResolveWrite(claimed.Path), requestReceipt);
        var raw = workspace.ResolveWrite(attempt + "/frames.rgb");
        var timestamps = workspace.ResolveWrite(attempt + "/decoded-timestamps.txt");
        void CheckConsent()
        {
            CheckAuthority();
            context.VerifyContextIdentity();
            if (context.HashReference(input.Authorization.Path, "consent") != input.Authorization.Sha256)
                throw new InvalidOperationException("The exact capture consent changed.");
            CheckAuthority();
        }
        void CheckLiveAuthority()
        {
            CheckAuthority();
            context.ValidateFresh();
            CheckConsent();
        }
        void CheckPublicationAuthority()
        {
            CheckAuthority();
            if (context.HashToolFile(input.Ffmpeg) != decoderHash)
                throw new InvalidOperationException("The exact registered FFmpeg executable changed.");
            CheckLiveAuthority();
        }
        var decoded = await decoder.Decode(new PreparedCaptureDecode(input.Ffmpeg, original, format, selection.VideoStream,
            selection.Width, selection.Height, selection.Frames.Length, raw, timestamps, workspace.ResolveWrite(attempt + "/decode.log"))
        {
            SourceSha256 = input.Original.Sha256, SourceBytes = sourceSize, ExecutableSha256 = decoderHash,
            BeforeDecoderStart = CheckLiveAuthority
        }, authority.Token);
        CheckAuthority();
        var pendingRgb = attempt + "/capture.pending.npy";
        var output = PreparedCaptureLayout.Write(selection, workspace.Resolve(attempt + "/frames.rgb"),
            workspace.Resolve(attempt + "/decoded-timestamps.txt"), decoded, workspace.ResolveWrite(pendingRgb), authority.Token);
        var rgb = new FileIdentity(attempt + "/capture.npy", output.Sha256);
        CheckAuthority();
        File.Move(workspace.Resolve(pendingRgb), workspace.ResolveWrite(rgb.Path));
        var timelineBytes = PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-gnm-prepared-timeline/v1", selection.Timebase, selection.Origin, selection.Offset,
            selection.Mirrored, frames = output.Frames
        });
        var timeline = new FileIdentity(attempt + "/timeline.json", PerformanceJson.Hash(timelineBytes));
        PreparedCaptureCompletion.WritePrivate(workspace.ResolveWrite(timeline.Path), timelineBytes);
        var nativeTimeline = new FileIdentity(attempt + "/decoded-timestamps.txt", decoded.TimestampsSha256);
        var published = false;
        void VerifyOutputs()
        {
            PreparedCaptureLayout.VerifyOutput(workspace.Resolve(rgb.Path), output.Bytes, rgb.Sha256, authority.Token);
            PreparedCaptureLayout.VerifyOutput(workspace.Resolve(nativeTimeline.Path), output.TimestampBytes,
                nativeTimeline.Sha256, authority.Token);
            PreparedCaptureLayout.VerifyOutput(workspace.Resolve(attempt + "/frames.rgb"),
                (long)PreparedCaptureLayout.FrameBytes(selection) * output.Frames.Length, decoded.RgbSha256, authority.Token,
                published ? CaptureFinalRawVerification : null);
            PreparedCaptureLayout.VerifyOutput(workspace.Resolve(timeline.Path), timelineBytes.Length, timeline.Sha256, authority.Token);
            PreparedCaptureLayout.VerifyOutput(workspace.Resolve(claimed.Path), requestReceipt.Length, claimed.Sha256, authority.Token);
        }
        var receipt = PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-performance-prepared-capture/v1", claimed, input.Original, input.Selection,
            input.Authorization, selection.Performer, selection.VideoStream, selection.Clock, selection.Width, selection.Height,
            decoderSha256 = decoderHash, decoderProfile = "ffmpeg-rgb24-autorotate-letterbox-pts/v1",
            frameCount = output.Frames.Length, rgb, timeline, nativeTimeline, audioExtracted = false
        });
        var store = directoryMover as IPreparedCaptureCompletionStore
            ?? throw new InvalidOperationException("Protected capture completion requires a native marker store.");
        string[] protectedPaths = [original, workspace.Resolve(input.Selection.Path), workspace.Resolve(requestIdentity.Path),
            workspace.Resolve(input.Authorization.Path), workspace.Resolve(context.ContextPath), input.Ffmpeg,
            workspace.Resolve(rgb.Path), workspace.Resolve(nativeTimeline.Path), raw, workspace.Resolve(timeline.Path), workspace.Resolve(claimed.Path)];
        var evidence = PreparedCaptureCompletion.Publish(workspace, attempt, store, receipt, VerifyOutputs,
            CheckPublicationAuthority, CheckConsent, authority.Token, (phase, path) =>
            {
                if (phase == PreparedCaptureCompletion.Checkpoint.Published) published = true;
                CaptureCompletionCheckpoint?.Invoke(phase, path);
            }, () => store.HoldFiles(protectedPaths));
        return new { operation = request.Operation, stage = "prepared-capture", rgb, timeline, evidence };
    }

}

internal static class PreparedCaptureLayout
{
    internal const int MaximumFrames = PreparedCaptureDecode.FrameLimit;
    internal const long MaximumRgbBytes = PreparedCaptureDecode.RgbLimit;
    internal sealed record Result(CapturePreparationFrame[] Frames, string Sha256, long Bytes, int TimestampBytes);

    internal static int FrameBytes(CapturePreparationSelection selection) => checked(selection.Width * selection.Height * 3);

    internal static void Validate(CapturePreparationSelection selection)
    {
        if (selection.SchemaVersion != PerformanceService.CaptureSelectionSchema
            || !PerformanceRequests.Id().IsMatch(selection.Performer ?? "") || selection.VideoStream is < 0 or > 63
            || selection.Width is < 2 or > 4096 || selection.Height is < 2 or > 4096
            || selection.Frames is null || selection.Frames.Length is < 1 or > MaximumFrames
            || (long)FrameBytes(selection) * selection.Frames.Length > MaximumRgbBytes)
            throw new InvalidOperationException("Capture requires bounded RGB dimensions and one selected performer.");
        var timebase = selection.Timebase;
        if (timebase is null || timebase.Numerator is < 1 or > 1_000_000_000
            || timebase.Denominator < timebase.Numerator || timebase.Denominator > 1_000_000_000)
            throw new InvalidOperationException("Capture requires one positive bounded decoded presentation time base.");
        Timeline.ValidateClock(selection.Clock);
        var shots = new HashSet<string>(StringComparer.Ordinal);
        string? priorShot = null;
        long priorTick = -1;
        var visible = false;
        foreach (var frame in selection.Frames.OrderBy(row => row?.Pts.Value))
        {
            if (frame is null || !Mixer.IsSemanticId(frame.Shot))
                throw new InvalidOperationException("Every capture position requires a declared shot and an explicit ROI or loss.");
            var tick = checked(Timeline.Round(((BigInteger)frame.Pts.Value - selection.Origin.Value) * timebase.Numerator
                * selection.Clock.Rate, timebase.Denominator) + selection.Offset.Value);
            if (tick <= priorTick || tick >= selection.Clock.Length.Value)
                throw new InvalidOperationException("Capture PTS repeat, collapse or leave the playable clock.");
            priorTick = tick;
            if (frame.Shot != priorShot && !shots.Add(frame.Shot))
                throw new InvalidOperationException("A closed capture shot cannot resume after a cut.");
            priorShot = frame.Shot;
            if (frame.Roi is not { } roi) continue;
            if (roi.Length != 4 || roi.Any(number => !double.IsFinite(number)) || roi[0] < 0 || roi[1] < 0
                || roi[2] > selection.Width || roi[3] > selection.Height || roi[2] - roi[0] < 2 || roi[3] - roi[1] < 2)
                throw new InvalidOperationException("The selected performer ROI does not fit the prepared raster.");
            visible = true;
        }
        if (!visible) throw new InvalidOperationException("The prepared capture must include the selected performer.");
    }

    internal static Result Write(CapturePreparationSelection selection, string raw, string timestamps,
        PreparedCaptureDecoded decoded, string npy, CancellationToken cancellation, Action<FileStream>? written = null)
    {
        Validate(selection);
        var frameBytes = FrameBytes(selection);
        using var metadata = new FileStream(timestamps, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (metadata.Length is < 1 or > PreparedCaptureDecode.TimestampLimit)
            throw new InvalidOperationException("The FFmpeg frame evidence is missing or oversized.");
        var traceBytes = new byte[(int)metadata.Length];
        metadata.ReadExactly(traceBytes);
        if (metadata.ReadByte() != -1 || Convert.ToHexStringLower(SHA256.HashData(traceBytes)) != decoded.TimestampsSha256)
            throw new InvalidOperationException("The FFmpeg timestamp evidence differs from the captured decoder bytes.");
        using var trace = new StringReader(Encoding.ASCII.GetString(traceBytes));
        var positions = new Dictionary<long, int>();
        var inputFrames = new HashSet<long>();
        var timebase = FormattableString.Invariant($"{selection.Timebase.Numerator}/{selection.Timebase.Denominator}");
        for (string? line; (line = trace.ReadLine()) is not null;)
        {
            cancellation.ThrowIfCancellationRequested();
            var fields = line.Split(' ');
            var index = positions.Count;
            if (index >= selection.Frames.Length || fields.Length != 5 || ReadInteger(fields[0]) != index
                || fields[3] != timebase || ReadInteger(fields[4]) != frameBytes)
                throw new InvalidOperationException("FFmpeg output is not a one-to-one RGB decode with exact input presentation timestamps.");
            var inputId = ReadInteger(fields[1]);
            var pts = ReadInteger(fields[2]);
            if (inputId < 0 || inputId >= selection.Frames.Length || !inputFrames.Add(inputId)
                || pts == long.MaxValue || !positions.TryAdd(pts, index))
                throw new InvalidOperationException("FFmpeg output is not a one-to-one RGB decode with exact input presentation timestamps.");
        }
        var ordered = selection.Frames.OrderBy(frame => frame.Pts.Value).ToArray();
        using var source = new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (positions.Count != ordered.Length || ordered.Any(frame => !positions.ContainsKey(frame.Pts.Value))
            || source.Length != (long)frameBytes * ordered.Length)
            throw new InvalidOperationException("Decoded RGB frames differ from the complete authorized PTS selection.");
        var buffer = new byte[Math.Min(frameBytes, 64 * 1024)];
        using var streamHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var frameHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var frames = new byte[ordered.Length][];
        for (var index = 0; index < frames.Length; index++)
            frames[index] = TransferFrame(source, null, frameBytes, buffer, streamHash, frameHash, cancellation);
        if (source.ReadByte() != -1 || Convert.ToHexStringLower(streamHash.GetHashAndReset()) != decoded.RgbSha256)
            throw new InvalidOperationException("The RGB payload differs from the captured decoder bytes.");

        var header = FormattableString.Invariant($"{{'descr': '|u1', 'fortran_order': False, 'shape': ({ordered.Length}, {selection.Height}, {selection.Width}, 3), }}");
        var padding = (64 - ((10 + header.Length + 1) % 64)) % 64;
        var bytes = Encoding.ASCII.GetBytes(header + new string(' ', padding) + '\n');
        Span<byte> prefix = [0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[8..], (ushort)bytes.Length);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var destination = new FileStream(npy, options);
        destination.Write(prefix);
        destination.Write(bytes);
        streamHash.AppendData(prefix);
        streamHash.AppendData(bytes);
        foreach (var frame in ordered)
        {
            var index = positions[frame.Pts.Value];
            source.Position = (long)index * frameBytes;
            var actual = TransferFrame(source, destination, frameBytes, buffer, streamHash, frameHash, cancellation);
            if (!actual.AsSpan().SequenceEqual(frames[index]))
                throw new InvalidOperationException("An RGB frame changed after verifying the captured decoder bytes.");
        }
        var outputSize = prefix.Length + bytes.Length + (long)frameBytes * frames.Length;
        destination.Flush(flushToDisk: true);
        written?.Invoke(destination);
        return new(ordered, Convert.ToHexStringLower(streamHash.GetHashAndReset()), outputSize, traceBytes.Length);
    }

    static byte[] TransferFrame(FileStream source, FileStream? destination, int frameBytes, byte[] buffer,
        IncrementalHash streamHash, IncrementalHash frameHash, CancellationToken cancellation)
    {
        for (var remaining = frameBytes; remaining > 0;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, remaining);
            var chunk = buffer.AsSpan(0, count);
            source.ReadExactly(chunk);
            streamHash.AppendData(chunk);
            frameHash.AppendData(chunk);
            destination?.Write(chunk);
            remaining -= count;
        }
        return frameHash.GetHashAndReset();
    }

    internal static void VerifyOutput(string path, long bytes, string sha256, CancellationToken cancellation, Action? duringRead = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (ReadDigest(stream, bytes, cancellation, duringRead) != sha256)
            throw new InvalidOperationException("Retained capture output differs from its verified bytes.");
    }

    internal static string ReadDigest(FileStream stream, long bytes, CancellationToken cancellation, Action? duringRead = null)
    {
        if (stream.Length != bytes) throw new InvalidOperationException("Retained capture output has an unexpected length.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (long remaining = bytes; remaining > 0;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = (int)Math.Min(remaining, buffer.Length);
            stream.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
            duringRead?.Invoke();
            duringRead = null;
            remaining -= count;
        }
        if (stream.ReadByte() != -1) throw new InvalidOperationException("Retained capture output grew during verification.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    static long ReadInteger(string input) => long.TryParse(input, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
        && number.ToString(CultureInfo.InvariantCulture) == input ? number
        : throw new InvalidOperationException("FFmpeg timestamp evidence needs canonical integer fields.");
}
