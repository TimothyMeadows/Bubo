using System.Text.Json.Nodes;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    const string CalibrationPlanSchema = "bubo-performance-calibration-plan/v1";

    sealed record CalibrationPlan(string SchemaVersion, FileIdentity RigReceipt, FileIdentity Inspection,
        CalibrationPeak[] Peaks, CalibrationPair[] Pairs);

    async Task<object> Calibrate(PerformanceRequest request, Manifest manifest, Inputs inputs, CancellationToken cancellation)
    {
        var manifestRef = request.Manifest!;
        var planRef = request.Calibration!;
        var plan = Registered<CalibrationPlan>(planRef, "input", 65_536);
        var rig = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
        if (plan.SchemaVersion != CalibrationPlanSchema || plan.RigReceipt != rig.Identity || plan.Inspection != rig.Value.Inspection
            || context.HashReference(plan.RigReceipt.Path, "input") != plan.RigReceipt.Sha256
            || context.HashReference(plan.Inspection.Path, "input") != plan.Inspection.Sha256)
            throw new InvalidOperationException("Calibration requires the exact prepared rig receipt and inspection registered as host inputs.");
        var compiled = Calibration.Compile(inputs.Rig, plan.Peaks, plan.Pairs);
        CheckFresh(inputs, cancellation);

        var attempt = NewAttempt("calibrate");
        var curves = PerformanceJson.Write(workspace, attempt + "/calibration-curves.json", compiled.Curves);
        var source = rig.Value.Source;
        await RunBlender(rig.Value.Blender, attempt, "bake", source, cancellation, curves);
        var report = PerformanceJson.Load<JsonObject>(workspace, attempt + "/bake/report.json", 1_048_576).Value;
        CheckBlenderReport(report, "bubo-performance-blender-bake/v1");
        if (ReadReference(report, "input") != source || Text(report, "rigFingerprint") != inputs.Rig.RigFingerprint)
            throw new InvalidOperationException("Calibration bake report source or rig identity differs.");
        var blend = ReadArtifact(report, "blend", attempt + "/bake/performance.blend");
        var diagnosticGlb = ReadArtifact(report, "glb", attempt + "/bake/performance.glb");
        var bindings = ReadArtifact(report, "bindings", attempt + "/bake/bindings.json");
        var geometry = ReadMorphGeometry(report, attempt, compiled.Curves);
        _ = ReadBindings(bindings, compiled.Curves, null);
        await RunBlender(rig.Value.Blender, attempt, "verify", diagnosticGlb, cancellation, curves, bindings, morphGeometry: geometry,
            geometrySource: geometry is null ? null : source);
        var verification = ReadVerification(attempt + "/verify/verification.json", diagnosticGlb, bindings, curves, geometry, source).Identity;
        _ = ReadFile(curves.Path, curves);
        _ = ReadFile(blend.Path, blend);
        _ = ReadFile(diagnosticGlb.Path, diagnosticGlb);
        _ = ReadFile(bindings.Path, bindings);
        if (geometry is not null)
            _ = ReadFile(geometry.Path, geometry);
        CheckFresh(inputs, cancellation);
        if (ReadPreparedRig(manifestRef, manifest, inputs.Rig).Identity != rig.Identity)
            throw new InvalidOperationException("The prepared rig changed during calibration.");

        var observed = compiled.Curves.Channels.Select(channel => channel.Id).ToHashSet(StringComparer.Ordinal);
        var controlCoverage = inputs.Rig.Channels.Select(channel => new
        {
            channel.Id, channel.Region, target = JsonNode.Parse(PerformanceJson.Encode(channel.Target)),
            channel.Neutral, channel.Minimum, channel.Maximum,
            status = observed.Contains(channel.Id) ? "neutral-and-peak-verified" : "inspection-only"
        }).ToArray();
        var result = new
        {
            manifest = manifestRef, mode = manifest.Mode, stage = "rig-calibration-verified", calibration = planRef,
            rigReceipt = rig.Identity, inspection = rig.Value.Inspection, rigFingerprint = inputs.Rig.RigFingerprint,
            clip = Clip, compiled.Curves.Clock, controlCoverage, compiled.Poses, curves, blend, diagnosticGlb, bindings, verification
        };
        var privateDirectory = manifest.Directory + "/calibration/" + Path.GetFileName(attempt);
        Directory.CreateDirectory(workspace.ResolveWrite(privateDirectory));
        var evidence = PublishReceipt(manifest, privateDirectory + "/receipt.json", new
        {
            schemaVersion = "bubo-performance-calibration-receipt/v1", source, runtimeBuildSha256 = buildSha256, result
        }, cancellation);
        return new { result.manifest, result.mode, result.stage, result.calibration, result.rigReceipt, result.inspection,
            result.rigFingerprint, result.clip, result.Clock, result.controlCoverage, result.Poses, result.curves, result.blend,
            result.diagnosticGlb, result.bindings, result.verification, evidence };
    }
}
