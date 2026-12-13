using System.Text.Json.Nodes;

namespace Bubo.Host;

/// <summary>Validates the host's reviewer invocation report. The host owns model dispatch and identity.</summary>
public static class ModelReview
{
    static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max", "ultra"];
    static string Text(JsonObject value, string field)
    {
        var text = value[field]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim())
            throw new InvalidOperationException("Missing review field: " + field);
        return text;
    }

    static int Effort(JsonObject profile)
    {
        _ = Text(profile, "model");
        var value = Text(profile, "effort");
        int rank = Array.IndexOf(Efforts, value);
        if (rank < 0 && value != "unknown") throw new InvalidOperationException("Unknown reasoning effort");
        return rank;
    }

    public static void Require(JsonObject? report, string subject, string reviewerId, string decision, string? creator = null)
    {
        if (report is null || Text(report, "schemaVersion") != "hephaera-model-review/v1" ||
            Text(report, "subject") != subject || report["reviewer"] is not JsonObject reviewer ||
            Text(reviewer, "id") != reviewerId || string.Equals(reviewerId, creator, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Model review must identify the current candidate and its independent reviewer");
        _ = Text(report, "summary");
        int effort = Effort(reviewer);
        string mode = Text(reviewer, "mode");
        if (mode is not ("adversarial" or "higher-effort") || report["workers"] is not JsonArray { Count: > 0 } workers)
            throw new InvalidOperationException("Missing review mode or worker profiles");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { reviewerId };
        foreach (var item in workers)
        {
            if (item is not JsonObject worker || !ids.Add(Text(worker, "id")))
                throw new InvalidOperationException("Reviewer and worker invocation identities must be distinct");
            int workerEffort = Effort(worker);
            if (mode == "higher-effort" && (workerEffort < 0 || effort <= workerEffort))
                throw new InvalidOperationException("Reviewer reasoning effort must exceed every worker's effort");
        }
        if (report["findings"] is not JsonArray findings ||
            findings.Any(f => f is not JsonValue v || !v.TryGetValue<string>(out var t) || string.IsNullOrWhiteSpace(t)) ||
            !(decision == "approved" && Text(report, "verdict") == "pass" && findings.Count == 0 ||
              decision == "rejected" && Text(report, "verdict") == "revise" && findings.Count > 0))
            throw new InvalidOperationException("Model review verdict and findings must match the decision");
    }

    public static bool AlreadyRevised(IEnumerable<JsonObject> history, string digest)
        => history.Any(entry => entry["event"]?.GetValue<string>() == "revision-requested" &&
            entry["evidenceSha256"]?.GetValue<string>() == digest);

    public static void RequireFresh(IEnumerable<JsonObject> history, string digest, string? invocation)
    {
        foreach (var entry in history.Where(e => e["event"]?.GetValue<string>() == "revision-requested"))
        {
            if (invocation is not null && string.Equals(entry["reviewer"]?.GetValue<string>(), invocation, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A revision requires a fresh reviewer invocation");
            if (entry["revoked"] is not JsonArray revoked) continue;
            foreach (var approval in revoked)
                if (approval?["evidenceHash"]?.GetValue<string>() == digest ||
                    invocation is not null && string.Equals(approval?["reviewer"]?.GetValue<string>(), invocation, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A revoked review cannot be resubmitted");
        }
    }

    public static void CheckEnvelope(JsonObject receipt, string kind, string fingerprint, string reviewer, string? creator)
    {
        bool human = receipt["human"]?.GetValue<bool>() == true;
        if (kind == "human" && !human || kind == "final-model" && human)
            throw new InvalidOperationException("The final decision kind must match its actual reviewer type");
        if (human && receipt.ContainsKey("modelReview")) throw new InvalidOperationException("Conflicting reviewer types");
        if (!human)
        {
            if (receipt["human"]?.GetValue<bool>() != false) throw new InvalidOperationException("Identify model decisions with human:false");
            Require(receipt["modelReview"] as JsonObject, kind + "/" + fingerprint, reviewer, Text(receipt, "decision"), creator);
        }
    }
}
