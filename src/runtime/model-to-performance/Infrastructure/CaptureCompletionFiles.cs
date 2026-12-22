using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Microsoft.Win32.SafeHandles;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    IPreparedCaptureFileSet IPreparedCaptureCompletionStore.HoldFiles(IReadOnlyList<string> paths) => new CaptureCompletionFiles(paths);

    sealed class CaptureCompletionFiles : IPreparedCaptureFileSet
    {
        readonly List<(string Path, FileStream Stream, FileStamp Stamp)> files = [];

        internal CaptureCompletionFiles(IReadOnlyList<string> paths)
        {
            try
            {
                foreach (var path in paths.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    var stream = OpenPhysicalReadFile(path);
                    try { files.Add((path, stream, ReadStamp(stream.SafeFileHandle))); }
                    catch { stream.Dispose(); throw; }
                }
            }
            catch { Dispose(); throw; }
        }

        public void VerifyCurrent()
        {
            foreach (var (path, stream, admitted) in files)
            {
                using var current = OpenPhysicalReadFile(path);
                if (ReadStamp(stream.SafeFileHandle) != admitted || ReadStamp(current.SafeFileHandle) != admitted)
                    throw new InvalidOperationException("Capture inputs, authority or outputs changed during receipt verification.");
            }
        }

        public void Dispose()
        {
            foreach (var file in files) file.Stream.Dispose();
        }

        static FileStamp ReadStamp(SafeFileHandle handle)
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0)
                    throw new IOException("The protected capture file identity is unavailable.");
                var inode = ((ulong)info.IndexHigh << 32) | info.IndexLow;
                var birth = ((long)info.CreationHigh << 32) | info.CreationLow;
                var write = ((long)info.WriteHigh << 32) | info.WriteLow;
                var length = ((ulong)info.SizeHigh << 32) | info.SizeLow;
                return new(Identity(info.VolumeSerial, inode, checked((birth - UnixEpochFileTime) * 100)),
                    length, info.Links, write, 0, 0, 0);
            }
            const uint required = 0xbc5; // Type, links, mtime, ctime, inode, size and birth time.
            if (StatX(handle, "", 0x1000 /* AT_EMPTY_PATH */, required, out var stat) != 0
                || (stat.Mask & required) != required || (stat.Mode & 0xf000) != 0x8000 || stat.Inode == 0)
                throw new IOException("The protected capture file lacks Linux physical identity and change metadata.");
            return new(LinuxPhysicalIdentity(stat), stat.Size, stat.LinkCount,
                stat.WriteSeconds, stat.WriteNanoseconds, stat.ChangeSeconds, stat.ChangeNanoseconds);
        }

        readonly record struct FileStamp(PerformanceDirectoryIdentity Identity, ulong Size, uint Links,
            long WriteTime, uint WriteFraction, long ChangeTime, uint ChangeFraction);
    }
}
