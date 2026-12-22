namespace Hephaera.AssetProduction;

internal static class ClosedToolInventory
{
    internal const int MaximumFiles = 32_768;
    const long Gib = 1024L * 1024 * 1024;
    static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static HashSet<string> Verify(Workspace workspace, string root, IReadOnlyList<GpuInputIdentity> inventory,
        CancellationToken cancellation)
    {
        if (inventory.Count is < 1 or > MaximumFiles)
            throw new InvalidOperationException("Closed tool inventory exceeds its file count bound.");
        var paths = Paths;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (workspace.Relative(root) != root)
            throw new InvalidOperationException("A closed tool root needs a canonical project-relative path.");
        var files = new HashSet<string>(paths);
        var directories = new HashSet<string>(paths) { root };
        long bytes = 0;
        foreach (var file in inventory)
        {
            cancellation.ThrowIfCancellationRequested();
            if (file.Path is null || !file.Path.StartsWith(root + "/", comparison) || workspace.Relative(file.Path) != file.Path
                || !files.Add(file.Path) || file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("The installed tool inventory has a duplicate or invalid member.");
            for (var parent = Parent(file.Path); !paths.Equals(parent, root) && directories.Add(parent); parent = Parent(parent)) { }
            var info = new FileInfo(workspace.Resolve(file.Path));
            if (!info.Exists || info.Length > 8 * Gib || (bytes += info.Length) > 32 * Gib
                || workspace.HashProjectFile(file.Path) != file.Sha256)
                throw new InvalidOperationException("The installed tool closure differs from its exact inventory or size bound.");
        }
        var remainingFiles = new HashSet<string>(files, paths);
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
                var seen = (attributes & FileAttributes.Directory) != 0 ? remainingDirectories.Remove(path) : remainingFiles.Remove(path);
                if (!seen) throw new InvalidOperationException("The installed tool closure contains an unexpected entry or entry kind.");
            }
        }
        if (remainingFiles.Count != 0 || remainingDirectories.Count != 0)
            throw new InvalidOperationException("The installed tool closure is missing an expected entry.");
        return directories;
    }

    static string Parent(string path) => path[..path.LastIndexOf('/')];
}
