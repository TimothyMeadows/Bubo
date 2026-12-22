namespace Hephaera.AssetProduction;

/// <summary>A compiled adapter owns a verified launch image for the registered tool.</summary>
internal sealed class NativeExecutableLease(string registeredPath, string sha256, string imagePath,
    IDisposable ownership, Action validateImage) : IDisposable
{
    readonly string registeredPath = Path.GetFullPath(registeredPath);
    bool disposed;

    internal string ImagePath => imagePath;

    internal void RequirePath(string executable)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!string.Equals(registeredPath, Path.GetFullPath(executable), OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The owned native image is bound to another registered executable path.");
    }

    internal void Revalidate(string executable, Func<string> verifyRegisteredHash)
    {
        RequirePath(executable);
        if (!string.Equals(sha256, verifyRegisteredHash(), StringComparison.Ordinal))
            throw new InvalidOperationException("The owned native image differs from the exact registered executable.");
        validateImage();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ownership.Dispose();
    }
}
