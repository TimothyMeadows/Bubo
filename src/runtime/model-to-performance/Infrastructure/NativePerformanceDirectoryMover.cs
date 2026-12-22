using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Bubo.Performance.Application;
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

    static SafeFileHandle OpenWindowsVolume(string root)
    {
        if (GetDriveType(root) is 0 or 1 or 4)
            throw new PlatformNotSupportedException("The Windows directory must be on an available local volume.");
        const uint listDirectory = 1, readAttributes = 0x80, shareReadWrite = 3, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFile("\\\\?\\" + root, listDirectory | readAttributes, shareReadWrite, IntPtr.Zero,
            openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw MoveError("Windows volume directory could not be opened with ownership", error);
    }

    enum WindowsOpen { Directory, FrozenDirectory, MoveDirectory, ReadFile, PrivateSnapshot, NewOutputFile, CompletionStage, ObserveCompletion }

    static SafeFileHandle OpenWindowsChild(SafeFileHandle parent, string name, WindowsOpen mode)
    {
        if (name is "" or "." or ".." || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new IOException("A Windows directory lease requires a single canonical basename.");
        const uint readDirectory = 0x1000a1, readFile = 0x100081, delete = 0x10000, writeData = 2;
        const uint synchronousDirectory = 0x00200021, synchronousFile = 0x00200060, deleteOnClose = 0x1000;
        var (access, share, disposition, options) = mode switch
        {
            WindowsOpen.Directory => (readDirectory, 3u, 1u, synchronousDirectory),
            WindowsOpen.FrozenDirectory => (readDirectory, 1u, 1u, synchronousDirectory),
            WindowsOpen.MoveDirectory => (readDirectory | delete, 1u, 1u, synchronousDirectory),
            WindowsOpen.ReadFile => (readFile, 1u, 1u, synchronousFile),
            WindowsOpen.PrivateSnapshot => (readFile | writeData | delete, 0u, 2u, synchronousFile | deleteOnClose),
            WindowsOpen.NewOutputFile => (readFile | writeData, 0u, 2u, synchronousFile),
            WindowsOpen.CompletionStage => (readFile | writeData | delete, 5u, 2u, synchronousFile),
            WindowsOpen.ObserveCompletion => (readFile, 7u, 1u, synchronousFile),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        const uint objectFlags = 0x1040; // OBJ_DONT_REPARSE, OBJ_CASE_INSENSITIVE
        var length = checked((ushort)(name.Length * sizeof(char)));
        var buffer = Marshal.StringToHGlobalUni(name);
        try
        {
            var namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeName>());
            try
            {
                Marshal.StructureToPtr(new UnicodeName { Length = length, MaximumLength = checked((ushort)(length + 2)), Buffer = buffer }, namePointer, false);
                var attributes = new ObjectAttributes { Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = parent.DangerousGetHandle(), ObjectName = namePointer, Attributes = objectFlags };
                var status = NtCreateFile(out var handle, access, ref attributes, out _,
                    IntPtr.Zero, 0, share, disposition, options, IntPtr.Zero, 0);
                GC.KeepAlive(parent);
                if (status == 0 && !handle.IsInvalid) return handle;
                handle?.Dispose();
                var error = unchecked((int)RtlNtStatusToDosError(status));
                if (error is 1 or 50 or 87 or 120)
                    throw new PlatformNotSupportedException("The Windows filesystem cannot open directory children without reparse traversal.");
                throw MoveError("Windows handle-relative directory open failed or refused a reparse point", error);
            }
            finally { Marshal.FreeHGlobal(namePointer); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static Stream OpenSingleLinkInput(string source) => OpenPhysicalReadFile(source, requireSingleLink: true);

    internal static FileStream OpenPhysicalReadFile(string source, Action<string>? beforePhysicalOpen = null,
        bool requireSingleLink = false)
    {
        if (OperatingSystem.IsWindows())
        {
            using var parents = new WindowsAncestors(source, source, beforePhysicalOpen);
            beforePhysicalOpen?.Invoke(source);
            var handle = OpenWindowsChild(parents.Source, Path.GetFileName(source), WindowsOpen.ReadFile);
            try
            {
                if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0
                    || requireSingleLink && info.Links != 1)
                    throw new IOException("The input must be a physical Windows file without reparse points.");
                return new FileStream(handle, FileAccess.Read);
            }
            catch { handle.Dispose(); throw; }
        }
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Protected file admission requires Windows or Linux.");
        using var parent = OpenLinuxParent(Path.GetDirectoryName(source)!, beforePhysicalOpen);
        beforePhysicalOpen?.Invoke(source);
        const int nonBlocking = 0x800, closeOnExec = 0x80000;
        var descriptor = OpenAt(parent.DangerousGetHandle(), Path.GetFileName(source), LinuxNoFollow() | nonBlocking | closeOnExec);
        if (descriptor < 0) throw MoveError("Linux physical input could not be opened", Marshal.GetLastPInvokeError());
        var file = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        try
        {
            var info = LinuxStat(file, "", 0x1000 /* AT_EMPTY_PATH */);
            if ((info.Mode & 0xf000) != 0x8000 || requireSingleLink && info.LinkCount != 1)
                throw new IOException("The input must be a physical regular Linux file.");
            return new FileStream(file, FileAccess.Read);
        }
        catch { file.Dispose(); throw; }
    }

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
        if (!GetFileInformationByHandle(handle, out var info)) throw MoveError("Windows directory identity is unavailable", Marshal.GetLastPInvokeError());
        if ((info.Attributes & 0x410) != 0x10) throw new IOException("The move requires physical Windows directories without reparse points.");
        var ino = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        var creation = ((long)info.CreationHigh << 32) | info.CreationLow;
        return Identity(info.VolumeSerial, ino, checked((creation - UnixEpochFileTime) * 100));
    }

    sealed class WindowsAncestors : IDisposable
    {
        readonly Dictionary<string, SafeFileHandle> handles = new(StringComparer.OrdinalIgnoreCase);
        readonly Action<string>? beforeChildOpen;
        readonly bool freeze;

        internal WindowsAncestors(string source, string destination, Action<string>? beforeChildOpen, bool freeze = false)
        {
            this.beforeChildOpen = beforeChildOpen;
            this.freeze = freeze;
            try
            {
                Source = Hold(Path.GetDirectoryName(source)!);
                Destination = Hold(Path.GetDirectoryName(destination)!);
            }
            catch { Dispose(); throw; }
        }

        internal SafeFileHandle Source { get; }
        internal SafeFileHandle Destination { get; }

        SafeFileHandle Hold(string path)
        {
            if (handles.TryGetValue(path, out var existing)) return existing;
            SafeFileHandle handle;
            if (Path.GetDirectoryName(path) is { } parent)
            {
                var parentHandle = Hold(parent);
                beforeChildOpen?.Invoke(path);
                handle = OpenWindowsChild(parentHandle, Path.GetFileName(path), freeze ? WindowsOpen.FrozenDirectory : WindowsOpen.Directory);
            }
            else handle = OpenWindowsVolume(path);
            handles.Add(path, handle);
            _ = IdentityWindows(handle);
            return handle;
        }

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle.Dispose();
        }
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

    static SafeFileHandle OpenLinuxParent(string directory, Action<string>? beforePhysicalOpen = null)
    {
        const int pathOnly = 0x200000, closeOnExec = 0x80000;
        var flags = pathOnly | closeOnExec | LinuxNoFollow();
        var descriptor = OpenAt(new IntPtr(-100) /* AT_FDCWD */, "/", flags);
        if (descriptor < 0) throw MoveError("Linux filesystem root could not be opened", Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        try
        {
            var current = "/";
            foreach (var segment in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                beforePhysicalOpen?.Invoke(current);
                descriptor = OpenAt(handle.DangerousGetHandle(), segment, flags);
                if (descriptor < 0) throw MoveError("Linux directory ancestry could not be opened", Marshal.GetLastPInvokeError());
                handle.Dispose();
                handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
                var parent = LinuxStat(handle, "", 0x1000 /* AT_EMPTY_PATH */);
                if ((parent.Mode & 0xf000) != 0x4000) throw new IOException("A Linux directory ancestor is a link or non-directory entry.");
            }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    // Linux arm64 declares a different O_NOFOLLOW value from x64.
    static int LinuxNoFollow() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => 0x8000,
        Architecture.X64 => 0x20000,
        _ => throw new PlatformNotSupportedException("Protected Linux file access requires x64 or arm64.")
    };

    static LinuxDirectoryStat LinuxStat(SafeFileHandle parent, string name, int flags)
    {
        const uint required = 0x901; // STATX_TYPE, STATX_INO and STATX_BTIME
        if (StatX(parent, name, flags, required, out var actual) != 0)
            throw MoveError("Linux directory identity is unavailable", Marshal.GetLastPInvokeError());
        return actual;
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

    static IOException MoveError(string message, int error) => new(message + " (" + error + ").", new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    struct WindowsFileInfo
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatusBlock
    {
        internal IntPtr Status;
        internal UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeName
    {
        internal ushort Length, MaximumLength;
        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ObjectAttributes
    {
        internal uint Length;
        internal IntPtr RootDirectory, ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    struct LinuxDirectoryStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint LinkCount;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(80)] internal long BirthSeconds;
        [FieldOffset(88)] internal uint BirthNanoseconds;
        [FieldOffset(96)] internal long ChangeSeconds;
        [FieldOffset(104)] internal uint ChangeNanoseconds;
        [FieldOffset(112)] internal long WriteSeconds;
        [FieldOffset(120)] internal uint WriteNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
    static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInfo info);
    [DllImport("ntdll.dll")]
    static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock status, IntPtr information, uint size, int informationClass);
    [DllImport("ntdll.dll")]
    static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr allocationSize, uint fileAttributes, uint share, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    static extern uint RtlNtStatusToDosError(int status);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    static extern int OpenAt(IntPtr directory, string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    static extern int StatX(SafeFileHandle directory, string path, int flags, uint mask, out LinuxDirectoryStat info);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    static extern int RenameAt2(SafeFileHandle sourceParent, string source, SafeFileHandle destinationParent, string destination, uint flags);
}
