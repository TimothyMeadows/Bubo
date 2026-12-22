using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    internal static FileStream CreatePhysicalOutputFile(string path)
    {
        SafeFileHandle file;
        if (OperatingSystem.IsWindows())
        {
            using var parents = new WindowsAncestors(path, path, null);
            file = OpenWindowsChild(parents.Source, Path.GetFileName(path), WindowsOpen.NewOutputFile);
        }
        else if (OperatingSystem.IsLinux())
        {
            using var parent = OpenLinuxParent(Path.GetDirectoryName(path)!);
            const int writeOnly = 1, create = 0x40, exclusive = 0x80, closeOnExec = 0x80000, privateMode = 0x180;
            var descriptor = OpenAtExclusive(parent, Path.GetFileName(path),
                writeOnly | create | exclusive | closeOnExec | LinuxNoFollow(), privateMode);
            if (descriptor < 0) throw MoveError("Linux private output could not be created exclusively", Marshal.GetLastPInvokeError());
            file = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        }
        else
        {
            throw new PlatformNotSupportedException("Protected capture output requires Windows or Linux.");
        }
        try { return new FileStream(file, FileAccess.Write); }
        catch { file.Dispose(); throw; }
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    static extern int OpenAtExclusive(SafeFileHandle directory, string path, int flags, uint mode);
}
