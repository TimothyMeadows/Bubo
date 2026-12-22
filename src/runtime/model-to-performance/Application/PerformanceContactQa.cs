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
        CheckContactProbes(spec, glb, clock);

        var rig = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
        var attempt = manifest.Directory + "/contact-qa/" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(attempt));
        await RunBlender(rig.Value.Blender, attempt, "contact-qa", glb, cancellation, baked.Value.Curves, bindings, probes: probes);
        var report = PerformanceJson.Load<JsonObject>(workspace, attempt + "/contact-qa/contact-qa.json", 2_097_152);
        var (_, passed, observedFailures) = CheckContactReport(report.Value, probes, glb, bindings, baked.Value.Curves, clock);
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

    static void CheckContactProbes(JsonObject spec, FileIdentity glb, JsonNode? clock)
    {
        if (Text(spec, "schemaVersion") != "bubo-performance-contact-probes/v1" || ReadReference(spec, "glb") != glb
            || Text(spec, "clip") != Clip || Text(spec, "units") != "meters" || !JsonNode.DeepEquals(spec["clock"], clock))
            throw new InvalidOperationException("Contact probes must bind the exact verified portable GLB, face clip and master clock.");
    }

    static (JsonArray Observations, bool Passed, int FailureCount) CheckContactReport(JsonObject value, FileIdentity probes,
        FileIdentity glb, FileIdentity bindings, FileIdentity curves, JsonNode? clock)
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
        return (observations, passed, observedFailures);
    }
}
