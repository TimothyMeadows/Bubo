using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    const string MorphGeometry = "resources/model-to-performance/blender/morph_geometry.py";
    const string MorphSceneGeometry = "resources/model-to-performance/blender/morph_scene_geometry.py";
    const string Inventory = "resources/model-to-performance/blender/scripts.json";
    static readonly Regex TaggedExportDirectory = new(@"\Aexport-actor-[a-z0-9_]{8}\z", RegexOptions.CultureInvariant);

    public string VerifyBundle()
    {
        var path = resources.Resolve(Inventory);
        var inventory = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (inventory?["schemaVersion"]?.GetValue<int>() != 1 || inventory["files"] is not JsonObject files || files.Count != 7)
            throw new InvalidOperationException("The audited performance Blender script inventory is invalid.");
        foreach (var relative in new[] { EntryPoint, GlbReader, ContactVerifier, MorphAuthoring, RigPreparation, MorphGeometry, MorphSceneGeometry })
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
        Exception? executionError = null;
        try
        {
            await process.Run(executable, ["--background", "--factory-startup", "--disable-autoexec", "--offline-mode",
                "--python-exit-code", "1", "--python", script, "--", "--job", workspace.Resolve(jobPath)],
                directory, workspace.ResolveWrite(logPath), context.TimeoutSeconds, cancellation, context.MaxLogBytes, environment);
        }
        catch (Exception error)
        {
            executionError = error;
            throw;
        }
        finally
        {
            if (Path.GetFileName(jobPath) == "bake-job.json")
            {
                try { RemoveTaggedExports(Path.GetDirectoryName(jobPath) + "/bake"); }
                catch (Exception cleanup) when (executionError is not null)
                {
                    throw new AggregateException("Blender bake and its private export cleanup failed.", executionError, cleanup);
                }
            }
        }
        _ = VerifyBundle();
    }

    void RemoveTaggedExports(string relativeOutput)
    {
        var output = workspace.ResolveWrite(relativeOutput);
        if (!Directory.Exists(output)) return;
        foreach (var entry in Directory.EnumerateDirectories(output, "export-actor-*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(entry);
            if (!TaggedExportDirectory.IsMatch(name)) continue;
            var owned = relativeOutput + "/" + name;
            var directory = workspace.ResolveWrite(owned);
            File.Delete(workspace.ResolveWrite(owned + "/native-export.glb"));
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
    }
}
