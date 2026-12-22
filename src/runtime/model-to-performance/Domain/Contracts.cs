using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bubo.Performance.Domain;

[JsonConverter(typeof(TickConverter))]
public readonly record struct Tick(long Value);

public sealed class TickConverter : JsonConverter<Tick>
{
    public override Tick Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("A tick must be an exact decimal string.");
        var input = reader.GetString();
        if (input is null || input.Length is < 1 or > 20
            || !long.TryParse(input, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            || input != value.ToString(CultureInfo.InvariantCulture))
            throw new JsonException("A tick must be a canonical signed 64-bit decimal string.");
        return new Tick(value);
    }

    public override void Write(Utf8JsonWriter writer, Tick value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value.ToString(CultureInfo.InvariantCulture));
}

public sealed record FileIdentity(string Path, string Sha256);
public sealed record Clock(int Rate, Tick Length);
public sealed record FrameRate(int Numerator, int Denominator);
public sealed record Target(string Kind, string Object, string Name, double[]? Axis = null);
public sealed record RigChannel(string Id, string Region, Target Target, double Neutral,
    double Minimum, double Maximum, double Gain = 1);
public sealed record Rig(string SchemaVersion, string RigFingerprint, RigChannel[] Channels);
public sealed record TrackKey(Tick Tick, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Value);
public sealed record TrackChannel(string Id, double Neutral, TrackKey[] Keys);
public sealed record Track(string SchemaVersion, string Kind, Clock Clock, TrackChannel[] Channels);
public sealed record TimeAnchor(Tick DestinationTick, Tick SourceTick);
public sealed record SourceBinding(FileIdentity Track, TimeAnchor[]? TimeMap = null, FileIdentity? Authorization = null);
public sealed record ExpressionResidualRule(string Channel, string ClosureChannel, string ExpressionSource,
    double MaximumResidual, double ClosureThreshold);
public sealed record ExpressionResidualProfile(string SchemaVersion, ExpressionResidualRule[] Rules);
public sealed record Recipe(string SchemaVersion, string Mode, FileIdentity Rig, Clock Clock,
    FrameRate FrameRate, SourceBinding[] Sources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExpressionResidualProfile? ExpressionResidual = null);
public sealed record CurveKey(Tick Tick, double Value);
public sealed record CurveChannel(string Id, Target Target, double Neutral, CurveKey[] Keys);
public sealed record Curves(string SchemaVersion, string RigFingerprint, Clock Clock, CurveChannel[] Channels);
public sealed record LoadedSource(Track Track, TimeAnchor[]? TimeMap);

/// <summary>A host-admitted exact private input grant. Authoring never manufactures a grant.</summary>
public sealed record InputAuthorization(string SchemaVersion, string Task, string Purpose, string Scope,
    FileIdentity Source, DateTimeOffset ExpiresAt, bool Authorized);
