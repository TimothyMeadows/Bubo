using System.Buffers;
using System.Security.Cryptography;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover : IPerformanceProviderBundleStore
{
    PerformanceDirectoryIdentity IPerformanceProviderBundleStore.InspectBundleDirectory(string directory) => Inspect(directory);

    void IPerformanceProviderBundleStore.Materialize(Workspace workspace, ProviderBundle bundle, string payload,
        Action verifyAuthority, CancellationToken cancellation)
    {
        verifyAuthority();
        var source = ClosedToolInventory.Verify(workspace, bundle.SourceRoot, BundleInventory(bundle.SourceRoot, bundle), cancellation);
        PrivateAttemptDirectory.Create(workspace.ResolveWrite(payload));
        var buffer = ArrayPool<byte>.Shared.Rent(65_536);
        try
        {
            foreach (var file in bundle.Files)
            {
                verifyAuthority();
                cancellation.ThrowIfCancellationRequested();
                var from = bundle.SourceRoot + "/" + file.Path;
                var to = workspace.ResolveWrite(payload + "/" + file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                CopyBundleFile(workspace.Resolve(from), to, file, source.Members[from], buffer, verifyAuthority, cancellation);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        VerifyBundlePayload(workspace, bundle, payload, cancellation);
    }

    void IPerformanceProviderBundleStore.VerifyInstalled(Workspace workspace, ProviderBundle bundle, string payload,
        CancellationToken cancellation) => VerifyBundlePayload(workspace, bundle, payload, cancellation);

    byte[] IPerformanceProviderBundleStore.ReadBundleReceipt(string directory, int maximum, CancellationToken cancellation)
    {
        var entries = Directory.EnumerateFileSystemEntries(directory).Take(3).Select(Path.GetFileName).ToArray();
        if (entries.Length != 2 || !entries.Contains("payload", StringComparer.Ordinal)
            || !entries.Contains("receipt.json", StringComparer.Ordinal))
            throw new IOException("The installed performance bundle has an unexpected version-directory inventory.");
        using var input = OpenPhysicalReadFile(Path.Combine(directory, "receipt.json"), requireSingleLink: true);
        var stamp = ReadFileStamp(input.SafeFileHandle);
        if (stamp.Size < 1 || stamp.Size > maximum)
            throw new IOException("The performance bundle receipt exceeds its byte bound.");
        var bytes = new byte[checked((int)stamp.Size)];
        for (var offset = 0; offset < bytes.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = input.Read(bytes.AsSpan(offset, Math.Min(bytes.Length - offset, 65_536)));
            if (count == 0) throw new EndOfStreamException("The performance bundle receipt changed during replay.");
            offset += count;
        }
        if (input.ReadByte() != -1 || ReadFileStamp(input.SafeFileHandle) != stamp)
            throw new IOException("The performance bundle receipt changed during replay.");
        return bytes;
    }

    void IPerformanceProviderBundleStore.WriteBundleReceipt(string path, byte[] contents)
    {
        using var output = CreatePhysicalOutputFile(path);
        output.Write(contents);
        output.Flush(flushToDisk: true);
    }

    static GpuInputIdentity[] BundleInventory(string root, ProviderBundle bundle) =>
        bundle.Files.Select(file => new GpuInputIdentity(root + "/" + file.Path, file.Sha256)).ToArray();

    static void VerifyBundlePayload(Workspace workspace, ProviderBundle bundle, string payload, CancellationToken cancellation)
    {
        var observed = ClosedToolInventory.Verify(workspace, payload, BundleInventory(payload, bundle), cancellation);
        foreach (var file in bundle.Files)
        {
            var name = payload + "/" + file.Path;
            cancellation.ThrowIfCancellationRequested();
            using var input = OpenPhysicalReadFile(workspace.Resolve(name), requireSingleLink: true);
            var stamp = ReadFileStamp(input.SafeFileHandle);
            if (stamp.Size != file.Bytes || observed.Members[name] != stamp)
                throw new IOException("The installed performance bundle changed after verification.");
            if (OperatingSystem.IsLinux() && File.GetUnixFileMode(input.SafeFileHandle) != BundleFileMode(file))
                throw new IOException("The installed performance bundle has a different executable mode.");
        }
    }

    static UnixFileMode BundleFileMode(ProviderBundleFile file) =>
        UnixFileMode.UserRead | UnixFileMode.UserWrite | (file.Executable ? UnixFileMode.UserExecute : (UnixFileMode)0);

    static void CopyBundleFile(string source, string destination, ProviderBundleFile declared, FileStamp expected,
        byte[] buffer, Action verifyAuthority, CancellationToken cancellation)
    {
        using var input = OpenPhysicalReadFile(source, requireSingleLink: true);
        var before = ReadFileStamp(input.SafeFileHandle);
        if (before != expected || before.Size != declared.Bytes)
            throw new IOException("A performance bundle source file changed after its verified inventory.");
        using var output = CreatePhysicalOutputFile(destination);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(output.SafeFileHandle, BundleFileMode(declared));
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var remaining = declared.Bytes; remaining > 0;)
        {
            cancellation.ThrowIfCancellationRequested();
            verifyAuthority();
            var count = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (count == 0) throw new EndOfStreamException("A performance bundle source file ended before its declared length.");
            digest.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
            remaining -= count;
        }
        if (input.ReadByte() != -1 || ReadFileStamp(input.SafeFileHandle) != before
            || Convert.ToHexStringLower(digest.GetHashAndReset()) != declared.Sha256)
            throw new IOException("A performance bundle source file changed during the authorized copy.");
        output.Flush(flushToDisk: true);
    }
}

