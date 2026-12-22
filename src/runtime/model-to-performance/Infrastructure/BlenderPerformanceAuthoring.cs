using System.Text.Json.Nodes;
using Bubo.Performance.Application;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Infrastructure;

public sealed class BlenderPerformanceAuthoring(Workspace workspace, HostExecutionContext context, AuditedResources resources)
    : IPerformanceAuthoring
{
    const string EntryPoint = "resources/model-to-performance/blender/performance.py";
    const string GlbReader = "resources/model-to-performance/blender/performance_glb.py";
    const string ContactVerifier = "resources/model-to-performance/blender/contact_qa.py";
    const string RigPreparation = "resources/model-to-performance/blender/rig_preparation.py";
    const string MorphAuthoring = "resources/model-to-animation/blender/morph.py";
    const string Inventory = "resources/model-to-performance/blender/scripts.json";

    public string VerifyBundle()
    {
        var path = resources.Resolve(Inventory);
        var inventory = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (inventory?["schemaVersion"]?.GetValue<int>() != 1 || inventory["files"] is not JsonObject files || files.Count != 5)
            throw new InvalidOperationException("The audited performance Blender script inventory is invalid.");
        foreach (var relative in new[] { EntryPoint, GlbReader, ContactVerifier, MorphAuthoring, RigPreparation })
            if (files[relative]?.GetValue<string>() != resources.Hash(relative))
                throw new InvalidOperationException("Performance Blender script inventory differs: " + relative);
        return resources.CatalogSha256;
    }

    public async Task Run(string executable, string jobPath, string logPath, CancellationToken cancellation)
    {
        _ = VerifyBundle();
        var script = resources.Resolve(EntryPoint);
        var directory = workspace.ResolveWrite(Path.GetDirectoryName(jobPath) + "/" + Path.GetFileNameWithoutExtension(jobPath) + "-work");
        Directory.CreateDirectory(directory);
        var environment = new Dictionary<string, string>
        {
            ["TEMP"] = directory, ["TMP"] = directory, ["TMPDIR"] = directory,
            ["PYTHONDONTWRITEBYTECODE"] = "1", ["PYTHONNOUSERSITE"] = "1",
            ["XDG_CACHE_HOME"] = Path.Combine(directory, "cache"),
            ["BLENDER_USER_CONFIG"] = Path.Combine(directory, "config"),
            ["BLENDER_USER_SCRIPTS"] = Path.Combine(directory, "scripts"),
            ["BLENDER_USER_DATAFILES"] = Path.Combine(directory, "data"),
            ["BLENDER_USER_EXTENSIONS"] = Path.Combine(directory, "extensions")
        };
        var process = new HostNativeProcess(context, new NativeProcess());
        await process.Run(executable, ["--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
            "--python-exit-code", "1", "--python", script, "--", "--job", workspace.Resolve(jobPath)],
            directory, workspace.ResolveWrite(logPath), context.TimeoutSeconds, cancellation, context.MaxLogBytes, environment);
        _ = VerifyBundle();
    }
}
