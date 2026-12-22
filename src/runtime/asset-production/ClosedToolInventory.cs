namespace Hephaera.AssetProduction;

internal static class ClosedToolInventory
{
    internal const int MaximumFiles = 32_768;
    const long Gib = 1024L * 1024 * 1024;
    static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal sealed record Observation(IReadOnlySet<string> Directories, IReadOnlyDictionary<string, NativeFileCustody.FileStamp> Members);

    internal static Observation Verify(Workspace workspace, string root, IReadOnlyList<GpuInputIdentity> inventory,
        CancellationToken cancellation, Observation? reserved = null)
    {
        if (inventory.Count is < 1 or > MaximumFiles)
            throw new InvalidOperationException("Closed tool inventory exceeds its file count bound.");
        if (reserved is not null && reserved.Members.Count != inventory.Count)
            throw new InvalidOperationException("The installed tool inventory count changed across reservation.");
        var paths = Paths;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (workspace.Relative(root) != root)
            throw new InvalidOperationException("A closed tool root needs a canonical project-relative path.");
        var files = new Dictionary<string, NativeFileCustody.FileStamp>(paths);
        var directories = new HashSet<string>(paths) { root };
        long bytes = 0;
        foreach (var file in inventory)
        {
            cancellation.ThrowIfCancellationRequested();
            if (file.Path is null || !file.Path.StartsWith(root + "/", comparison) || workspace.Relative(file.Path) != file.Path
                || files.ContainsKey(file.Path) || file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("The installed tool inventory has a duplicate or invalid member.");
            for (var parent = Parent(file.Path); !paths.Equals(parent, root) && directories.Add(parent); parent = Parent(parent)) { }
            var info = new FileInfo(workspace.Resolve(file.Path));
            if (!info.Exists)
                throw new InvalidOperationException("The installed tool closure differs from its exact inventory or size bound.");
            var (digest, stamp) = workspace.HashClosedToolFile(file.Path, Math.Min(8 * Gib, 32 * Gib - bytes), cancellation);
            if (digest != file.Sha256)
                throw new InvalidOperationException("The installed tool closure differs from its exact inventory or size bound.");
            if (reserved is not null && (!reserved.Members.TryGetValue(file.Path, out var selected) || stamp != selected))
                throw new InvalidOperationException("The installed tool member's verified physical identity changed across reservation.");
            files.Add(file.Path, stamp);
            bytes += stamp.Size;
        }
        var remainingFiles = new HashSet<string>(files.Keys, paths);
        var remainingDirectories = new HashSet<string>(directories, paths);
        remainingDirectories.Remove(root);
        foreach (var folder in directories)
        {
            cancellation.ThrowIfCancellationRequested();
            var directory = workspace.Resolve(folder);
            if (!Directory.Exists(directory))
                throw new InvalidOperationException("The installed tool closure is missing an expected directory.");
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellation.ThrowIfCancellationRequested();
                var path = workspace.Relative(item);
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("The installed tool closure contains an unexpected linked entry.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (remainingDirectories.Remove(path)) continue;
                }
                else if (remainingFiles.Remove(path))
                {
                    if (NativeFileCustody.ReadFileStamp(item) != files[path])
                        throw new InvalidOperationException("The installed tool member's verified physical identity or change time differs.");
                    continue;
                }
                throw new InvalidOperationException("The installed tool closure contains an unexpected entry or entry kind.");
            }
        }
        if (remainingFiles.Count != 0 || remainingDirectories.Count != 0)
            throw new InvalidOperationException("The installed tool closure is missing an expected entry.");
        return new(directories, files);
    }

    static string Parent(string path) => path[..path.LastIndexOf('/')];
}
