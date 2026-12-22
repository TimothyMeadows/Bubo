using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Bubo.Performance.Application;
using Hephaera.AssetProduction;
using static Hephaera.AssetProduction.NativeFileCustody;
using Microsoft.Win32.SafeHandles;

namespace Bubo.Performance.Infrastructure;

/// <summary>Moves a directory using a same-filesystem native no-replace operation.</summary>
public sealed partial class NativePerformanceDirectoryMover : IPerformanceDirectoryMover, IPreparedCaptureCompletionStore
{
    const long UnixEpochFileTime = 116_444_736_000_000_000;
    readonly Action? beforeWindowsRename;
    readonly Action<string>? beforeWindowsChildOpen;
    readonly Action? beforeLinuxRename;
    readonly Action? afterLinuxRename;

    public NativePerformanceDirectoryMover() { }

    internal NativePerformanceDirectoryMover(Action? beforeWindowsRename = null, Action<string>? beforeWindowsChildOpen = null,
        Action? beforeLinuxRename = null, Action? afterLinuxRename = null)
    {
        this.beforeWindowsRename = beforeWindowsRename;
        this.beforeWindowsChildOpen = beforeWindowsChildOpen;
        this.beforeLinuxRename = beforeLinuxRename;
        this.afterLinuxRename = afterLinuxRename;
    }

    public bool MoveNoReplace(string source, string destination, PerformanceDirectoryIdentity identity)
    {
        if (!PerformanceDirectoryMove.NativePlatformSupported)
            throw new PlatformNotSupportedException("No native no-replace directory move is available on this platform.");
        if (OperatingSystem.IsWindows()) return MoveWindows(source, destination, identity, beforeWindowsRename, beforeWindowsChildOpen);
        if (OperatingSystem.IsLinux())
        {
            try { return MoveLinux(source, destination, identity, beforeLinuxRename, afterLinuxRename); }
            catch (EntryPointNotFoundException error)
            { throw new PlatformNotSupportedException("This Linux runtime lacks statx or atomic renameat2 support.", error); }
        }
        throw new PlatformNotSupportedException("No native no-replace directory move is available on this platform.");
    }

    internal static PerformanceDirectoryIdentity Inspect(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            using var parents = new WindowsAncestors(directory, directory, null);
            using var handle = OpenWindowsChild(parents.Source, Path.GetFileName(directory), WindowsOpen.Directory);
            return IdentityWindows(handle);
        }
        using var parent = OpenLinuxParent(Path.GetDirectoryName(directory)!);
        return IdentityLinux(parent, Path.GetFileName(directory));
    }

    static PerformanceDirectoryIdentity Identity(ulong device, ulong inode, long birthtimeUnixNanoseconds)
    {
        if (inode == 0) throw new PlatformNotSupportedException("The filesystem does not expose a stable directory identifier.");
        return new PerformanceDirectoryIdentity(device.ToString(CultureInfo.InvariantCulture), inode.ToString(CultureInfo.InvariantCulture),
            birthtimeUnixNanoseconds.ToString(CultureInfo.InvariantCulture));
    }

    static bool MoveWindows(string source, string destination, PerformanceDirectoryIdentity expected, Action? beforeRename,
        Action<string>? beforeChildOpen)
    {
        using var parents = new WindowsAncestors(source, destination, beforeChildOpen);
        beforeChildOpen?.Invoke(source);
        using var handle = OpenWindowsChild(parents.Source, Path.GetFileName(source), WindowsOpen.MoveDirectory);
        if (IdentityWindows(handle) != expected) throw new IOException("The source directory differs from its exact protected physical identity.");
        var destinationParent = parents.Destination;
        var destinationIdentity = IdentityWindows(destinationParent);
        if (destinationIdentity.Device != expected.Device)
            throw new IOException("An atomic directory move requires source and destination on the same volume.");

        if (!RenameWindowsEntry(handle, destinationParent, Path.GetFileName(destination), beforeRename)) return false;
        if (IdentityWindows(handle) != expected || IdentityWindows(destinationParent) != destinationIdentity)
            throw new IOException("The protected Windows source or destination parent changed during the native move.");
        return true;
    }

    static bool RenameWindowsEntry(SafeFileHandle handle, SafeFileHandle destinationParent, string destination, Action? beforeRename = null)
    {
        var bytes = Encoding.Unicode.GetBytes(destination + '\0');
        // FILE_RENAME_INFORMATION places the relative UTF-16 name after the aligned destination parent handle.
        var lengthOffset = 2 * IntPtr.Size;
        var filenameOffset = lengthOffset + sizeof(uint);
        var size = filenameOffset + bytes.Length;
        var information = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(information, 0, 0);
            Marshal.WriteIntPtr(information, IntPtr.Size, destinationParent.DangerousGetHandle());
            Marshal.WriteInt32(information, lengthOffset, bytes.Length - sizeof(char));
            Marshal.Copy(bytes, 0, information + filenameOffset, bytes.Length);
            beforeRename?.Invoke();
            var status = NtSetInformationFile(handle, out _, information, (uint)size, 10 /* FileRenameInformation */);
            if (status == 0) return true;
            if (status == unchecked((int)0xc0000035) /* STATUS_OBJECT_NAME_COLLISION */) return false;
            var error = unchecked((int)RtlNtStatusToDosError(status));
            if (error is 1 or 50 or 87 or 120)
                throw new PlatformNotSupportedException("The Windows filesystem does not support a parent-handle-relative no-replace rename.");
            throw MoveError("Windows parent-handle-relative rename failed", error);
        }
        finally { Marshal.FreeHGlobal(information); }
    }

    public static Stream OpenSingleLinkInput(string source) => NativeFileCustody.OpenSingleLinkInput(source);

    internal static FileStream OpenPhysicalReadFile(string source, Action<string>? beforePhysicalOpen = null,
        bool requireSingleLink = false) => NativeFileCustody.OpenPhysicalReadFile(source, beforePhysicalOpen, requireSingleLink);

    internal static FileStream CreatePrivateWindowsSnapshot(string directory)
    {
        var path = Path.Combine(directory, "private-capture-" + Guid.NewGuid().ToString("N") + ".snapshot");
        using var parents = new WindowsAncestors(path, path, null);
        var handle = OpenWindowsChild(parents.Source, Path.GetFileName(path), WindowsOpen.PrivateSnapshot);
        try { return new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
    }

    static PerformanceDirectoryIdentity IdentityWindows(SafeFileHandle handle)
    {
        var info = WindowsDirectoryInfo(handle);
        var ino = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        var creation = ((long)info.CreationHigh << 32) | info.CreationLow;
        return Identity(info.VolumeSerial, ino, checked((creation - UnixEpochFileTime) * 100));
    }

    static bool MoveLinux(string source, string destination, PerformanceDirectoryIdentity expected, Action? beforeRename, Action? afterRename)
    {
        var sourceParentPath = Path.GetDirectoryName(source)!;
        var destinationParentPath = Path.GetDirectoryName(destination)!;
        using var sourceParent = OpenLinuxParent(sourceParentPath);
        using var destinationParent = OpenLinuxParent(destinationParentPath);
        var sourceParentIdentity = LinuxHandleIdentity(sourceParent);
        var destinationParentIdentity = LinuxHandleIdentity(destinationParent);
        var sourceName = Path.GetFileName(source);
        var destinationName = Path.GetFileName(destination);
        var verified = LinuxStat(sourceParent, sourceName, 0x100 /* AT_SYMLINK_NOFOLLOW */);
        if (LinuxDirectoryIdentity(verified) != expected)
            throw new IOException("The source directory differs from its exact protected physical identity.");
        beforeRename?.Invoke();
        if (!ParentsAreCurrent())
            throw new IOException("A protected Linux directory parent changed before the rename.");
        if (!IsExpectedEntry(sourceParent, sourceName))
            throw new IOException("The protected Linux move source identity changed before the rename.");
        // A trailing slash requires the source entry itself to be a directory at the syscall, even if its name has been swapped.
        if (RenameAt2(sourceParent, sourceName + "/", destinationParent, destinationName, 1 /* RENAME_NOREPLACE */) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 17 /* EEXIST */) return false;
            if (error == 20 /* ENOTDIR */) throw new IOException("The protected Linux move source changed to a non-directory entry.");
            if (error is 22 or 38 or 95)
                throw new PlatformNotSupportedException("The Linux kernel or filesystem does not support atomic no-replace directory moves.");
            throw MoveError("Linux directory rename failed", error);
        }
        afterRename?.Invoke();
        var parentsCurrent = ParentsAreCurrent();
        if (IsExpectedEntry(destinationParent, destinationName))
        {
            if (parentsCurrent) return true;

            // Recover through the original parent handles only while the destination still proves ownership.
            // renameat2 cannot compare inode identity atomically, so also verify what was restored.
            if (IsExpectedEntry(destinationParent, destinationName)
                && RenameAt2(destinationParent, destinationName + "/", sourceParent, sourceName, 1 /* RENAME_NOREPLACE */) == 0
                && IsExpectedEntry(sourceParent, sourceName))
                throw new IOException("A protected Linux directory parent changed after the rename. Linux returned the exact moved entry to its original parent.");
        }
        if (!parentsCurrent)
            throw new IOException("A protected Linux directory parent changed after the rename and the move could not be safely reversed. No publication was confirmed.");
        throw new IOException("Linux could not establish the moved source identity. Recheck both protected paths; no publication was confirmed.");

        bool IsExpectedEntry(SafeFileHandle parent, string name) =>
            TryLinuxEntry(parent, name) is { } entry && IsSameLinuxEntry(verified, entry);

        bool ParentsAreCurrent() => LinuxParentIsCurrent(sourceParentPath, sourceParentIdentity)
            && LinuxParentIsCurrent(destinationParentPath, destinationParentIdentity);
    }

    static PerformanceDirectoryIdentity LinuxHandleIdentity(SafeFileHandle directory) =>
        LinuxDirectoryIdentity(LinuxStat(directory, "", 0x1000 /* AT_EMPTY_PATH */));

    static bool LinuxParentIsCurrent(string path, PerformanceDirectoryIdentity expected)
    {
        try
        {
            using var current = OpenLinuxParent(path);
            return LinuxHandleIdentity(current) == expected;
        }
        catch (Exception error) when (error is IOException or PlatformNotSupportedException) { return false; }
    }

    static PerformanceDirectoryIdentity IdentityLinux(SafeFileHandle parent, string name)
        => LinuxDirectoryIdentity(LinuxStat(parent, name, 0x100 /* AT_SYMLINK_NOFOLLOW */));

    static PerformanceDirectoryIdentity LinuxDirectoryIdentity(LinuxDirectoryStat info)
    {
        if ((info.Mode & 0xf000) != 0x4000) throw new IOException("The source must be a physical Linux directory.");
        if (!LinuxEntryHasIdentity(info)) throw new PlatformNotSupportedException("The Linux filesystem lacks stable directory birthtime or inode evidence.");
        return LinuxPhysicalIdentity(info);
    }

    static LinuxDirectoryStat? TryLinuxEntry(SafeFileHandle parent, string name) =>
        StatX(parent, name, 0x100 /* AT_SYMLINK_NOFOLLOW */, 0x901, out var info) == 0 ? info : null;

    static bool LinuxEntryHasIdentity(LinuxDirectoryStat info) => (info.Mask & 0x901) == 0x901 && info.Inode != 0;

    static bool IsSameLinuxEntry(LinuxDirectoryStat expected, LinuxDirectoryStat observed) =>
        LinuxEntryHasIdentity(expected) && LinuxEntryHasIdentity(observed)
        && (expected.Mode & 0xf000) == (observed.Mode & 0xf000) && expected.Inode == observed.Inode
        && expected.DeviceMajor == observed.DeviceMajor && expected.DeviceMinor == observed.DeviceMinor
        && expected.BirthSeconds == observed.BirthSeconds && expected.BirthNanoseconds == observed.BirthNanoseconds;

    static PerformanceDirectoryIdentity LinuxPhysicalIdentity(LinuxDirectoryStat info)
    {
        ulong major = info.DeviceMajor, minor = info.DeviceMinor;
        var device = ((major & 0xfff) << 8) | (minor & 0xff) | ((minor & ~0xfful) << 12) | ((major & ~0xffful) << 32);
        return Identity(device, info.Inode, checked(info.BirthSeconds * 1_000_000_000 + info.BirthNanoseconds));
    }

    [DllImport("ntdll.dll")]
    static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock status, IntPtr information, uint size, int informationClass);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    static extern int RenameAt2(SafeFileHandle sourceParent, string source, SafeFileHandle destinationParent, string destination, uint flags);
}
