using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

internal sealed record ContactTimingAnnotations(string SchemaVersion, FileIdentity Package, FileIdentity Probes,
    string Clip, Clock Clock, VisualContactEvent[] Events);

public sealed partial class PerformanceService
{
    const string ContactTimingAnnotationSchema = "bubo-performance-contact-timing-annotations/v1";
    const string ContactTimingSchema = "bubo-performance-contact-timing/v1";

    object ScoreContactTiming(PerformanceRequest request, Manifest manifest, Inputs inputs, Curves curves,
        CancellationToken cancellation)
    {
        var manifestRef = request.Manifest!;
        var selection = request.ContactTiming!;
        var store = directoryMover as IPreparedCaptureCompletionStore
            ?? throw new InvalidOperationException("This platform does not support protected contact timing receipt publication.");
        CheckContactReportPath(manifest, selection.Report);
        var annotations = Registered<ContactTimingAnnotations>(selection.Annotations, "input", 65_536);
        var baked = ReadBakeReceipt(manifest, request.BakeReceipt);
        if (annotations.SchemaVersion != ContactTimingAnnotationSchema || annotations.Package != baked.Value.Package
            || annotations.Probes != selection.Probes || annotations.Clip != Clip || annotations.Clock != curves.Clock
            || annotations.Events is not { Length: >= 1 and <= ContactTiming.MaximumEvents } || annotations.Events.Any(e => e is null))
            throw new InvalidOperationException("Visual timing annotations must bind the exact package, probes, clip and master clock.");

        VerifyBakeEvidence(manifestRef, manifest, inputs, curves, baked, cancellation);
        var (glb, bindings) = ContactArtifacts(baked.Value);
        var clock = JsonNode.Parse(PerformanceJson.Encode(curves.Clock));
        var probes = Registered<JsonObject>(selection.Probes, "input", 1_048_576);
        CheckContactProbes(probes, glb, clock);
        var report = Registered<JsonObject>(selection.Report, "input", 2_097_152);
        var (observations, _, _) = CheckContactReport(report, selection.Probes, glb, bindings, baked.Value.Curves, clock);
        var windows = TimingWindows(probes, annotations.Events);
        var frames = report["metrics"]?["frames"]?.GetValue<int>() ?? 0;
        var samples = TimingSamples(observations, windows, curves.Clock, frames);
        var metrics = ContactTiming.Score(curves.Clock, annotations.Events, windows, samples);

        var directory = manifest.Directory + "/contact-timing/" + Guid.NewGuid().ToString("N");
        var privateDirectory = workspace.ResolveWrite(directory);
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(privateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(privateDirectory);
        var receipt = PerformanceJson.Encode(new
        {
            schemaVersion = ContactTimingSchema, manifest = manifestRef, bakeReceipt = baked.Identity,
            package = baked.Value.Package, glb, clip = Clip, clock = curves.Clock,
            contactReport = selection.Report, selection.Probes, selection.Annotations,
            limits = new { ContactTiming.MedianMinimumEvents, ContactTiming.P95MinimumEvents,
                ContactTiming.MedianLimitMs, ContactTiming.P95LimitMs },
            metrics
        }, indented: false);
        var evidence = PublishContactTiming(workspace, directory, store, receipt,
            () => VerifyBakeEvidence(manifestRef, manifest, inputs, curves, ReadBakeReceipt(manifest, baked.Identity), cancellation), cancellation);
        return new { manifest = manifestRef, mode = manifest.Mode, stage = "contact-timing-scored", package = baked.Value.Package,
            bakeReceipt = baked.Identity, glb, contactReport = selection.Report, selection.Probes, selection.Annotations, evidence,
            metrics.Passed, metrics.MatchedEvents, metrics.MissedEvents, metrics.AmbiguousEvents };
    }

    internal static FileIdentity PublishContactTiming(Workspace workspace, string directory, IPreparedCaptureCompletionStore store,
        byte[] receipt, Action verify, CancellationToken cancellation) =>
        PreparedCaptureCompletion.Publish(workspace, directory, store, receipt, verify, static () => { }, static () => { }, cancellation);

    static void CheckContactReportPath(Manifest manifest, FileIdentity reference)
    {
        PerformanceJson.ValidateIdentity(reference);
        var prefix = manifest.Directory + "/contact-qa/";
        const string suffix = "/contact-qa/contact-qa.json";
        var path = reference.Path;
        if (path.Length != prefix.Length + 32 + suffix.Length || !path.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(path.AsSpan(prefix.Length, 32), "N", out var attempt)
            || path != prefix + attempt.ToString("N") + suffix)
            throw new InvalidOperationException("Contact timing requires the retained contact QA report in this exact performance version.");
    }

    internal static LipContactWindow[] TimingWindows(JsonObject spec, IReadOnlyList<VisualContactEvent> events)
    {
        var probes = ContactEntries(spec, "probes", 32);
        var windows = ContactEntries(spec, "windows", 48);
        var selected = events.Select(e => (e.Window, e.Probe)).Distinct();
        return selected.Select(key =>
        {
            if (key.Window is null || key.Probe is null || !windows.TryGetValue(key.Window, out var window)
                || !probes.TryGetValue(key.Probe, out var probe) || Text(probe, "kind") != "lip-contact"
                || window["probes"] is not JsonArray windowProbes || windowProbes.Count is < 1 or > 32
                || !windowProbes.Any(item => item?.GetValue<string>() == key.Probe)
                || probe["maximumGap"] is not JsonValue gap || !gap.TryGetValue<double>(out var maximumGap))
                throw new InvalidOperationException("A timing event requires an admitted lip-contact probe inside its selected search window.");
            return new LipContactWindow(key.Window, key.Probe, PhysicalContactPair(probe), ContactTick(window, "startTick"),
                ContactTick(window, "endTick"), ContactTick(window, "stepTicks"), maximumGap);
        }).ToArray();
    }

    static string PhysicalContactPair(JsonObject probe)
    {
        var first = PhysicalContactPoint(probe["first"] as JsonObject);
        var second = PhysicalContactPoint(probe["second"] as JsonObject);
        var points = new[] { first, second };
        Array.Sort(points, StringComparer.Ordinal);
        return PerformanceJson.Hash(PerformanceJson.Encode(points));
    }

    static string PhysicalContactPoint(JsonObject? point)
    {
        if (point?["mesh"] is not JsonObject mesh || mesh["node"]?.GetValue<int>() is not (>= 0 and < 4096)
            || point["vertices"] is not JsonArray { Count: 3 } vertices || point["weights"] is not JsonArray { Count: 3 } weights)
            throw new InvalidOperationException("A measured lip-contact point requires an exact mesh vertex basis.");
        var terms = new (int Vertex, BigInteger Weight)[3];
        for (var index = 0; index < terms.Length; index++)
        {
            if (vertices[index]?.GetValue<int>() is not int vertex || vertex is < 0 or >= 100_000
                || weights[index]?.GetValue<double>() is not double weight || !double.IsFinite(weight) || weight is < 0 or > 1)
                throw new InvalidOperationException("A measured lip-contact point has an invalid vertex or barycentric weight.");
            terms[index] = (vertex, ExactWeight(weight));
        }
        Array.Sort(terms, (a, b) => a.Vertex.CompareTo(b.Vertex));
        var sum = terms[0].Weight + terms[1].Weight + terms[2].Weight;
        if (terms[0].Vertex == terms[1].Vertex || terms[1].Vertex == terms[2].Vertex || Math.Abs(RoundedWeightSum(sum) - 1) > 1e-8)
            throw new InvalidOperationException("A measured lip-contact point needs distinct vertices and normalized barycentric weights.");
        var divisor = BigInteger.GreatestCommonDivisor(terms[0].Weight, BigInteger.GreatestCommonDivisor(terms[1].Weight, terms[2].Weight));
        var basis = terms.Where(term => !term.Weight.IsZero).Select(term =>
            new { term.Vertex, Weight = (term.Weight / divisor).ToString(CultureInfo.InvariantCulture) }).ToArray();
        return PerformanceJson.Hash(PerformanceJson.Encode(new { node = mesh["node"]!.GetValue<int>(), basis }));
    }

    // Blender reads JSON weights as binary64. Express those exact values in binary64 subnormal units.
    static BigInteger ExactWeight(double weight)
    {
        const ulong leadingBit = 1UL << 52;
        var bits = BitConverter.DoubleToUInt64Bits(weight);
        var exponent = (int)((bits >> 52) & 0x7ff);
        var fraction = bits & (leadingBit - 1);
        return exponent == 0 ? fraction : new BigInteger(fraction | leadingBit) << (exponent - 1);
    }

    // Match math.fsum by rounding the exact, nonnegative sum once, with binary64 ties to even.
    static double RoundedWeightSum(BigInteger sum)
    {
        const int binary64Precision = 53;
        const int subnormalExponent = -1074;
        var shift = Math.Max(0, (int)sum.GetBitLength() - binary64Precision);
        var significand = sum >> shift;
        if (shift > 0)
        {
            var remainder = sum - (significand << shift);
            var halfway = BigInteger.One << (shift - 1);
            if (remainder > halfway || remainder == halfway && !significand.IsEven) significand++;
        }
        return Math.ScaleB((double)significand, shift + subnormalExponent);
    }

    static LipContactSample[] TimingSamples(JsonArray observations, IReadOnlyList<LipContactWindow> windows, Clock clock, int frames)
    {
        var selected = windows.Select(window => (window.Id, window.Probe)).ToHashSet();
        var samples = new List<LipContactSample>();
        var ticks = new HashSet<Tick>();
        var observed = new HashSet<(string Window, string Probe, Tick Tick)>();
        foreach (var observation in observations)
        {
            if (observation is not JsonObject item)
                throw new InvalidOperationException("Contact timing requires typed observations from the retained report.");
            var window = Text(item, "window");
            var probe = Text(item, "probe");
            var tick = ContactTick(item, "tick");
            if (tick.Value > clock.Length.Value || !observed.Add((window, probe, tick)))
                throw new InvalidOperationException("The retained contact observations contain duplicate or out-of-range ticks.");
            ticks.Add(tick);
            if (!selected.Contains((window, probe))) continue;
            if (Text(item, "kind") != "lip-contact" || item["minimum"]?.GetValue<double>() != 0
                || item["value"] is not JsonValue distance || !distance.TryGetValue<double>(out var gap)
                || item["maximum"] is not JsonValue limit || !limit.TryGetValue<double>(out var maximum)
                || item["passed"] is not JsonValue state || !state.TryGetValue<bool>(out var contact))
                throw new InvalidOperationException("The retained contact report does not carry a verified lip-contact sample.");
            samples.Add(new(window, probe, tick, gap, maximum, contact));
        }
        if (frames != ticks.Count || frames is < 1 or > ContactTiming.MaximumTicksPerWindow)
            throw new InvalidOperationException("The retained contact report has an inconsistent sampled frame inventory.");
        return samples.ToArray();
    }

    static Dictionary<string, JsonObject> ContactEntries(JsonObject spec, string key, int limit)
    {
        if (spec[key] is not JsonArray entries || entries.Count < 1 || entries.Count > limit)
            throw new InvalidOperationException("The contact specification exceeded its bounded probe or window inventory.");
        var indexed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry is not JsonObject item || !indexed.TryAdd(Text(item, "id"), item))
                throw new InvalidOperationException("The contact specification contains an invalid or duplicate probe or window.");
        return indexed;
    }

    static Tick ContactTick(JsonObject value, string key)
    {
        var text = Text(value, key);
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var tick)
            || tick.ToString(CultureInfo.InvariantCulture) != text)
            throw new InvalidOperationException("Contact timing requires exact nonnegative decimal sample ticks.");
        return new(tick);
    }
}
