using System.Globalization;
using System.Text.Json.Nodes;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    public const string GnmSourceRevision = "c665e65c75c016c48e118fa160d2d3db5fcf3de4";
    const string GnmSharedState = ".hephaera/.cache/local-media/shared-state";
    const string GnmInputSchema = "bubo-gnm-source/v1";
    const string GnmRootPrefix = "model-to-performance/gnm/";
    const int GnmChannels = 68;

    async Task<object> GenerateGnm(PerformanceRequest request, CancellationToken cancellation)
    {
        if (context.Pipeline != "LOCAL" || !context.HasExplicitMediaStateRoot
            || context.MaxPrivateBytes is null || context.MaxLogBytes < 1024)
            throw new InvalidOperationException("GNM needs full-art LOCAL media policy, shared state and explicit native memory/log budgets.");
        if (context.MediaStateRoot != GnmSharedState)
            throw new InvalidOperationException("GNM uses the project's canonical shared media ledger.");
        if (context.StateRoot != ".hephaera/.cache/tasks/" + context.TaskId + "/performance-inference")
            throw new InvalidOperationException("GNM attempts require the current task's canonical private inference state.");
        var selection = request.Gnm!;
        var poses = request.Operation == "poses";
        var backend = poses ? "gnm-head" : "gnm-prediction";
        var scope = poses ? "gnm-pose" : "gnm-capture";
        if (selection.Backend != backend)
            throw new InvalidOperationException("Select the exact GNM backend for this protected operation.");
        var grant = Registered<GnmAuthorization>(selection.Authorization, poses ? "rights" : "consent", 65_536);
        if (grant.SchemaVersion != "bubo-gnm-source-authorization/v1" || grant.Task != context.TaskId
            || grant.Purpose != "model-to-performance" || grant.Scope != scope || grant.Source != selection.Source || !grant.Authorized
            || grant.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Current GNM source authority must bind the exact task, purpose, scope and input.");
        var source = Registered<GnmSource>(selection.Source, "input", 1_048_576);
        ValidateGnmSource(source, poses);
        var capture = source.Capture;
        if (grant.Original != capture?.Original || grant.Performer != capture?.Performer)
            throw new InvalidOperationException("GNM capture authority differs from the original or the selected performer.");

        var installation = Registered<GnmInstallation>(selection.Installation, "input", 8_388_608);
        if (installation.SchemaVersion != "bubo-gnm-installation/v1" || installation.SourceRevision != GnmSourceRevision
            || installation.Backend != backend || installation.Target != "win-x64" || !PerformanceRequests.Id().IsMatch(installation.ModelId)
            || installation.GlrPreset != capture?.Preset
            || !Version.TryParse(installation.PythonVersion, out var version) || version.Major != 3 || version.Minor != 12
            || version.Build < 0 || version.Revision != -1 || version.ToString() != installation.PythonVersion)
            throw new InvalidOperationException("Register the exact pinned GNM model and Windows x64 Python 3.12 installation.");
        var terms = Registered<GnmTerms>(selection.Terms, "rights", 65_536);
        if (terms.SchemaVersion != "bubo-gnm-terms/v1" || terms.Purpose != "local-gnm-inference" || terms.Task != context.TaskId
            || terms.Backend != backend || terms.ModelId != installation.ModelId || terms.Installation != selection.Installation
            || terms.SharedState != context.MediaStateRoot || !terms.Authorized || terms.ExpiresAt <= DateTimeOffset.UtcNow
            || terms.MaximumAttempts is < 1 or > 16)
            throw new InvalidOperationException("Current GNM model terms must bind the exact installation, shared state and finite attempt allowance.");

        var inputs = new List<FileIdentity> { selection.Source, selection.Authorization, selection.Installation, selection.Terms };
        if (capture is not null)
        {
            inputs.AddRange([capture.Original, capture.Rgb, capture.Timeline]);
            if (capture.Original == capture.Rgb || capture.Original == capture.Timeline || capture.Rgb == capture.Timeline)
                throw new InvalidOperationException("The original video, prepared RGB and presentation timeline must be distinct.");
            GnmInputFile(capture.Original, 2L * 1024 * 1024 * 1024, ".mp4", ".mov", ".webm", ".mkv");
            GnmInputFile(capture.Rgb, 512L * 1024 * 1024 + 4096, ".npy");
            GnmInputFile(capture.Timeline, 2 * 1024 * 1024, ".json");
        }

        void Fresh()
        {
            cancellation.ThrowIfCancellationRequested();
            context.ValidateFresh();
            if (terms.ExpiresAt <= DateTimeOffset.UtcNow || grant.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("GNM terms or private source authority expired.");
        }

        Fresh();
        var id = Guid.NewGuid().ToString("N");
        var attempt = context.StateRoot + "/gnm/attempts/" + id;
        var original = capture?.Original ?? selection.Source;
        var claims = context.MediaStateRoot + "/" + GnmRootPrefix + backend + "/" + original.Sha256;
        var input = new GnmNativeInput(attempt, request.Operation, selection, installation, source, inputs.ToArray());
        var result = await gnm.Generate(input, token =>
        {
            token.ThrowIfCancellationRequested();
            Fresh();
            using var ownership = workspace.Lock(claims + "/claim.lock");
            var allowance = claims + "/allowance.json";
            if (!File.Exists(workspace.Resolve(allowance)))
                _ = PerformanceJson.Write(workspace, allowance, terms.MaximumAttempts);
            var initial = PerformanceJson.Load<int>(workspace, allowance, 256).Value;
            if (initial is < 1 or > 16 || Directory.EnumerateFiles(workspace.Resolve(claims), "claim-*.json")
                    .Take(Math.Min(initial, terms.MaximumAttempts)).Count() >= Math.Min(initial, terms.MaximumAttempts))
                throw new InvalidOperationException("The immutable GNM attempt allowance for this source is exhausted.");
            _ = PerformanceJson.Write(workspace, claims + "/claim-" + id + ".json", new
            {
                task = context.TaskId, attempt, request.RequestId, backend, original, selection.Source,
                selection.Installation, selection.Authorization, selection.Terms, runtimeBuildSha256 = buildSha256,
                reservedAt = DateTimeOffset.UtcNow
            });
            return Task.CompletedTask;
        }, cancellation);
        Fresh();
        if (result.Track.Path != attempt + "/worker-track.json" || result.Evidence.Path != attempt + "/worker-evidence.json")
            throw new InvalidOperationException("GNM worker output escaped its allocated private attempt.");
        var track = PerformanceJson.Load<Track>(workspace, result.Track).Value;
        ValidateGnmTrack(track, source, poses);
        var observations = PerformanceJson.Load<JsonObject>(workspace, result.Evidence, 2_097_152).Value;
        if (observations["sourceRevision"]?.GetValue<string>() != GnmSourceRevision
            || poses && (observations["label"]?.GetValue<string>() != source.Pose!.Label || observations["seed"]?.GetValue<string>() != source.Pose!.Seed)
            || !poses && (observations["preset"]?.GetValue<string>() != capture!.Preset
                || observations["accelerator"]?.GetValue<string>() != capture.Accelerator || observations["capturesAudio"]?.GetValue<bool>() != false))
            throw new InvalidOperationException("GNM observation evidence differs from the selected local source or model.");
        Fresh();
        var canonical = PerformanceJson.Write(workspace, attempt + "/track.json", track);
        var receipt = PerformanceJson.Write(workspace, attempt + "/receipt.json", new
        {
            schemaVersion = "bubo-performance-gnm/v1", backend, operation = request.Operation, original, selection.Source,
            selection.Installation, selection.Authorization, selection.Terms, installation.ModelId, installation.SourceRevision,
            runtimeBuildSha256 = buildSha256, source.Clock, track = canonical, observations = result.Evidence,
            qualification = "needs-native-and-runtime-qualification"
        });
        return new { operation = request.Operation, stage = "inferred-track", track = canonical, evidence = receipt, qualified = false };
    }

    void GnmInputFile(FileIdentity reference, long maximum, params string[] extensions)
    {
        PerformanceJson.ValidateIdentity(reference);
        var bytes = new FileInfo(workspace.Resolve(reference.Path)).Length;
        if (!extensions.Contains(Path.GetExtension(reference.Path), StringComparer.OrdinalIgnoreCase)
            || bytes < 1 || bytes > maximum
            || context.HashReference(reference.Path, "input") != reference.Sha256)
            throw new InvalidOperationException("The exact authorized GNM capture input format or byte identity differs.");
    }

    static void ValidateGnmSource(GnmSource source, bool poses)
    {
        Timeline.ValidateClock(source.Clock);
        if (source.SchemaVersion != GnmInputSchema || poses != (source.Pose is not null) || poses == (source.Capture is not null)
            || source.Bindings is null || source.Bindings.Length is < 1 or > GnmChannels
            || source.Bindings.Any(binding => binding is null || !GnmName(binding.ProviderName) || !GnmName(binding.SemanticId)
                || !Unit(binding.Neutral))
            || source.Bindings.Select(binding => binding.ProviderName).Distinct(StringComparer.Ordinal).Count() != source.Bindings.Length
            || source.Bindings.Select(binding => binding.SemanticId).Distinct(StringComparer.Ordinal).Count() != source.Bindings.Length)
            throw new InvalidOperationException("A bounded, named GNM source and unique semantic bindings are required.");
        if (source.Pose is { } pose)
        {
            if (pose.Label.Length is < 1 or > 32 || pose.Label.Any(ch => !char.IsAsciiLetterUpper(ch) && ch != '_')
                || !ulong.TryParse(pose.Seed, NumberStyles.None, CultureInfo.InvariantCulture, out var seed)
                || seed.ToString(CultureInfo.InvariantCulture) != pose.Seed || pose.Cue is null || pose.Cue.Length is < 2 or > 6000
                || pose.Cue.Any(key => key is null || !Unit(key.Value) || key.Tick.Value < 0 || key.Tick.Value > source.Clock.Length.Value)
                || !pose.Cue.Zip(pose.Cue.Skip(1), (left, right) => left.Tick.Value < right.Tick.Value).All(value => value))
                throw new InvalidOperationException("GNM poses require a declared label, exact seed and ordered bounded cue.");
        }
        if (source.Capture is { } capture && (!PerformanceRequests.Id().IsMatch(capture.Performer)
                || capture.Accelerator is not ("cpu" or "gpu") || capture.Preset is not ("edge_xxs" or "vit_large")
                || capture.MinimumLandmarks is < 364 or > 729 || capture.MaximumGapMs is < 0 or > 80))
            throw new InvalidOperationException("Select one performer and an explicit supported GNM capture profile.");
    }

    static void ValidateGnmTrack(Track track, GnmSource source, bool poses)
    {
        if (track.SchemaVersion != "bubo-face-track/v1" || track.Kind != (poses ? "authored" : "capture") || track.Clock != source.Clock
            || track.Channels is null || track.Channels.Length != source.Bindings.Length)
            throw new InvalidOperationException("GNM output track kind, clock or channel count differs from selection.");
        var bindings = source.Bindings.ToDictionary(binding => binding.SemanticId, StringComparer.Ordinal);
        var keys = 0;
        var observed = false;
        foreach (var channel in track.Channels)
        {
            if (channel is null || !bindings.Remove(channel.Id, out var binding) || channel.Neutral != binding.Neutral
                || channel.Keys is null || channel.Keys.Length < 1 || (keys += channel.Keys.Length) > 600_000)
                throw new InvalidOperationException("GNM output contains duplicate, unbound or oversized channels.");
            long previous = -1;
            foreach (var key in channel.Keys)
            {
                if (key is null || key.Tick.Value <= previous || key.Tick.Value > source.Clock.Length.Value
                    || key.Value is double value && !Unit(value))
                    throw new InvalidOperationException("GNM output keys need strictly ordered bounded ticks and finite weights.");
                previous = key.Tick.Value;
                observed |= key.Value.HasValue;
            }
        }
        if (!observed) throw new InvalidOperationException("GNM did not return an observed mapped control.");
    }

    static bool GnmName(string name) => name.Length is >= 1 and <= 96 && char.IsAsciiLetterLower(name[0])
        && name.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '_' or '.' or '-');

    static bool Unit(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
}
