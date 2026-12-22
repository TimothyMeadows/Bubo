using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Bubo.Performance.Application;

namespace Bubo.Performance.Infrastructure;

internal sealed partial class CaptureDecoderRecords(int expectedFrames, int frameBytes)
{
    const int MaximumLineCharacters = 512;
    const string FrameLabel = "[metadata@bubo_capture_frame @ ";
    const string GuardLabel = "[showinfo@bubo_capture_guard @ ";
    readonly StringBuilder current = new(MaximumLineCharacters);
    readonly long[] timestamps = new long[checked(expectedFrames + 1)];
    int frames;
    int guards;
    long firstGuardPts;
    string? timebase;
    bool truncated;

    internal void Accept(string chunk)
    {
        foreach (var value in chunk)
        {
            if (value == '\n')
            {
                if (current.Length > 0 && current[^1] == '\r') current.Length--;
                AcceptLine(current.ToString());
                current.Clear();
                truncated = false;
                continue;
            }
            if (current.Length < MaximumLineCharacters) current.Append(value);
            else truncated = true;
        }
    }

    void AcceptLine(string line)
    {
        if (line.StartsWith(FrameLabel, StringComparison.Ordinal) && line.Contains("] frame:", StringComparison.Ordinal))
        {
            var frame = FrameRecord().Match(line);
            if (truncated || !frame.Success || frames >= timestamps.Length || Number(frame.Groups[1]) != frames)
                throw new InvalidOperationException("FFmpeg emitted an invalid or excessive capture frame record.");
            timestamps[frames++] = Number(frame.Groups[2]);
        }
        else if (line.StartsWith(GuardLabel, StringComparison.Ordinal) && line.Contains("] n:", StringComparison.Ordinal))
        {
            var guard = GuardRecord().Match(line);
            if (truncated || !guard.Success || guards >= 2 || Number(guard.Groups[1]) != guards)
                throw new InvalidOperationException("FFmpeg emitted an invalid capture guard record.");
            if (guards++ == 0) firstGuardPts = Number(guard.Groups[2]);
        }
        else if (line.StartsWith(GuardLabel, StringComparison.Ordinal) && line.Contains("] config in ", StringComparison.Ordinal))
        {
            var clock = ClockRecord().Match(line);
            if (truncated || !clock.Success || timebase is not null
                || Number(clock.Groups[1]) > int.MaxValue || Number(clock.Groups[2]) > int.MaxValue)
                throw new InvalidOperationException("FFmpeg emitted an invalid or changing capture time base.");
            timebase = clock.Groups[1].Value + "/" + clock.Groups[2].Value;
        }
    }

    internal byte[] Complete()
    {
        if (current.Length != 0)
        {
            var tail = current.ToString();
            if (tail.StartsWith(FrameLabel, StringComparison.Ordinal) || tail.StartsWith(GuardLabel, StringComparison.Ordinal))
                throw new InvalidOperationException("FFmpeg emitted an incomplete capture telemetry record.");
        }
        if (guards != 1 || frames != expectedFrames)
            throw new InvalidOperationException("FFmpeg decoded fewer or more frames than the authorized capture selection.");
        if (timebase is null || firstGuardPts != timestamps[0])
            throw new InvalidOperationException("FFmpeg capture timestamp evidence is missing or inconsistent.");

        var trace = new StringBuilder();
        for (var i = 0; i < frames; i++)
        {
            // The source filter records decoder order before splitting into
            // the one-to-one raw raster branch and the sparse overflow branch.
            trace.Append(CultureInfo.InvariantCulture, $"{i} {i} {timestamps[i]} {timebase} {frameBytes}\n");
            if (trace.Length > PreparedCaptureDecode.TimestampLimit)
                throw new InvalidOperationException("FFmpeg timestamp telemetry exceeded its capture byte ceiling.");
        }
        return Encoding.ASCII.GetBytes(trace.ToString());
    }

    static long Number(Group field) => long.TryParse(field.ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
        ? value : throw new InvalidOperationException("FFmpeg capture telemetry integer is out of range.");

    [GeneratedRegex(@"^\[metadata@bubo_capture_frame @ (?:0[xX])?[0-9a-fA-F]+\] frame: *(0|[1-9][0-9]*) +pts: *(-?(?:0|[1-9][0-9]*)) +pts_time:\S+$",
        RegexOptions.CultureInvariant)]
    private static partial Regex FrameRecord();

    [GeneratedRegex(@"^\[showinfo@bubo_capture_guard @ (?:0[xX])?[0-9a-fA-F]+\] n: *([01]) +pts: *(-?(?:0|[1-9][0-9]*)) +pts_time:\S+ +",
        RegexOptions.CultureInvariant)]
    private static partial Regex GuardRecord();

    [GeneratedRegex(@"^\[showinfo@bubo_capture_guard @ (?:0[xX])?[0-9a-fA-F]+\] config in time_base: ([1-9][0-9]*)/([1-9][0-9]*), frame_rate:",
        RegexOptions.CultureInvariant)]
    private static partial Regex ClockRecord();
}
