using System.Numerics;

namespace Bubo.Performance.Domain;

internal readonly record struct SourcePosition(long Tick, double Fraction = 0);

public static class Timeline
{
    public const int MaximumSamples = 250_000;

    public static long Round(BigInteger numerator, BigInteger denominator)
    {
        if (denominator <= 0) throw new InvalidOperationException("Clock denominator must be positive.");
        var quotient = BigInteger.DivRem(BigInteger.Abs(numerator), denominator, out var remainder);
        if (remainder * 2 >= denominator) quotient++;
        return checked((long)(numerator.Sign < 0 ? -quotient : quotient));
    }

    public static long Convert(long tick, int sourceRate, int destinationRate)
    {
        ValidateRate(sourceRate);
        ValidateRate(destinationRate);
        return Round((BigInteger)tick * destinationRate, sourceRate);
    }

    public static IEnumerable<long> Samples(Clock clock, FrameRate rate)
    {
        ValidateClock(clock);
        if (rate is null || rate.Numerator is < 1 or > 240_000 || rate.Denominator is < 1 or > 1001
            || (long)rate.Numerator > Math.Min(clock.Rate, 240) * (long)rate.Denominator)
            throw new InvalidOperationException("Frame rate must be positive, at most 240 Hz, and fit the master clock.");
        var step = (long)clock.Rate * rate.Denominator;
        if ((BigInteger)clock.Length.Value * rate.Numerator > (BigInteger)(MaximumSamples - 1) * step)
            throw new InvalidOperationException("The performance exceeds its bounded frame count.");
        for (var frame = 0; ; frame++)
        {
            var position = Round((BigInteger)frame * step, rate.Numerator);
            if (position >= clock.Length.Value) break;
            yield return position;
        }
        yield return clock.Length.Value;
    }

    public static void ValidateClock(Clock clock)
    {
        if (clock is null) throw new InvalidOperationException("A declared clock is required.");
        ValidateRate(clock.Rate);
        if (clock.Length.Value < 1 || clock.Length.Value > (long)clock.Rate * 3600)
            throw new InvalidOperationException("A performance duration must be positive and at most one hour.");
    }

    static void ValidateRate(int rate)
    {
        if (rate is < 1 or > 1_000_000_000)
            throw new InvalidOperationException("Clock ticks per second are outside the supported range.");
    }

    public static void ValidateMap(Clock destination, Clock source, TimeAnchor[]? anchors)
    {
        if (anchors is null)
        {
            if ((BigInteger)destination.Length.Value * source.Rate != (BigInteger)source.Length.Value * destination.Rate)
                throw new InvalidOperationException("A source of a different duration needs explicit retime anchors.");
            return;
        }
        if (anchors.Length is < 2 or > 4096 || anchors.Any(anchor => anchor is null)
            || anchors[0].DestinationTick.Value != 0 || anchors[^1].DestinationTick.Value != destination.Length.Value)
            throw new InvalidOperationException("Retime anchors must cover both destination endpoints.");
        for (var i = 0; i < anchors.Length; i++)
        {
            var at = anchors[i];
            if (at.SourceTick.Value < 0 || at.SourceTick.Value > source.Length.Value)
                throw new InvalidOperationException("Retime source anchor is outside its playable interval.");
            if (i == 0) continue;
            var previous = anchors[i - 1];
            if (at.DestinationTick.Value <= previous.DestinationTick.Value || at.SourceTick.Value <= previous.SourceTick.Value)
                throw new InvalidOperationException("Retime anchors must be strictly increasing in both clocks.");
            var input = (BigInteger)(at.SourceTick.Value - previous.SourceTick.Value) * destination.Rate;
            var output = (BigInteger)(at.DestinationTick.Value - previous.DestinationTick.Value) * source.Rate;
            if (input * 4 < output || input > output * 4)
                throw new InvalidOperationException("The retime ratio must stay between 1/4 and 4.");
        }
    }

    internal static SourcePosition Map(long tick, Clock destination, Clock source, TimeAnchor[]? anchors)
    {
        if (anchors is null) return FractionalPosition(0, (Int128)tick * source.Rate, destination.Rate);
        var left = 0;
        var right = anchors.Length - 1;
        while (right - left > 1)
        {
            var mid = (left + right) / 2;
            if (anchors[mid].DestinationTick.Value <= tick) left = mid;
            else right = mid;
        }
        var a = anchors[left];
        var b = anchors[right];
        return FractionalPosition(a.SourceTick.Value, (Int128)(tick - a.DestinationTick.Value)
            * (b.SourceTick.Value - a.SourceTick.Value), b.DestinationTick.Value - a.DestinationTick.Value);
    }

    static SourcePosition FractionalPosition(long start, Int128 numerator, long denominator)
    {
        var (whole, remainder) = Int128.DivRem(numerator, denominator);
        return new SourcePosition(checked(start + (long)whole), (double)remainder / denominator);
    }
}
