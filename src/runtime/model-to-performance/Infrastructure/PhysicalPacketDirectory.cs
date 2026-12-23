using System.ComponentModel;
using System.Runtime.InteropServices;
using Bubo.Performance.Application;
using Microsoft.Win32.SafeHandles;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    internal sealed class PhysicalPacketDirectory : IDisposable
    {
        readonly string path;
        readonly PerformanceDirectoryIdentity parent;
        readonly SafeFileHandle handle;

        PhysicalPacketDirectory(string path, PerformanceDirectoryIdentity parent, SafeFileHandle handle,
            PerformanceDirectoryIdentity identity)
        {
            this.path = path;
            this.parent = parent;
            this.handle = handle;
            Identity = identity;
        }

        public PerformanceDirectoryIdentity Identity { get; }

        public static PhysicalPacketDirectory? TryOpen(string path, PerformanceDirectoryIdentity parent,
            PerformanceDirectoryIdentity? expected)
        {
            var name = Path.GetFileName(path);
            SafeFileHandle? owned;
            if (OperatingSystem.IsWindows())
            {
                using var ancestry = new WindowsAncestors(path, path, null);
                if (IdentityWindows(ancestry.Source) != parent) throw Changed();
                try { owned = OpenWindowsChild(ancestry.Source, name, WindowsOpen.Directory); }
                catch (IOException error) when (MissingWindows(error)) { owned = null; }
            }
            else if (OperatingSystem.IsLinux())
            {
                using var ancestry = OpenLinuxParent(Path.GetDirectoryName(path)!);
                if (LinuxHandleIdentity(ancestry) != parent) throw Changed();
                const int pathOnly = 0x200000, closeOnExec = 0x80000;
                owned = OpenLinuxChild(ancestry, name, pathOnly | closeOnExec);
            }
            else throw new PlatformNotSupportedException("Audio2Face packet custody requires Windows or Linux.");
            if (owned is null)
            {
                if (expected is not null) throw Changed();
                return null;
            }
            try
            {
                var identity = OperatingSystem.IsWindows() ? IdentityWindows(owned) : LinuxHandleIdentity(owned);
                if (expected is not null && identity != expected) throw Changed();
                return new(path, parent, owned, identity);
            }
            catch { owned.Dispose(); throw; }
        }

        public async ValueTask<FileStream?> TryOpenRead(string name, CancellationToken cancellation)
        {
            SafeFileHandle? file;
            if (OperatingSystem.IsWindows())
            {
                // An atomically renamed packet can be visible while Windows still holds a
                // conflicting publication handle. Keep the original share mode and directory.
                for (var delay = 10; ; delay *= 2)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try { file = OpenWindowsChild(handle, name, WindowsOpen.ReadFile); break; }
                    catch (IOException error) when (MissingWindows(error)) { return null; }
                    catch (IOException error) when (delay <= 160 && error.InnerException is Win32Exception { NativeErrorCode: 32 })
                    {
                        await Task.Delay(delay, cancellation);
                    }
                }
            }
            else
            {
                const int nonBlocking = 0x800, closeOnExec = 0x80000;
                file = OpenLinuxChild(handle, name, nonBlocking | closeOnExec);
                if (file is null) return null;
            }
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (!GetFileInformationByHandle(file, out var info) || (info.Attributes & 0x410) != 0 || info.Links != 1)
                        throw new IOException("An Audio2Face packet must be a single-link physical Windows file.");
                }
                else
                {
                    var info = LinuxStat(file, "", 0x1000 /* AT_EMPTY_PATH */);
                    if ((info.Mode & 0xf000) != 0x8000 || info.LinkCount != 1)
                        throw new IOException("An Audio2Face packet must be a single-link physical Linux file.");
                }
                return new FileStream(file, FileAccess.Read);
            }
            catch { file.Dispose(); throw; }
        }

        public IEnumerable<string> Names()
        {
            var inventory = OperatingSystem.IsLinux()
                ? FormattableString.Invariant($"/proc/self/fd/{handle.DangerousGetHandle()}")
                : path;
            return Directory.EnumerateFileSystemEntries(inventory).Select(Path.GetFileName)!;
        }

        public void VerifyCurrent()
        {
            using var current = TryOpen(path, parent, Identity);
        }

        public void Dispose() => handle.Dispose();

        static SafeFileHandle? OpenLinuxChild(SafeFileHandle parent, string name, int flags)
        {
            var descriptor = OpenAt(parent.DangerousGetHandle(), name, flags | LinuxNoFollow());
            if (descriptor >= 0) return new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
            var error = Marshal.GetLastPInvokeError();
            if (error == 2 /* ENOENT */) return null;
            throw MoveError("An Audio2Face packet entry could not be opened safely", error);
        }

        static bool MissingWindows(IOException error) => error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 };

        static IOException Changed() => new("The retained physical Audio2Face packet directory or its attempt changed.");
    }
}
