using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bubo.Performance.Domain;

public sealed record ProviderBundleDependency(string Id, string Version);
public sealed record ProviderBundleEnvironment(string Abi, string Toolchain, ProviderBundleDependency[] Dependencies,
    string[] BuildSettings, string CacheLayout);
public sealed record ProviderBundleFile(string Path, string Sha256, long Bytes, bool Executable = false);
public sealed record ProviderBundleSummary(string Destination, int FileCount, long TotalBytes);

/// <summary>Describes an existing, versioned provider payload. All environment values are inert provenance.</summary>
public sealed partial record ProviderBundle(string SchemaVersion, string Backend, string Target, string Version,
    string SourceRevision, string ModelRevision, string ModelId, string SourceRoot, ProviderBundleEnvironment Environment,
    string[] Notices, ProviderBundleFile[] Files)
{
    public const string Schema = "bubo-performance-provider-bundle/v1";
    public const string StoreRoot = ".hephaera/.cache/tools/model-to-performance";
    public const string Audio2FaceSourceRevision = "1ca0f02535ed774f5dbcd724a31cd486368dc783";
    public const string GnmSourceRevision = "c665e65c75c016c48e118fa160d2d3db5fcf3de4";
    public const int MaximumFiles = 32_768;
    public const long MaximumFileBytes = 8L * 1024 * 1024 * 1024;
    public const long MaximumBytes = 32L * 1024 * 1024 * 1024;
    const int MaximumDependencies = 1024;
    const int MaximumSettings = 256;

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9._-]{0,78}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionName();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\A[A-Za-z0-9._+@-]{1,255}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PathSegment();

    [GeneratedRegex(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    // Bound collections before the strict performance JSON decoder materializes the records.
    public static void ValidateShape(JsonElement value)
    {
        static int Count(JsonElement parent, string field, int minimum, int maximum)
        {
            if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(field, out var items)
                || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() < minimum || items.GetArrayLength() > maximum)
                throw new JsonException($"Invalid provider bundle {field} inventory.");
            return items.GetArrayLength();
        }

        var count = Count(value, "files", 1, MaximumFiles);
        Count(value, "notices", 1, count);
        if (!value.TryGetProperty("environment", out var environment))
            throw new JsonException("A provider bundle requires an explicit environment.");
        Count(environment, "dependencies", 0, MaximumDependencies);
        Count(environment, "buildSettings", 0, MaximumSettings);
    }

    public ProviderBundleSummary Validate()
    {
        var supported = Backend switch
        {
            "audio2face-3d-regression" or "audio2face-3d-diffusion" =>
                Target is "win-x64" or "linux-x64" && SourceRevision == Audio2FaceSourceRevision,
            "gnm-head" or "gnm-prediction" => Target == "win-x64" && SourceRevision == GnmSourceRevision,
            _ => false
        };
        if (SchemaVersion != Schema || !supported || Version is null || !VersionName().IsMatch(Version)
            || DeviceName().IsMatch(Version) || ModelId is null || !Identifier().IsMatch(ModelId) || !IsText(ModelRevision))
            throw new InvalidOperationException("Select an exact supported provider, target, version, source revision and model.");
        ValidatePath(SourceRoot);
        ValidateEnvironment();
        if (Files is null || Files.Length is < 1 or > MaximumFiles || Notices is null || Notices.Length < 1
            || Notices.Length > Files.Length)
            throw new InvalidOperationException("The provider bundle needs a bounded inventory and explicit notices.");

        var inventory = new Dictionary<string, ProviderBundleFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in Files)
        {
            if (file is null || !Mixer.IsDigest(file.Sha256) || file.Bytes is < 0 or > MaximumFileBytes)
                throw new InvalidOperationException("Each provider file needs a SHA-256 digest and a bounded byte count.");
            ValidatePath(file.Path);
            total = checked(total + file.Bytes);
            if (total > MaximumBytes || !inventory.TryAdd(file.Path, file))
                throw new InvalidOperationException("The provider inventory exceeds its byte budget or repeats a file.");
        }
        ValidateTree(inventory.Keys);
        var notices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Notices)
            if (path is null || !notices.Add(path) || !inventory.TryGetValue(path, out var member) || member.Bytes == 0)
                throw new InvalidOperationException("Each notice must name a distinct nonempty file in the exact inventory.");
        return new ProviderBundleSummary($"{StoreRoot}/{Backend}/{Target}/{Version}", Files.Length, total);
    }

    static bool IsText(string? value) => value is { Length: >= 1 and <= 256 } && value[0] != ' ' && value[^1] != ' '
        && value.All(c => c is >= ' ' and <= '~');

    void ValidateEnvironment()
    {
        if (Environment is null || !IsText(Environment.Abi) || !IsText(Environment.Toolchain) || !IsText(Environment.CacheLayout)
            || Environment.BuildSettings is null || Environment.BuildSettings.Length > MaximumSettings
            || Environment.BuildSettings.Any(setting => !IsText(setting))
            || Environment.Dependencies is null || Environment.Dependencies.Length > MaximumDependencies)
            throw new InvalidOperationException("The provider environment requires bounded, explicit build metadata.");
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in Environment.Dependencies)
            if (dependency?.Id is null || !Identifier().IsMatch(dependency.Id) || !IsText(dependency.Version)
                || !dependencies.Add(dependency.Id))
                throw new InvalidOperationException("Each provider dependency needs a unique identity and version.");
    }

    static void ValidatePath(string path)
    {
        if (path is null || path.Length is < 1 or > 1024 || path.Count(c => c == '/') >= 32
            || path.Split('/').Any(part => !PathSegment().IsMatch(part) || part.EndsWith('.')
                || part.Equals(".git", StringComparison.OrdinalIgnoreCase) || DeviceName().IsMatch(part)))
            throw new InvalidOperationException("Provider content requires canonical relative, portable file paths.");
    }

    static void ValidateTree(IEnumerable<string> paths)
    {
        // Sort the separator before every legal filename character. A directory and all its case
        // variants are then adjacent, without storing a separate string for every ancestor.
        string[] previous = [];
        foreach (var path in paths.OrderBy(name => name.Replace('/', '\0'), StringComparer.OrdinalIgnoreCase))
        {
            var parts = path.Split('/');
            for (var i = 0; i < Math.Min(previous.Length, parts.Length); i++)
            {
                if (!parts[i].Equals(previous[i], StringComparison.OrdinalIgnoreCase)) break;
                if (parts[i] != previous[i] || i == previous.Length - 1 || i == parts.Length - 1)
                    throw new InvalidOperationException("Provider paths cannot alias by case or use a file as a directory.");
            }
            previous = parts;
        }
    }
}
