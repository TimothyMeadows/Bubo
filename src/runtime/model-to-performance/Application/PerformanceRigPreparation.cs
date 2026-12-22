using System.Text;
using System.Text.Json.Nodes;
using Bubo.Host;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    const string RigPreparationSchema = "bubo-performance-rig-preparation/v1";
    const int RigPreparationVertexLimit = 16_384;

    sealed record RigPreparationPlan(string SchemaVersion, FileIdentity Source, string RigFingerprint, string Mesh,
        string Armature, string Modifier, string Bone, string Mask, int VertexCount);

    async Task<object> PrepareRigCopy(PerformanceRequest request, FileIdentity requestIdentity, CancellationToken cancellation)
    {
        if (!PerformanceDirectoryMove.NativePlatformSupported)
            throw new PlatformNotSupportedException("Protected rig-copy completion requires supported Windows or Linux physical file identities.");
        var source = request.Source!;
        var authorization = request.Authorization!;
        var planRef = request.RigPreparation!;
        var review = request.RigReview!;
        var blender = request.Blender!;
        var plan = Registered<RigPreparationPlan>(planRef, "input", 65_536);
        if (plan.SchemaVersion != RigPreparationSchema || plan.Source != source || !Mixer.IsDigest(plan.RigFingerprint)
            || plan.VertexCount is < 3 or > RigPreparationVertexLimit || plan.Mask == plan.Bone
            || new[] { plan.Mesh, plan.Armature, plan.Modifier, plan.Bone, plan.Mask }.Any(name =>
                name.Length == 0 || name != name.Trim() || name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 63))
            throw new InvalidOperationException("Rig preparation requires one exact source rig and a bounded facial mesh, armature, bone and mask.");
        CheckRigPreparationReview(review, planRef);
        var grant = AdmitRig(source, authorization);
        var toolDigest = context.HashToolFile(blender);
        var catalogue = authoring.VerifyBundle();
        var store = directoryMover as IPreparedCaptureCompletionStore
            ?? throw new InvalidOperationException("Protected rig preparation requires a native completion store.");
        CheckAuthority();

        var attempt = NewAttempt("rig-copy");
        const string prepareOperation = "prepare-rig-copy", verifyOperation = "verify-rig-copy";
        var preparedDirectory = attempt + "/" + prepareOperation;
        await RunBlender(blender, attempt, prepareOperation, source, cancellation, rigPreparation: planRef);
        var authored = PerformanceJson.Load<JsonObject>(workspace, preparedDirectory + "/preparation.json", 65_536);
        CheckBlenderReport(authored.Value, "bubo-performance-blender-rig-preparation/v1");
        var candidate = ReadArtifact(authored.Value, "candidate", preparedDirectory + "/prepared-rig.blend");
        var candidateFingerprint = Text(authored.Value, "rigFingerprint");
        if (ReadReference(authored.Value, "input") != source || ReadReference(authored.Value, "rigPreparation") != planRef
            || Text(authored.Value, "originalFingerprint") != plan.RigFingerprint || candidateFingerprint == plan.RigFingerprint
            || !Mixer.IsDigest(candidateFingerprint) || candidate.Sha256 == source.Sha256)
            throw new InvalidOperationException("Authored rig copy differs from the verified source and approved preparation.");
        CheckAuthority();
        await RunBlender(blender, attempt, verifyOperation, source, cancellation, rigPreparation: planRef, candidate: candidate);
        var verifiedDirectory = attempt + "/" + verifyOperation;
        var verified = PerformanceJson.Load<JsonObject>(workspace, verifiedDirectory + "/verification.json", 65_536);
        CheckBlenderReport(verified.Value, "bubo-performance-blender-rig-preparation-verification/v1");
        if (ReadReference(verified.Value, "input") != source || ReadReference(verified.Value, "rigPreparation") != planRef
            || ReadReference(verified.Value, "candidate") != candidate || Text(verified.Value, "originalFingerprint") != plan.RigFingerprint
            || Text(verified.Value, "rigFingerprint") != candidateFingerprint || verified.Value["vertices"]?.GetValue<int>() != plan.VertexCount
            || verified.Value["freshImport"]?.GetValue<bool>() != true || !Mixer.IsDigest(Text(verified.Value, "preservedSceneSha256"))
            || !Measurement(verified.Value, "maxRestError", 0, 0.00001) || !Measurement(verified.Value, "maxPoseError", 0, 0.00001)
            || !Measurement(verified.Value, "maxPoseTravel", 0.0001, double.MaxValue))
            throw new InvalidOperationException("Fresh Blender reinspection did not verify the exact rig copy, source, and bounded binding.");
        var inspection = ReadArtifact(verified.Value, "inspection", verifiedDirectory + "/inspection.json");
        var inspected = PerformanceJson.Load<JsonObject>(workspace, inspection, 1_048_576).Value;
        CheckBlenderReport(inspected, InspectionSchema);
        if (ReadReference(inspected, "input") != candidate || Text(inspected, "rigFingerprint") != candidateFingerprint
            || inspected["targets"] is not JsonArray targets || targets.Count > 16_384)
            throw new InvalidOperationException("Rig copy inspection does not identify the exact verified candidate.");

        var receipt = PerformanceJson.Encode(new
        {
            schemaVersion = "bubo-performance-rig-preparation-receipt/v1", task = context.TaskId, request = requestIdentity,
            hostContext = new FileIdentity(context.ContextPath, context.ContextSha256), source, plan = planRef, review, authorization,
            blenderSha256 = toolDigest, resourceCatalogSha256 = catalogue,
            runtimeBuildSha256 = buildSha256, candidate, rigFingerprint = candidateFingerprint,
            preparation = authored.Identity, verification = verified.Identity, inspection
        });
        FileIdentity[] outputs = [candidate, authored.Identity, verified.Identity, inspection];
        var protectedPaths = outputs.Concat([source, planRef, review, authorization, requestIdentity]).Select(file => workspace.Resolve(file.Path))
            .Concat([workspace.Resolve(context.ContextPath), blender]).ToArray();
        var evidence = PreparedCaptureCompletion.Publish(workspace, attempt, store, receipt,
            () => { foreach (var file in outputs) _ = ReadFile(file.Path, file); }, CheckAuthority,
            () => RequireUnexpired(grant), cancellation, holdFiles: () => store.HoldFiles(protectedPaths));
        return new { operation = request.Operation, stage = "rig-copy-verified", candidate, inspection,
            verification = verified.Identity, rigFingerprint = candidateFingerprint, evidence };

        void CheckAuthority()
        {
            cancellation.ThrowIfCancellationRequested();
            context.ValidateFresh();
            if (context.HashReference(requestIdentity.Path, "input") != requestIdentity.Sha256
                || context.HashReference(planRef.Path, "input") != planRef.Sha256
                || context.HashToolFile(blender) != toolDigest || authoring.VerifyBundle() != catalogue)
                throw new InvalidOperationException("Protected rig preparation request, approved recipe, or audited authoring tool changed.");
            _ = AdmitRig(source, authorization);
            CheckRigPreparationReview(review, planRef);
            cancellation.ThrowIfCancellationRequested();
        }
    }

    static bool Measurement(JsonObject report, string name, double minimum, double maximum) =>
        report[name] is JsonValue number && number.TryGetValue<double>(out var value)
        && double.IsFinite(value) && value >= minimum && value <= maximum;

    void CheckRigPreparationReview(FileIdentity review, FileIdentity plan)
    {
        const string kind = "rig-preparation";
        var value = Registered<JsonObject>(review, "review", 65_536);
        if (Text(value, "kind") != kind || Text(value, "decision") != "approved" || value["human"]?.GetValue<bool>() != false
            || Text(value, "reason").Length < 8 || Text(value, "fingerprint") != plan.Sha256)
            throw new InvalidOperationException("An independent model decision must approve the exact rig preparation recipe.");
        ModelReview.CheckEnvelope(value, kind, plan.Sha256, Text(value, "reviewer"), null);
    }
}
