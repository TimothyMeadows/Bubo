using System.Text.Json.Nodes;
using Hephaera.ModelAnimation.Domain;
using static Hephaera.ModelAnimation.Application.MotionValidation;
namespace Hephaera.ModelAnimation.Application;

public sealed partial class Pipeline
{
    void Record()
    {
        var kind = Need("kind");
        if (kind is not ("rig" or "motion" or "independent" or "human" or "final-model"))
            throw new InvalidOperationException("Approval kind must be rig, motion, independent or human");
        var reviewer = Need("reviewer");
        if (string.IsNullOrWhiteSpace(reviewer))
            throw new InvalidOperationException("Reviewer required");
        var evidence = Relative(w, Need("evidence"));
        RequireEvidence(evidence);
        var captured = Bubo.Host.ReviewDecision.Read(w.Resolve(evidence));
        var receipt = captured.Receipt;
        var fingerprint = Fingerprint(kind);
        var decision = receipt["decision"]?.GetValue<string>();
        bool revision = decision == "rejected" && receipt["modelReview"] is JsonObject && receipt["human"]?.GetValue<bool>() == false;
        if (Text(receipt, "kind") != kind || Text(receipt, "reviewer") != reviewer || (decision != "approved" && !revision) || Text(receipt, "reason").Length < 8 || Text(receipt, "fingerprint") != fingerprint)
            throw new InvalidOperationException("Approval receipt does not bind current kind, reviewer, reason and fingerprint");
        if (kind is "rig" or "motion" or "human" or "final-model" || receipt.ContainsKey("modelReview"))
        {
            var reviewedFingerprint = kind == "final-model"
                ? Hephaera.AssetProduction.RuntimeReviewSubject.Fingerprint(w, TaskPrefix, receipt, fingerprint) : fingerprint;
            Bubo.Host.ModelReview.CheckEnvelope(receipt, kind, reviewedFingerprint, reviewer, m.Actor);
        }
        bool Revoke(Approval a) => kind == "rig" || kind == "motion" && a.Kind != "rig" || a.Kind == kind || a.Kind is "human" or "final-model";
        if (kind == "rig")
            Require("rig");
        else
        {
            Require("review");
            Validate(checkApprovals: !revision);
        }
        var decisionHash = captured.Sha256;
        if (revision && Bubo.Host.ModelReview.AlreadyRevised(m.History, decisionHash)) return;
        Bubo.Host.ModelReview.RequireFresh(m.History, decisionHash, receipt["modelReview"] is null ? null : reviewer,
            m.Approvals.Any(a => a.Kind == kind && a.EvidenceHash == decisionHash && a.Reviewer == reviewer));
        if (revision)
        {
            var revoked = m.Approvals.Where(Revoke).Select(a => new { reviewer = a.Reviewer, evidence = a.Evidence, evidenceHash = a.EvidenceHash });
            m.History.Add(new JsonObject {
                ["event"] = "revision-requested", ["kind"] = kind, ["reviewer"] = reviewer,
                ["fingerprint"] = fingerprint, ["evidence"] = evidence, ["evidenceSha256"] = captured.Sha256,
                ["findings"] = receipt["modelReview"]!["findings"]!.DeepClone(),
                ["revoked"] = System.Text.Json.JsonSerializer.SerializeToNode(revoked),
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O")
            });
            m.Approvals.RemoveAll(Revoke);
            Save();
            return;
        }
        if (kind == "independent")
        {
            RequireApproval("motion");
            if (reviewer.Equals(m.Actor, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Independent reviewer must differ from creator");
        }
        if (kind is "human" or "final-model")
        {
            RequireApproval("motion");
            RequireApproval("independent");
            ValidateRuntimeAcceptance(receipt);
        }
        m.Approvals.RemoveAll(a => a.Kind == kind);
        m.Approvals.Add(new Approval(kind, reviewer, evidence, captured.Sha256, fingerprint, DateTimeOffset.UtcNow));
        m.History.Add(new()
        {
            ["event"] = "approval", ["evidenceSha256"] = decisionHash,
            ["kind"] = kind,
            ["reviewer"] = reviewer,
            ["evidence"] = evidence,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O")
        });
        Save();
    }
    void ValidateRuntimeAcceptance(JsonObject receipt)
    {
        if (receipt["modelReview"] is JsonObject)
        {
            var kind = Text(receipt, "kind");
            var subject = Hephaera.AssetProduction.RuntimeReviewSubject.Fingerprint(w, TaskPrefix, receipt, Fingerprint(kind));
            Bubo.Host.ModelReview.CheckEnvelope(receipt, kind, subject, Text(receipt, "reviewer"), m.Actor);
        }
        var runtime = receipt["runtime"]?.AsObject() ?? throw new InvalidOperationException("Human runtime acceptance requires actual selected-engine evidence");
        if (Text(runtime, "status") != "passed" || Text(runtime, "engine") != Text(m.Engine, "effectiveEngine") || Text(runtime, "modelSha256") != HashFile(Artifact("export", "glb")) || Text(runtime, "packageSha256") != HashFile(Artifact("export", "package")))
            throw new InvalidOperationException("Runtime acceptance conflicts with current engine/export identities");
        var evidence = Array(runtime, "evidence").Select(node => node!.AsObject()).ToArray();
        foreach (var kind in new[] { "runtime-test", "runtime-capture", "performance-profile" })
            if (!evidence.Any(item => Text(item, "kind") == kind))
                throw new InvalidOperationException("Runtime acceptance omits " + kind);
        foreach (var item in evidence)
        {
            var file = Relative(w, Text(item, "path"));
            RequireEvidence(file);
            var hash = Text(item, "sha256");
            MotionValidation.Hash(hash);
            if (!File.Exists(w.Resolve(file)) || new FileInfo(w.Resolve(file)).Length == 0 || HashFile(file) != hash)
                throw new InvalidOperationException("Missing/stale runtime acceptance artifact");
        }
    }
    void Promote()
    {
        Validate();
        foreach (var name in Order)
            Require(name);
        var finalKind = m.Approvals.LastOrDefault(a => a.Kind is "human" or "final-model" && Approved(a.Kind))?.Kind ?? "final-model";
        foreach (var kind in new[] { "rig", "motion", "independent", finalKind })
            RequireApproval(kind);
        var accepted = m.Approvals.Last(approval => approval.Kind == finalKind && approval.Fingerprint == Fingerprint(finalKind));
        var destination = Relative(w, Need("destination"));
        if (!destination.StartsWith("assets/models/", StringComparison.Ordinal) || Directory.Exists(w.Resolve(destination)) || File.Exists(w.Resolve(destination)))
            throw new InvalidOperationException("Promotion requires a new assets/models/... destination");
        var temporary = destination + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(w.ResolveWrite(temporary));
        var package = LoadObject(Artifact("export", "package"));
        var originalPackageHash = HashFile(Artifact("export", "package"));
        m.History.Add(new()
        {
            ["event"] = "promotion-start",
            ["destination"] = destination,
            ["temporary"] = temporary,
            ["sourcePackageSha256"] = originalPackageHash
        });
        Save();
        try
        {
            foreach (var pair in new[] { ("model", "glb", "model.glb"), ("source", "blend", "source.blend") })
            {
                var source = Artifact("export", pair.Item2);
                var target = temporary + "/" + pair.Item3;
                var expected = HashFile(source);
                File.Copy(w.Resolve(source), w.ResolveWrite(target), false);
                if (HashFile(target) != expected)
                    throw new InvalidOperationException("Promoted copy hash mismatch");
                package[pair.Item1]!["path"] = destination + "/" + pair.Item3;
            }
            package["verification"] = new JsonObject { ["status"] = "accepted", ["evidence"] = accepted.Evidence, ["evidenceSha256"] = accepted.EvidenceHash, ["reviewer"] = accepted.Reviewer };
            w.Save(temporary + "/motion-package.json", package);
            w.Save(temporary + "/promotion.json", new
            {
                schemaVersion = 1,
                sourceManifest = path,
                sourcePackage = Artifact("export", "package"),
                sourcePackageSha256 = originalPackageHash,
                promotedPackageSha256 = HashFile(temporary + "/motion-package.json"),
                pathRebinding = new
                {
                    model = destination + "/model.glb",
                    source = destination + "/source.blend"
                },
                approvals = m.Approvals
            });
            foreach (var stage in m.Stages.Values)
            {
                VerifyHashes(stage.Inputs);
                VerifyHashes(stage.Outputs);
                VerifyHashes(stage.ExternalInputs, true);
            }
            VerifyHashes(m.Originals);
            VerifyHashes(m.SourceInputs);
            foreach (var approval in m.Approvals) ValidateApproval(approval);
            Directory.CreateDirectory(Path.GetDirectoryName(w.ResolveWrite(destination))!);
            Directory.Move(w.ResolveWrite(temporary), w.ResolveWrite(destination));
            m.History.Add(new()
            {
                ["event"] = "promoted",
                ["destination"] = destination,
                ["sourcePackageSha256"] = originalPackageHash,
                ["packageSha256"] = HashFile(destination + "/motion-package.json"),
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O")
            });
            Save();
        }
        catch (Exception e) { m.History.Add(new() { ["event"] = "promotion-failed", ["destination"] = destination, ["temporary"] = temporary, ["error"] = e.Message }); Save(); throw; }
    }
}
