using System.Text.RegularExpressions;

namespace Bubo.Performance.Domain;

public sealed record CalibrationPeak(string Channel, double Value);
public sealed record CalibrationPair(string Id, string[] Channels);
public sealed record CalibrationPose(string Id, string Kind, Tick StartTick, Tick HoldStartTick, Tick HoldEndTick,
    Tick EndTick, CalibrationPeak[] Controls);
public sealed record CompiledCalibration(Curves Curves, CalibrationPose[] Poses);

public static partial class Calibration
{
    public const int MaximumPeaks = 16;
    public const int MaximumPairs = 16;
    const int SampleRate = 24_000;
    const int TicksPerFrame = 400;
    const int RampFrames = 8;
    const int PoseFrames = 3 * RampFrames;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PairId();

    public static CompiledCalibration Compile(Rig rig, CalibrationPeak[] peaks, CalibrationPair[] pairs)
    {
        var channels = Mixer.ValidateRig(rig);
        if (peaks is not { Length: >= 1 and <= MaximumPeaks } || pairs is not { Length: <= MaximumPairs })
            throw new InvalidOperationException("Calibration requires one to sixteen isolated peaks and at most sixteen declared pairs.");
        var values = new Dictionary<string, CalibrationPeak>(StringComparer.Ordinal);
        foreach (var peak in peaks)
        {
            if (peak?.Channel is null || !channels.TryGetValue(peak.Channel, out var channel)
                || !double.IsFinite(peak.Value) || peak.Value < channel.Minimum || peak.Value > channel.Maximum
                || peak.Value == channel.Neutral || !values.TryAdd(peak.Channel, peak))
                throw new InvalidOperationException("Calibration peaks require unique mapped controls and non-neutral values within the inspected range.");
        }

        var poses = new List<CalibrationPose> { Pose("neutral", "neutral", 0, []) };
        foreach (var peak in peaks)
            poses.Add(Pose("peak/" + peak.Channel, "isolated-peak", poses.Count, [peak]));
        var pairIds = new HashSet<string>(StringComparer.Ordinal);
        var pairControls = new HashSet<(string, string)>();
        foreach (var pair in pairs)
        {
            if (pair?.Id is null || !PairId().IsMatch(pair.Id) || !pairIds.Add(pair.Id)
                || pair.Channels is not [string left, string right] || left == right
                || !values.TryGetValue(left, out var first) || !values.TryGetValue(right, out var second)
                || !pairControls.Add(string.CompareOrdinal(left, right) < 0 ? (left, right) : (right, left)))
                throw new InvalidOperationException("Calibration pairs require a unique ID and two different, explicitly declared isolated controls.");
            poses.Add(Pose("pair/" + pair.Id, "pair", poses.Count, [first, second]));
        }

        var clock = new Clock(SampleRate, poses[^1].EndTick);
        var curves = peaks.Select(peak => Curve(channels[peak.Channel], poses)).ToArray();
        return new(new Curves("bubo-performance-curves/v1", rig.RigFingerprint, clock, curves), [.. poses]);
    }

    static CalibrationPose Pose(string id, string kind, int index, CalibrationPeak[] controls)
    {
        var first = index * PoseFrames * TicksPerFrame;
        return new(id, kind, new Tick(first), new Tick(first + RampFrames * TicksPerFrame),
            new Tick(first + 2 * RampFrames * TicksPerFrame), new Tick(first + PoseFrames * TicksPerFrame), controls);
    }

    static CurveChannel Curve(RigChannel channel, List<CalibrationPose> poses)
    {
        var keys = new List<CurveKey>(poses.Count * PoseFrames + 1) { new(new Tick(0), channel.Neutral) };
        foreach (var pose in poses)
        {
            var peak = Array.Find(pose.Controls, item => item.Channel == channel.Id)?.Value ?? channel.Neutral;
            for (var frame = 1; frame <= PoseFrames; frame++)
            {
                var framesFromNeutral = Math.Min(frame, PoseFrames - frame);
                var value = framesFromNeutral >= RampFrames ? peak
                    : framesFromNeutral == 0 ? channel.Neutral
                    : channel.Neutral + (peak - channel.Neutral) * ((double)framesFromNeutral / RampFrames);
                keys.Add(new(new Tick(pose.StartTick.Value + frame * TicksPerFrame), value));
            }
        }
        return new(channel.Id, channel.Target, channel.Neutral, [.. keys]);
    }
}
