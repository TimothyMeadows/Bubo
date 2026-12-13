using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Hephaera.AssetProduction;

/// <summary>Binds the reviewer's subject to the exact standalone runtime evidence packet.</summary>
public static class RuntimeReviewSubject
{
    public static string Fingerprint(IWorkspace workspace, string taskPrefix, JsonObject receipt, string artifactFingerprint)
    {
        if (receipt["modelReview"] is null) return artifactFingerprint;
        // A rejection can identify a missing capture before a runtime packet exists.
        if (receipt["runtime"] is null && receipt["decision"]?.GetValue<string>() == "rejected")
            return artifactFingerprint;
        if (receipt["runtime"] is not JsonObject runtime || receipt["reviewedRuntimePath"]?.GetValue<string>() is not string path ||
            !workspace.Relative(path).StartsWith(taskPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("A model runtime decision requires its exact task-local reviewedRuntimePath");
        using var stream = File.OpenRead(workspace.Resolve(path));
        long length = stream.Length;
        if (length is <= 0 or > 8 * 1024 * 1024) throw new InvalidOperationException("Reviewed runtime packet exceeds its bound");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        // Legacy envelope lookup ignores case. Snapshot object keys carry evidence identity.
        var submitted = JsonNode.Parse(runtime.ToJsonString(), new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        if (stream.ReadByte() != -1 || !JsonNode.DeepEquals(JsonNode.Parse(bytes), submitted))
            throw new InvalidOperationException("Submitted runtime evidence differs from the reviewed packet");
        return artifactFingerprint + "/" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
