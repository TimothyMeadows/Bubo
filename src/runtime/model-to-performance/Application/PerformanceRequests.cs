using System.Text.Json;
using System.Text.RegularExpressions;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed record PerformanceRequest(string SchemaVersion, string RequestId, string Operation,
    FileIdentity? Recipe = null, string? Output = null, FileIdentity? Manifest = null,
    FileIdentity? ParentManifest = null, FileIdentity? Source = null, string? Blender = null,
    string? BodyClip = null, FileIdentity? Authorization = null, FileIdentity? RigReview = null,
    AudioInterval? Audio = null, SpeechRequest? Speech = null, FileIdentity? BakeReceipt = null,
    GnmRequest? Gnm = null, BufferedStreamRequest? Stream = null, FileIdentity? ContactProbes = null,
    PerformanceRegistrationRequest? Registration = null, FileIdentity? Calibration = null,
    PerformanceDirectoryMove? DirectoryMove = null)
{
    public PrepareCaptureRequest? PrepareCapture { get; init; }
    public ContactTimingRequest? ContactTiming { get; init; }
    public FileIdentity? RigPreparation { get; init; }
    public PerformanceBundleProvisionRequest? BundleProvision { get; init; }
}

public sealed record ContactTimingRequest(FileIdentity Report, FileIdentity Probes, FileIdentity Annotations);

public sealed record PerformanceRegistrationRequest(string Backend, FileIdentity Installation, FileIdentity Terms,
    FileIdentity[]? Notices = null);

public sealed record PerformanceBundleProvisionRequest(FileIdentity Bundle, FileIdentity? Authorization = null);

public sealed record BufferedStreamRequest(bool OptIn, FileIdentity Open, string Endpoint)
{
    public string? Profile { get; init; }
}

public sealed record AudioInterval(string AssetId, Tick PlayableStart, Tick PlayableEnd);

internal sealed record Manifest(string SchemaVersion, string Task, string Directory, string Mode,
    string HostPolicySha256, string RuntimeBuildSha256, FileIdentity Recipe, FileIdentity? ParentManifest = null);

internal sealed record CompositionReceipt(string SchemaVersion, FileIdentity Manifest, FileIdentity Curves,
    string RigFingerprint, int Channels);

public sealed record PerformanceExecution<T>(string RequestId, string RequestSha256, T Data);

internal static partial class PerformanceRequests
{
    internal static readonly string[] Operations = ["doctor", "setup", "provision", "init", "inspect", "status",
        "prepare-rig", "prepare-rig-copy", "calibrate", "compose", "bake", "export", "validate", "verify-package", "speech", "poses", "capture",
        "prepare-capture", "stream", "contact-qa", "contact-timing", "move-directory"];

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,79}\\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Id();

    internal static void ValidateShape(JsonElement request)
    {
        // Omission is the only representation of an inapplicable request field.
        // Canonical track keys separately allow explicit null for missing samples.
        if (request.ValueKind != JsonValueKind.Object
            || request.EnumerateObject().Any(property => property.Value.ValueKind == JsonValueKind.Null))
            throw new InvalidOperationException("Performance requests require an object with no explicitly null fields.");
        if (request.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.Object
            && stream.TryGetProperty("profile", out var profile) && profile.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("Omit the stream profile for prepared playback or supply a declared profile string.");
        if (request.TryGetProperty("registration", out var registration) && registration.ValueKind == JsonValueKind.Object
            && registration.TryGetProperty("notices", out _) && registration.TryGetProperty("backend", out var backend)
            && backend.ValueKind == JsonValueKind.String && backend.GetString() is "gnm-head" or "gnm-prediction")
            throw new InvalidOperationException("GNM registration uses installation-declared notices and must omit the request notices field.");
        if (request.TryGetProperty("bundleProvision", out var provision) && provision.ValueKind == JsonValueKind.Object
            && provision.TryGetProperty("authorization", out var bundleAuthorization) && bundleAuthorization.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Omit bundle authorization for an unsigned plan or supply an exact authorization reference.");
    }

    internal static void ValidateRecipeShape(JsonElement recipe)
    {
        if (recipe.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("A recipe must be an object.");
        var extended = recipe.TryGetProperty("schemaVersion", out var version)
            && version.ValueKind == JsonValueKind.String && version.GetString() == Mixer.RecipeV2;
        var hasProfile = recipe.TryGetProperty("expressionResidual", out var profile);
        if (extended != hasProfile || hasProfile && profile.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Only a v2 recipe can declare an expression residual profile, and it must be an object.");
    }

    internal static void Validate(PerformanceRequest request, string operation)
    {
        if (request.SchemaVersion != "bubo-performance-request/v1" || request.Operation != operation
            || request.RequestId is null || !Id().IsMatch(request.RequestId) || !Operations.Contains(operation))
            throw new InvalidOperationException("Performance request schema, operation or request identity differs.");
        var init = operation == "init";
        var gnm = operation is "poses" or "capture";
        var rigCopy = operation == "prepare-rig-copy";
        var stage = !init && !gnm && !rigCopy && operation is not ("doctor" or "setup" or "provision" or "speech" or "prepare-capture" or "stream" or "move-directory");
        var native = operation is "prepare-rig" or "bake" || rigCopy;
        var bake = operation == "bake";
        if (stage != (request.Manifest is not null) || init != (request.Recipe is not null)
            || init != (request.Output is not null) || !init && request.ParentManifest is not null
            || native != (request.Source is not null) || native != (request.Blender is not null)
            || native != (request.Authorization is not null) || (bake || rigCopy) != (request.RigReview is not null)
            || rigCopy != (request.RigPreparation is not null)
            || !bake && (request.BodyClip is not null || request.Audio is not null)
            || request.BakeReceipt is not null && operation is not ("bake" or "export" or "verify-package" or "validate" or "status" or "contact-qa" or "contact-timing")
            || request.BakeReceipt is null && operation is ("export" or "verify-package" or "contact-qa" or "contact-timing")
            || (operation == "speech") != (request.Speech is not null) || gnm != (request.Gnm is not null)
            || (operation == "prepare-capture") != (request.PrepareCapture is not null)
            || (operation == "stream") != (request.Stream is not null)
            || (operation == "move-directory") != (request.DirectoryMove is not null)
            || (request.Registration is not null || request.BundleProvision is not null) && operation is not ("setup" or "provision")
            || request.Registration is not null && request.BundleProvision is not null
            || request.Registration is null && request.BundleProvision is null && operation == "provision"
            || (operation == "contact-qa") != (request.ContactProbes is not null)
            || (operation == "contact-timing") != (request.ContactTiming is not null)
            || (operation == "calibrate") != (request.Calibration is not null))
            throw new InvalidOperationException("Performance request has missing or operation-inapplicable fields.");
        if (request.Blender is { } blender && !Path.IsPathFullyQualified(blender))
            throw new InvalidOperationException("Performance Blender selection must be an exact absolute executable.");
        if (request.BodyClip is { } clip && (clip.Length is < 1 or > 128 || clip.Any(char.IsControl) || clip == "PerformanceFace"))
            throw new InvalidOperationException("Invalid exact body clip name.");
    }
}
