using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    internal sealed class Audio2FaceCryptoLease(FileStream descriptor, string identity) : IDisposable
    {
        public string Identity { get; } = identity;
        public void Dispose() => descriptor.Dispose();
    }

    internal static Audio2FaceCryptoLease HoldAudio2FaceCrypto(string path, string sha256, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Holding the Audio2Face OpenSSL companion requires Linux.");
        var descriptor = OpenPhysicalReadFile(path, requireSingleLink: true);
        try
        {
            var admitted = ReadAudio2FaceCryptoStamp(descriptor.SafeFileHandle);
            if (admitted.Size is < 1 or > 8UL * 1024 * 1024 * 1024)
                throw new InvalidOperationException("The inventoried OpenSSL companion exceeds its byte bounds.");

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65_536];
            for (var remaining = admitted.Size; remaining > 0;)
            {
                cancellation.ThrowIfCancellationRequested();
                var count = (int)Math.Min((ulong)buffer.Length, remaining);
                descriptor.ReadExactly(buffer.AsSpan(0, count));
                digest.AppendData(buffer, 0, count);
                remaining -= (ulong)count;
            }
            if (descriptor.ReadByte() != -1 || Convert.ToHexStringLower(digest.GetHashAndReset()) != sha256
                || ReadAudio2FaceCryptoStamp(descriptor.SafeFileHandle) != admitted)
                throw new InvalidOperationException("The physically opened OpenSSL companion differs from its inventoried identity.");
            cancellation.ThrowIfCancellationRequested();
            return new(descriptor, FormattableString.Invariant(
                $"{admitted.DeviceMajor}:{admitted.DeviceMinor}:{admitted.Inode}:{admitted.Size}:{admitted.ChangeSeconds}:{admitted.ChangeNanoseconds}"));
        }
        catch { descriptor.Dispose(); throw; }
    }

    static Audio2FaceCryptoStamp ReadAudio2FaceCryptoStamp(SafeFileHandle file)
    {
        const uint required = 0x385; // STATX_TYPE, STATX_NLINK, STATX_CTIME, STATX_INO, STATX_SIZE
        if (StatX(file, "", 0x1000 /* AT_EMPTY_PATH */, required, out var actual) != 0
            || (actual.Mask & required) != required || (actual.Mode & 0xf000) != 0x8000
            || actual.Inode == 0 || actual.LinkCount != 1)
            throw new IOException("The inventoried OpenSSL companion needs a stable, single-link Linux identity.");
        return new(actual.DeviceMajor, actual.DeviceMinor, actual.Inode, actual.Size,
            actual.ChangeSeconds, actual.ChangeNanoseconds);
    }

    readonly record struct Audio2FaceCryptoStamp(uint DeviceMajor, uint DeviceMinor, ulong Inode, ulong Size,
        long ChangeSeconds, uint ChangeNanoseconds);
}
