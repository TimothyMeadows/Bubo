using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    internal sealed class WindowsExecutableLease(FileStream stream, string path, IDisposable ancestors) : IDisposable
    {
        internal FileStream Stream { get; } = stream;
        internal string ImagePath { get; } = path;

        internal void ValidateLaunchPath()
        {
            // The Win32 loader accepts a local drive path, which must still
            // resolve to the held physical file just before process creation.
            var source = ImagePath[4..];
            using var currentParents = new WindowsAncestors(source, source, null);
            using var current = OpenWindowsChild(currentParents.Source, Path.GetFileName(source), WindowsOpen.ReadFile);
            if (ExecutableIdentity(Stream.SafeFileHandle) != ExecutableIdentity(current))
                throw new IOException("The Windows decoder launch path no longer names the bound image.");
        }

        public void Dispose()
        {
            Stream.Dispose();
            ancestors.Dispose();
        }
    }

    internal static WindowsExecutableLease OpenWindowsExecutable(string source)
    {
        var parents = new WindowsAncestors(source, source, null, freeze: true);
        try
        {
            var handle = OpenWindowsChild(parents.Source, Path.GetFileName(source), WindowsOpen.ReadFile);
            try
            {
                _ = ExecutableIdentity(handle);
                var filesystem = new StringBuilder(32);
                if (!GetVolumeInformationByHandle(handle, null, 0, out _, out _, out _, filesystem, (uint)filesystem.Capacity)
                    || !filesystem.ToString().Equals("NTFS", StringComparison.Ordinal))
                    throw new PlatformNotSupportedException("Windows decoder image ownership requires local NTFS.");
                var physical = new StringBuilder(32_768);
                var length = GetFinalPathNameByHandle(handle, physical, (uint)physical.Capacity, 0);
                if (length == 0 || length >= physical.Capacity)
                    throw new IOException("The registered decoder's physical volume path is unavailable.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                var launch = physical.ToString();
                if (launch.Length < 8 || !launch.StartsWith("\\\\?\\", StringComparison.Ordinal)
                    || !char.IsAsciiLetter(launch[4]) || launch[5] != ':' || launch[6] != '\\'
                    || GetDriveType(launch[4..7]) != 3 /* DRIVE_FIXED */)
                    throw new PlatformNotSupportedException("The Windows decoder requires a canonical fixed local drive path.");
                // Nonempty ancestor directories cannot become NTFS redirecting
                // links. The held image and directory handles do not share deletion.
                return new(new FileStream(handle, FileAccess.Read), launch, parents);
            }
            catch { handle.Dispose(); throw; }
        }
        catch { parents.Dispose(); throw; }
    }

    static (uint volume, uint high, uint low) ExecutableIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0)
            throw new IOException("The registered decoder must be a regular Windows executable.");
        return (info.VolumeSerial, info.IndexHigh, info.IndexLow);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, StringBuilder? volume, uint volumeSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder filesystem, uint filesystemSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
