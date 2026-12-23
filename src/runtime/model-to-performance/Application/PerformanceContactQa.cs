using System.Text.Json.Nodes;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    async Task<object> MeasureContact(PerformanceRequest request, Manifest manifest, Inputs inputs, Curves curves,
        CancellationToken cancellation)
    {
        var manifestRef = request.Manifest!;
        var probes = request.ContactProbes!;
        var spec = Registered<JsonObject>(probes, "input", 1_048_576);
        var baked = ReadBakeReceipt(manifest, request.BakeReceipt);
        VerifyBakeEvidence(manifestRef, manifest, inputs, curves, baked, cancellation);
        var (glb, bindings) = ContactArtifacts(baked.Value);
        var clock = JsonNode.Parse(PerformanceJson.Encode(curves.Clock));
        var lipToothSchedule = CheckContactProbes(spec, glb, clock, curves.Clock.Length);

        var rig = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
        var attempt = manifest.Directory + "/contact-qa/" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(attempt));
        await RunBlender(rig.Value.Blender, attempt, "contact-qa", glb, cancellation, baked.Value.Curves, bindings, probes: probes,
            morphGeometry: baked.Value.MorphGeometry);
        var report = PerformanceJson.Load<JsonObject>(workspace, attempt + "/contact-qa/contact-qa.json", 2_097_152);
        var (_, passed, observedFailures) = CheckContactReport(report.Value, probes, glb, bindings, baked.Value.Curves, clock, lipToothSchedule);
        var retained = ReadBakeReceipt(manifest, request.BakeReceipt);
        VerifyBakeEvidence(manifestRef, manifest, inputs, curves, retained, cancellation);
        return new { manifest = manifestRef, mode = manifest.Mode, stage = "contact-measured", package = baked.Value.Package, bakeReceipt = retained.Identity,
            glb, probes, evidence = report.Identity, passed, failureCount = observedFailures };
    }

    (FileIdentity Glb, FileIdentity Bindings) ContactArtifacts(BakeReceipt baked)
    {
        var package = PerformanceJson.Load<Package>(workspace, baked.Package, 1_048_576).Value;
        var directory = baked.Attempt + "/portable/";
        var glb = new FileIdentity(directory + package.Glb.Path, package.Glb.Sha256);
        var bindings = new FileIdentity(directory + package.Bindings.Path, package.Bindings.Sha256);
        return (glb, bindings);
    }

    static Dictionary<(string Window, string Probe, Tick Tick), (double Minimum, double Maximum)> CheckContactProbes(
        JsonObject spec, FileIdentity glb, JsonNode? clock, Tick length)
    {
        if (Text(spec, "schemaVersion") != "bubo-performance-contact-probes/v1" || ReadReference(spec, "glb") != glb
            || Text(spec, "clip") != Clip || Text(spec, "units") != "meters" || !JsonNode.DeepEquals(spec["clock"], clock))
            throw new InvalidOperationException("Contact probes must bind the exact verified portable GLB, face clip and master clock.");
        foreach (var probe in ContactEntries(spec, "probes", 32).Values)
            if (Text(probe, "kind") == ContactTiming.LipContactKind)
                PhysicalContactPair(probe);
        return LipToothSchedule(spec, length);
    }

    internal static Dictionary<(string Window, string Probe, Tick Tick), (double Minimum, double Maximum)> LipToothSchedule(JsonObject spec, Tick length)
    {
        var schedule = new Dictionary<(string Window, string Probe, Tick Tick), (double Minimum, double Maximum)>();
        if (spec["probes"] is not JsonArray entries || !entries.OfType<JsonObject>().Any(IsLipToothContact)) return schedule;

        var probes = ContactEntries(spec, "probes", 32).Where(entry => IsLipToothContact(entry.Value))
            .ToDictionary(entry => entry.Key, entry => ReadLipToothProbe(entry.Value));
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, window) in ContactEntries(spec, "windows", 48))
        {
            if (window["probes"] is not JsonArray selected || selected.Count is < 1 or > 32)
                throw new InvalidOperationException("A contact window must select bounded calibrated probes.");
            var names = selected.Select(item => item?.GetValue<string>()).OfType<string>().Where(probes.ContainsKey).ToArray();
            if (names.Length == 0) continue;
            var start = ContactTick(window, "startTick").Value;
            var end = ContactTick(window, "endTick").Value;
            var step = ContactTick(window, "stepTicks").Value;
            if (end < start || end > length.Value || step < 1 || step > length.Value)
                throw new InvalidOperationException("The lip-tooth contact window is outside the admitted clock or has an invalid step.");
            var span = end - start;
            if (span / step + (span % step == 0 ? 0 : 1) >= ContactTiming.MaximumTicksPerWindow)
                throw new InvalidOperationException("The lip-tooth contact window exceeds its ordered sample budget.");
            foreach (var name in names)
            {
                var calibration = probes[name];
                used.Add(name);
                for (var tick = start; ; tick += Math.Min(end - tick, step))
                {
                    if (schedule.Count >= ContactTiming.MaximumMeasurements
                        || !schedule.TryAdd((id, name, new(tick)), (calibration.Minimum, calibration.Maximum)))
                        throw new InvalidOperationException("The lip-tooth contact plan has duplicate or excessive observations.");
                    if (tick == end) break;
                }
            }
        }
        if (used.Count != probes.Count)
            throw new InvalidOperationException("Each calibrated lip-tooth contact probe needs a measurement window.");
        return schedule;
    }

    static bool IsLipToothContact(JsonObject item) => item["kind"] is JsonValue value
        && value.TryGetValue<string>(out var kind) && kind == ContactTiming.LipToothContactKind;

    static (JsonArray Observations, bool Passed, int FailureCount) CheckContactReport(JsonObject value, FileIdentity probes,
        FileIdentity glb, FileIdentity bindings, FileIdentity curves, JsonNode? clock,
        Dictionary<(string Window, string Probe, Tick Tick), (double Minimum, double Maximum)> lipToothSchedule)
    {
        CheckBlenderReport(value, "bubo-performance-contact-qa/v1");
        if (ReadReference(value, "glb") != glb || ReadReference(value, "bindings") != bindings
            || ReadReference(value, "curves") != curves || ReadReference(value, "probes") != probes
            || value["freshImport"]?.GetValue<bool>() != true || Text(value, "clip") != Clip
            || Text(value, "units") != "meters" || Text(value, "bodyLayer") != "independent-face"
            || !JsonNode.DeepEquals(value["clock"], clock) || value["metrics"] is not JsonObject metrics
            || metrics["observations"] is not JsonArray observations || observations.Count is < 1 or > ContactTiming.MaximumMeasurements)
            throw new InvalidOperationException("Contact QA report differs from its exact probe, clock or candidate identities.");
        var observedFailures = observations.Count(item => item?["passed"]?.GetValue<bool>() == false);
        if (metrics["passed"]?.GetValue<bool>() is not bool passed || observations.Any(item => item?["passed"] is null)
            || passed != (observedFailures == 0)
            || metrics["failureCount"]?.GetValue<int>() != observedFailures)
            throw new InvalidOperationException("Contact QA report has inconsistent observation verdicts.");
        CheckLipToothObservations(observations, lipToothSchedule);
        return (observations, passed, observedFailures);
    }

    internal static void CheckLipToothObservations(JsonArray observations,
        Dictionary<(string Window, string Probe, Tick Tick), (double Minimum, double Maximum)> schedule)
    {
        var covered = new HashSet<(string Window, string Probe, Tick Tick)>();
        if (schedule.Count == 0 && !observations.OfType<JsonObject>().Any(IsLipToothContact)) return;
        var probes = schedule.Keys.Select(key => key.Probe).ToHashSet(StringComparer.Ordinal);
        foreach (var item in observations.OfType<JsonObject>())
        {
            var probe = Text(item, "probe");
            if (!probes.Contains(probe) && !IsLipToothContact(item)) continue;
            var key = (Text(item, "window"), probe, ContactTick(item, "tick"));
            if (!IsLipToothContact(item) || !schedule.TryGetValue(key, out var band) || !covered.Add(key)
                || ContactValue(item, "minimum") != band.Minimum || ContactValue(item, "maximum") != band.Maximum)
                throw new InvalidOperationException("The retained lip-tooth observations differ from the calibrated kind, band or schedule.");
            var value = ContactValue(item, "value");
            var error = Math.Max(0, Math.Max(band.Minimum - value, value - band.Maximum));
            if (ContactValue(item, "error") != error || item["passed"]?.GetValue<bool>() != (error == 0))
                throw new InvalidOperationException("A lip-tooth verdict does not match the measured signed clearance.");
        }
        if (covered.Count != schedule.Count)
            throw new InvalidOperationException("Lip-tooth contact QA requires complete coverage of the calibrated sample schedule.");
    }
}
