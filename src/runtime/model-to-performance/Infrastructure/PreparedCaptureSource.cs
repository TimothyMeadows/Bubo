using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Bubo.Performance.Application;
using Hephaera.AssetProduction;
using Microsoft.Win32.SafeHandles;

namespace Bubo.Performance.Infrastructure;

/// <summary>Owns the exact bytes used by the decoder for its entire lifetime.</summary>
internal sealed class PreparedCaptureSource(FileStream stream, string address, bool pipe) : IDisposable
{
    public string Address { get; } = address;
    public Stream? StandardInput => pipe ? stream : null;

    public void Dispose() => stream.Dispose();

    internal static async Task<PreparedCaptureSource> Pin(PreparedCaptureDecode request, CancellationToken cancellation,
        Action<string>? beforeSeal = null)
    {
        if (request.SourceBytes is < 1 or > 2L * 1024 * 1024 * 1024
            || request.SourceSha256 is not { Length: 64 } expected || !expected.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Capture decoding requires the exact bounded source byte identity.");
        await using var source = NativePerformanceDirectoryMover.OpenPhysicalReadFile(request.Source);
        if (OperatingSystem.IsWindows())
        {
            // A newly created, unshared file cannot have an existing writable
            // mapping. The same delete-on-close handle feeds stdin after verification.
            var privateFile = NativePerformanceDirectoryMover.CreatePrivateWindowsSnapshot(Path.GetDirectoryName(request.Pixels)!);
            try
            {
                await CopyVerified(source, privateFile, request.SourceBytes, expected, cancellation);
                privateFile.Position = 0;
                return new(privateFile, "pipe:0", pipe: true);
            }
            catch { await privateFile.DisposeAsync(); throw; }
        }

        var (snapshot, address) = await SealLinux(source, request.SourceBytes, expected, executable: false, cancellation, beforeSeal);
        return new(snapshot, address, pipe: false);
    }

    internal static async Task<NativeExecutableLease> PinExecutable(string path, string expected, CancellationToken cancellation,
        Action? duringImageRevalidation = null)
    {
        const long maximum = 512L * 1024 * 1024;
        if (OperatingSystem.IsWindows())
        {
            var lease = NativePerformanceDirectoryMover.OpenWindowsExecutable(path);
            try
            {
                if (lease.Stream.Length is < 1 or > maximum) throw new InvalidOperationException("The registered decoder image exceeds its byte ceiling.");
                await CopyVerified(lease.Stream, null, lease.Stream.Length, expected, cancellation);
                return new(path, expected, lease.ImagePath, lease, () =>
                {
                    duringImageRevalidation?.Invoke();
                    lease.ValidateLaunchPath();
                });
            }
            catch { lease.Dispose(); throw; }
        }
        await using var executable = NativePerformanceDirectoryMover.OpenPhysicalReadFile(path);
        if (executable.Length is < 1 or > maximum) throw new InvalidOperationException("The registered decoder image exceeds its byte ceiling.");
        var (snapshot, address) = await SealLinux(executable, executable.Length, expected, executable: true, cancellation);
        return new(path, expected, address, snapshot, () => duringImageRevalidation?.Invoke());
    }

    static async Task<(FileStream Snapshot, string Address)> SealLinux(FileStream source, long bytes, string expected, bool executable,
        CancellationToken cancellation, Action<string>? beforeSeal = null)
    {
        // Linux file sharing does not prevent modification. Expose a sealed
        // anonymous descriptor only after hashing the actual sealed contents.
        const uint closeOnExec = 1, allowSealing = 2, allowExecution = 0x10;
        int descriptor;
        try { descriptor = MemfdCreate("bubo-capture", closeOnExec | allowSealing | (executable ? allowExecution : 0)); }
        catch (EntryPointNotFoundException error)
        { throw new PlatformNotSupportedException("Linux capture requires an anonymous sealed file.", error); }
        if (descriptor < 0) throw new PlatformNotSupportedException("Linux capture requires a supported sealable anonymous media and executable file.");
        var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        FileStream snapshot;
        try { snapshot = new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
        try
        {
            await CopyVerified(source, snapshot, bytes, expected, cancellation);
            var uri = FormattableString.Invariant($"/proc/{Environment.ProcessId}/fd/{descriptor}");
            beforeSeal?.Invoke(uri);
            const int addSeals = 1033, getSeals = 1034, immutable = 15; // SEAL, SHRINK, GROW, WRITE
            if (Fcntl(handle, addSeals, immutable) != 0)
                throw new PlatformNotSupportedException("Linux capture could not seal the authorized snapshot.");
            var seals = Fcntl(handle, getSeals, 0);
            if (seals < 0 || (seals & immutable) != immutable)
                throw new PlatformNotSupportedException("Linux capture could not seal the authorized snapshot.");
            snapshot.Position = 0;
            await CopyVerified(snapshot, null, bytes, expected, cancellation);
            if (!File.Exists(uri)) throw new PlatformNotSupportedException("Linux capture requires access to its held proc file descriptor.");
            return (snapshot, uri);
        }
        catch { await snapshot.DisposeAsync(); throw; }
    }

    static async Task CopyVerified(FileStream source, FileStream? snapshot, long expectedBytes, string expectedSha256,
        CancellationToken cancellation)
    {
        if (source.Length != expectedBytes) throw new InvalidOperationException("Capture input length changed before the snapshot.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65_536];
        for (var remaining = expectedBytes; remaining > 0;)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellation);
            if (count == 0) throw new InvalidOperationException("Capture input changed while being snapshotted.");
            digest.AppendData(buffer.AsSpan(0, count));
            if (snapshot is not null) await snapshot.WriteAsync(buffer.AsMemory(0, count), cancellation);
            remaining -= count;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), cancellation) != 0
            || !string.Equals(Convert.ToHexString(digest.GetHashAndReset()), expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The exact private capture input differs from authorized bytes.");
        if (snapshot is not null) await snapshot.FlushAsync(cancellation);
    }

    [DllImport("libc", EntryPoint = "memfd_create", SetLastError = true)]
    static extern int MemfdCreate(string name, uint flags);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    static extern int Fcntl(SafeFileHandle file, int command, int argument);
}
