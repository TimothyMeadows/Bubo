using System.Security.Cryptography;
using Bubo.Performance.Application;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Infrastructure;

public sealed class FfmpegPreparedCapture : IPreparedCaptureDecoder
{
    readonly HostExecutionContext context;
    readonly Action? inputPrepared;
    readonly Action? duringImageRevalidation;

    public FfmpegPreparedCapture(HostExecutionContext context) : this(context, null) { }

    internal FfmpegPreparedCapture(HostExecutionContext context, Action? inputPrepared, Action? duringImageRevalidation = null)
    {
        this.context = context;
        this.inputPrepared = inputPrepared;
        this.duringImageRevalidation = duringImageRevalidation;
    }

    public async Task<PreparedCaptureDecoded> Decode(PreparedCaptureDecode request, CancellationToken cancellation)
    {
        var byteCeiling = RawByteCeiling(request);
        var beforeStart = request.BeforeDecoderStart
            ?? throw new InvalidOperationException("Capture decoding requires a current protected launch gate.");
        var executableHash = request.ExecutableSha256
            ?? throw new InvalidOperationException("Capture decoding requires an exact registered decoder image.");
        context.EnsureReadAllowed(request.Source);
        foreach (var output in new[] { request.Pixels, request.Timestamps, request.Log })
        {
            context.EnsureWriteAllowed(output);
            if (File.Exists(output) || Directory.Exists(output))
                throw new InvalidOperationException("Capture decoding requires fresh private evidence paths.");
        }
        var directory = Path.GetDirectoryName(request.Pixels)!;
        using var source = await PreparedCaptureSource.Pin(request, cancellation);
        inputPrepared?.Invoke();
        using var executable = await PreparedCaptureSource.PinExecutable(request.Ffmpeg, executableHash, cancellation, duringImageRevalidation);
        await using var timestamps = NativePerformanceDirectoryMover.CreatePhysicalOutputFile(context.ResolveWritePath(request.Timestamps));
        await using var pixels = NativePerformanceDirectoryMover.CreatePhysicalOutputFile(context.ResolveWritePath(request.Pixels));
        using var hash = SHA256.Create();
        await using var hashedPixels = new CryptoStream(pixels, hash, CryptoStreamMode.Write, leaveOpen: true);
        var process = new HostNativeProcess(context, new NativeProcess());
        var records = new CaptureDecoderRecords(request.MaximumFrames, checked(request.Width * request.Height * 3));
        var transfer = await process.RunWithIo(request.Ffmpeg, Arguments(request, source.Address), directory, request.Log,
            Math.Min(900, context.TimeoutSeconds), executable, new NativeProcessIo(source.StandardInput, hashedPixels, byteCeiling, beforeStart)
            { ObserveStandardError = records.Accept },
            cancellation, Math.Min(2_097_152, context.MaxLogBytes),
            new Dictionary<string, string> { ["AV_LOG_FORCE_NOCOLOR"] = "1", ["FFREPORT"] = null!, ["TMPDIR"] = directory });
        var trace = records.Complete();
        await hashedPixels.FlushFinalBlockAsync(cancellation);
        if (pixels.Length != byteCeiling)
            throw new InvalidOperationException("FFmpeg decoded fewer or more frames than the authorized capture selection.");
        if (!transfer.InputTransferredCompletely)
            throw new InvalidOperationException("FFmpeg closed the protected input before receiving all approved bytes.");
        await timestamps.WriteAsync(trace, cancellation);
        timestamps.Flush(flushToDisk: true);
        pixels.Flush(flushToDisk: true);
        return new(Convert.ToHexStringLower(hash.Hash!), Convert.ToHexStringLower(SHA256.HashData(trace)));
    }

    internal static long RawByteCeiling(PreparedCaptureDecode request)
    {
        if (request.Width is < 2 or > 4096 || request.Height is < 2 or > 4096 || request.VideoStream is < 0 or > 63
            || request.MaximumFrames is < 1 or > PreparedCaptureDecode.FrameLimit)
            throw new InvalidOperationException("The capture decoder selection exceeds its frame or raster bounds.");
        var bytes = (long)request.Width * request.Height * 3 * request.MaximumFrames;
        if (bytes > PreparedCaptureDecode.RgbLimit)
            throw new InvalidOperationException("The capture decoder selection exceeds its raw byte ceiling.");
        return bytes;
    }

    internal static string[] Arguments(PreparedCaptureDecode request, string? address = null)
    {
        _ = RawByteCeiling(request);
        if (request.Format is not ("mov" or "matroska"))
            throw new InvalidOperationException("Unsupported FFmpeg capture demuxer.");
        var source = address ?? request.Source;
        string[] externalReferences = request.Format == "mov" ? ["-use_absolute_path", "0", "-enable_drefs", "0"] : [];
        var frames = FormattableString.Invariant($"{request.MaximumFrames}");
        var scale = FormattableString.Invariant($"scale={request.Width}:{request.Height}:force_original_aspect_ratio=decrease:reset_sar=1:flags=bilinear+accurate_rnd+bitexact");
        var pad = FormattableString.Invariant($"pad={request.Width}:{request.Height}:(ow-iw)/2:(oh-ih)/2:color=black");
        // The single filter graph serializes timestamp and overflow records
        // through FFmpeg's logger. Independent mux statistics writers can
        // interleave partial records even when they target the same pipe.
        const string stamp = "metadata=mode=delete:key=bubo_ts,metadata=mode=add:key=bubo_ts:value=1,"
            + "metadata@bubo_capture_frame=mode=print:key=bubo_ts:value=1";
        var filters = FormattableString.Invariant($"[0:V:{request.VideoStream}]{stamp},split=2[raw][guard];[raw]trim=end_frame={frames},{scale},{pad},format=rgb24[rgb];[guard]select='eq(n,0)+gte(n,{frames})',scale=1:1,format=gray,showinfo@bubo_capture_guard=checksum=0[overflow]");
        return [
            "-hide_banner", "-nostdin", "-n", "-loglevel", "repeat+info", "-nostats", "-xerror", "-copyts", "-max_alloc", "67108864",
            "-filter_complex_threads", "1", "-threads", "1", "-max_pixels", "16777216", "-protocol_whitelist",
            source == "pipe:0" ? "pipe" : "file",
            ..externalReferences,
            "-f", request.Format, "-i", source, "-filter_complex", filters, "-map", "[rgb]",
            "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-fps_mode", "passthrough", "-frames:v", frames,
            "-c:v", "rawvideo", "-threads:v", "1", "-f", "rawvideo", "pipe:1",
            "-map", "[overflow]", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-fps_mode", "passthrough", "-frames:v", "2", "-c:v", "rawvideo", "-threads:v", "1", "-f", "null", "-"
        ];
    }
}
