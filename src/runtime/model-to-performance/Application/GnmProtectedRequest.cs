using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

internal static class GnmProtectedRequest
{
    internal static byte[] Encode(Workspace workspace, string operation, GnmSource source, GnmProducer producer)
    {
        string Resolve(string role) => workspace.Resolve(producer.Files[role].Path);
        var models = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["headBasis"] = Resolve("headBasis"),
            ["mapper"] = Resolve("mapper")
        };
        var packet = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["schemaVersion"] = "bubo-gnm-worker-request/v2",
            ["operation"] = operation,
            ["models"] = models,
            ["clock"] = source.Clock,
            ["bindings"] = source.Bindings,
            ["producer"] = producer
        };
        if (source.Capture is { } capture)
        {
            models["glr"] = Path.GetDirectoryName(Resolve("glrWeights"))!;
            models["gmr"] = Path.GetDirectoryName(Resolve("gmrWeights"))!;
            packet["capture"] = new
            {
                rgb = Resolve("rgb"), timeline = Resolve("timeline"), capture.Accelerator,
                capture.Preset, capture.MinimumLandmarks, capture.CaptureEyes, capture.MaximumGapMs
            };
        }
        else
        {
            models["decoder"] = Resolve("decoder");
            packet["pose"] = source.Pose!;
        }
        var bytes = PerformanceJson.Encode(packet);
        if (bytes.Length > 2_097_152)
            throw new InvalidOperationException("The protected GNM request exceeds its private packet bound.");
        return bytes;
    }
}
