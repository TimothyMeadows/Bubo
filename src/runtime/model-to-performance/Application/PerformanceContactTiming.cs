using System.Buffers.Binary;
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
        var lipToothSchedule = CheckContactProbes(probes, glb, clock, curves.Clock.Length);
        var report = Registered<JsonObject>(selection.Report, "input", 2_097_152);
        var (observations, _, _) = CheckContactReport(report, selection.Probes, glb, bindings, baked.Value.Curves, clock, lipToothSchedule);
        var reportMetrics = report["metrics"]!.AsObject();
        var motionPoints = reportMetrics["motionPoints"] as JsonObject;
        if (reportMetrics.ContainsKey("motionPoints") && motionPoints is null)
            throw new InvalidOperationException("Invalid imported contact motion inventory.");
        var sampledPoints = reportMetrics["sampledPoints"] as JsonObject;
        if (reportMetrics.ContainsKey("sampledPoints") && (sampledPoints is null || motionPoints is null))
            throw new InvalidOperationException("Invalid sampled contact point inventory.");
        var worldSamples = reportMetrics.ContainsKey("sampledPointSpace");
        var space = reportMetrics["sampledPointSpace"]?.GetValue<string>();
        if (worldSamples && (sampledPoints is null || space is not ("world/v1" or "world/v2" or "world/v3")))
            throw new InvalidOperationException("Invalid sampled contact point coordinate space.");
        var windows = TimingWindows(probes, annotations.Events, ContactSourceRows(baked.Value, cancellation), motionPoints, sampledPoints, worldSamples, space is "world/v2" or "world/v3");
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

    Func<int, int, int>? ContactSourceRows(BakeReceipt bake, CancellationToken cancellation)
    {
        if (bake.MorphGeometry is not { } reference) return null;
        const int maximumRows = 2_000_000;
        var geometry = PerformanceJson.Load<JsonObject>(workspace, reference, 16 * 1024 * 1024, cancellation: cancellation).Value;
        if (Text(geometry, "schemaVersion") != "bubo-performance-morph-geometry/v1"
            || geometry["nodeRows"] is not JsonArray layout || layout.Count is < 1 or > 4096)
            throw new InvalidOperationException("Contact timing requires the verified editable split-vertex layout.");
        var offsets = new Dictionary<int, (int Start, int Count)>();
        var offset = 0;
        foreach (var item in layout)
        {
            if (item is not JsonArray { Count: 2 } pair || pair[0]?.GetValue<int>() is not int node || node is < 0 or >= 4096
                || pair[1]?.GetValue<int>() is not int count || count < 1 || count > maximumRows - offset
                || !offsets.TryAdd(node, (offset, count)))
                throw new InvalidOperationException("Invalid contact split-vertex layout.");
            offset += count;
        }
        var encoded = Text(geometry, "correspondence");
        if (encoded.Length != 4 * ((4 * offset + 2) / 3))
            throw new InvalidOperationException("Contact split-vertex inventory has the wrong encoded length.");
        var rows = Convert.FromBase64String(encoded);
        if (rows.Length != 4 * offset)
            throw new InvalidOperationException("Contact split-vertex inventory has the wrong decoded length.");
        return (node, row) =>
        {
            if (!offsets.TryGetValue(node, out var entry) || row < 0 || row >= entry.Count)
                throw new InvalidOperationException("Contact point does not use a verified imported vertex row.");
            var source = BinaryPrimitives.ReadInt32LittleEndian(rows.AsSpan(4 * (entry.Start + row), 4));
            if (source is < 0 or >= maximumRows) throw new InvalidOperationException("Invalid editable contact vertex identity.");
            return source;
        };
    }

    static Dictionary<string, string> ContactPairs(Dictionary<string, JsonObject> probes, JsonObject? points, bool requireDistinct, bool sampledTeeth = false)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (points is null) return pairs;
        foreach (var (id, probe) in probes)
        {
            var kind = Text(probe, "kind");
            if (kind is not (ContactTiming.LipContactKind or ContactTiming.LipToothContactKind)) continue;
            if (points[id] is not JsonObject endpoints || endpoints.Count != (kind == ContactTiming.LipContactKind || sampledTeeth ? 2 : 1)
                || endpoints["first"] is not JsonValue firstValue || !firstValue.TryGetValue<string>(out var first) || !Mixer.IsDigest(first))
                throw new InvalidOperationException("Contact timing requires exact imported motion evidence for every calibrated contact probe.");
            if (kind == ContactTiming.LipContactKind || sampledTeeth)
            {
                if (endpoints["second"] is not JsonValue secondValue || !secondValue.TryGetValue<string>(out var second)
                    || !Mixer.IsDigest(second) || requireDistinct && first == second)
                    throw new InvalidOperationException("Lip contact requires distinct imported motion at its two endpoints.");
                var pair = new[] { first, second };
                if (kind == ContactTiming.LipContactKind) Array.Sort(pair, StringComparer.Ordinal);
                pairs.Add(id, PerformanceJson.Hash(PerformanceJson.Encode(pair)));
            }
            else
            {
                if (!TryContactMesh(probe["teeth"], out var teeth)) throw new InvalidOperationException("Invalid contact tooth surface.");
                pairs.Add(id, PerformanceJson.Hash(PerformanceJson.Encode(new { first, teeth })));
            }
        }
        if (pairs.Count != points.Count) throw new InvalidOperationException("The imported contact motion inventory is not exact.");
        return pairs;
    }

    internal static LipContactWindow[] TimingWindows(JsonObject spec, IReadOnlyList<VisualContactEvent> events,
        Func<int, int, int>? sourceRow = null, JsonObject? motionPoints = null, JsonObject? sampledPoints = null, bool worldSamples = true, bool sampledTeeth = false)
    {
        var probes = ContactEntries(spec, "probes", 32);
        var motionPairs = ContactPairs(probes, motionPoints, requireDistinct: true);
        var sampledPairs = ContactPairs(probes, sampledPoints, requireDistinct: false, sampledTeeth);
        var windows = ContactEntries(spec, "windows", 48);
        var selected = events.Select(e => (e.Window, e.Probe)).Distinct();
        return selected.Select(key =>
        {
            if (key.Window is null || key.Probe is null || !windows.TryGetValue(key.Window, out var window)
                || !probes.TryGetValue(key.Probe, out var probe)
                || window["probes"] is not JsonArray windowProbes || windowProbes.Count is < 1 or > 32
                || !windowProbes.Any(item => item?.GetValue<string>() == key.Probe))
                throw new InvalidOperationException("A timing event requires an admitted contact probe inside its selected search window.");
            var kind = Text(probe, "kind");
            var (minimum, maximum, pair) = kind switch
            {
                ContactTiming.LipContactKind => (0, ContactValue(probe, "maximumGap"), PhysicalContactPair(probe, sourceRow)),
                ContactTiming.LipToothContactKind => ReadLipToothProbe(probe, sourceRow),
                _ => throw new InvalidOperationException("Contact timing uses lip-contact or lip-tooth-contact probes.")
            };
            // A mesh-node label cannot distinguish coincident trajectories on split lip geometry.
            // Old signed reports establish at most a world-space lip trajectory across tooth labels.
            string? unverifiedScope = null;
            if (sampledPoints is null || !worldSamples || kind == ContactTiming.LipToothContactKind && !sampledTeeth)
            {
                var lip = worldSamples && kind == ContactTiming.LipToothContactKind ? sampledPoints?[key.Probe]?["first"]?.GetValue<string>() : null;
                unverifiedScope = PerformanceJson.Hash(PerformanceJson.Encode(new { kind, lip }));
            }
            return new LipContactWindow(key.Window, key.Probe, pair.Declared, ContactTick(window, "startTick"),
                ContactTick(window, "endTick"), ContactTick(window, "stepTicks"), maximum)
                { Kind = kind, MinimumGap = minimum, EvaluatedPair = pair.Evaluated, MotionPair = motionPairs.GetValueOrDefault(key.Probe),
                    SampledPair = sampledPairs.GetValueOrDefault(key.Probe), UnverifiedMotionScope = unverifiedScope };
        }).ToArray();
    }

    static (double Minimum, double Maximum, (string Declared, string Evaluated) Pair) ReadLipToothProbe(JsonObject probe,
        Func<int, int, int>? sourceRow = null)
    {
        var minimum = ContactValue(probe, "minimumClearance");
        var maximum = ContactValue(probe, "maximumGap");
        if (probe.Count != 6 || !probe.ContainsKey("id") || !probe.ContainsKey("kind")
            || probe["first"] is not JsonObject first || first.Count != 4
            || first["triangle"]?.GetValue<int>() is not (>= 0 and < 200_000)
            || !TryContactMesh(first["mesh"], out var lip) || !TryContactMesh(probe["teeth"], out var teeth) || lip == teeth
            || !ContactTiming.IsValidContactBand(ContactTiming.LipToothContactKind, minimum, maximum))
            throw new InvalidOperationException("Lip-tooth contact requires a calibrated point, a distinct tooth surface and a bounded signed contact band.");
        // The sealed GLB already fixes the surface name and geometry for each exact node.
        string HashPoint(bool evaluated) => PerformanceJson.Hash(PerformanceJson.Encode(new { point = PhysicalContactPoint(first, evaluated, sourceRow), teeth }));
        return (minimum, maximum, (HashPoint(false), HashPoint(true)));
    }

    static bool TryContactMesh(JsonNode? node, out int index)
    {
        index = -1;
        return node is JsonObject { Count: 2 } mesh && mesh["node"] is JsonValue value
            && value.TryGetValue(out index) && index is >= 0 and < 4096
            && mesh["name"] is JsonValue label && label.TryGetValue<string>(out var name)
            && name is { Length: >= 1 and <= 256 } && !name.Any(c => c < ' ');
    }

    static double ContactValue(JsonObject record, string field) =>
        record[field] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
            ? number : throw new InvalidOperationException("Contact evidence requires a finite number for " + field + ".");

    static (string Declared, string Evaluated) PhysicalContactPair(JsonObject probe, Func<int, int, int>? sourceRow = null)
    {
        var firstPoint = probe["first"] as JsonObject;
        var secondPoint = probe["second"] as JsonObject;
        var first = PhysicalContactPoint(firstPoint, sourceRow: sourceRow);
        var second = PhysicalContactPoint(secondPoint, sourceRow: sourceRow);
        var evaluatedFirst = PhysicalContactPoint(firstPoint, evaluated: true, sourceRow: sourceRow);
        var evaluatedSecond = PhysicalContactPoint(secondPoint, evaluated: true, sourceRow: sourceRow);
        if (first == second || evaluatedFirst == evaluatedSecond)
            throw new InvalidOperationException("Lip-contact evidence requires two distinct calibrated lip points.");
        return (HashPair(first, second), HashPair(evaluatedFirst, evaluatedSecond));

        static string HashPair(string left, string right)
        {
            var points = new[] { left, right };
            Array.Sort(points, StringComparer.Ordinal);
            return PerformanceJson.Hash(PerformanceJson.Encode(points));
        }
    }

    static string PhysicalContactPoint(JsonObject? point, bool evaluated = false, Func<int, int, int>? sourceRow = null)
    {
        if (point?["mesh"] is not JsonObject mesh || mesh["node"]?.GetValue<int>() is not int node || node is < 0 or >= 4096
            || point["vertices"] is not JsonArray { Count: 3 } vertices || point["weights"] is not JsonArray { Count: 3 } weights)
            throw new InvalidOperationException("A measured lip-contact point requires an exact mesh vertex basis.");
        var terms = new (int Vertex, BigInteger Weight)[3];
        var sum = BigInteger.Zero;
        for (var index = 0; index < terms.Length; index++)
        {
            if (vertices[index]?.GetValue<int>() is not int vertex || vertex is < 0 or >= 100_000
                || weights[index]?.GetValue<double>() is not double weight || !double.IsFinite(weight) || weight is < 0 or > 1)
                throw new InvalidOperationException("A measured lip-contact point has an invalid vertex or barycentric weight.");
            var exact = ExactWeight(weight);
            sum += exact;
            terms[index] = (vertex, evaluated ? ExactWeight((float)weight) : exact);
        }
        Array.Sort(terms, (a, b) => a.Vertex.CompareTo(b.Vertex));
        if (terms[0].Vertex == terms[1].Vertex || terms[1].Vertex == terms[2].Vertex || Math.Abs(RoundedWeightSum(sum) - 1) > 1e-8)
            throw new InvalidOperationException("A measured lip-contact point needs distinct vertices and normalized barycentric weights.");
        var merged = terms.Where(term => !term.Weight.IsZero).GroupBy(term => sourceRow?.Invoke(node, term.Vertex) ?? term.Vertex)
            .OrderBy(group => group.Key).Select(group => (Vertex: group.Key, Weight: group.Aggregate(BigInteger.Zero, (value, term) => value + term.Weight))).ToArray();
        var divisor = merged.Aggregate(BigInteger.Zero, (value, term) => BigInteger.GreatestCommonDivisor(value, term.Weight));
        var basis = merged.Select(term =>
            new { term.Vertex, Weight = (term.Weight / divisor).ToString(CultureInfo.InvariantCulture) }).ToArray();
        return PerformanceJson.Hash(PerformanceJson.Encode(new { node, basis }));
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

    internal static LipContactSample[] TimingSamples(JsonArray observations, IReadOnlyList<LipContactWindow> windows, Clock clock, int frames)
    {
        var selected = windows.ToDictionary(window => (window.Id, window.Probe));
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
            if (!selected.TryGetValue((window, probe), out var calibration)) continue;
            if (Text(item, "kind") != calibration.Kind || item["passed"] is not JsonValue state || !state.TryGetValue<bool>(out var contact))
                throw new InvalidOperationException("The retained report does not carry a verified contact sample of the selected kind.");
            samples.Add(new LipContactSample(window, probe, tick, ContactValue(item, "value"), ContactValue(item, "maximum"), contact)
                { MinimumGap = ContactValue(item, "minimum") });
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
