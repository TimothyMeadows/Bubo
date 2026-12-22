using System.ComponentModel;
using System.Runtime.InteropServices;
using HostExecutionContext = Bubo.Host.HostExecutionContext;
using Microsoft.Win32.SafeHandles;

namespace Hephaera.AssetProduction;

/// <summary>Opens physical files through held native directory ancestors.</summary>
public static class NativeFileCustody
{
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

    internal enum WindowsOpen { Directory, FrozenDirectory, MoveDirectory, ReadFile, FileIdentity, PrivateSnapshot, NewOutputFile, CompletionStage, ObserveCompletion }

    internal static SafeFileHandle OpenWindowsChild(SafeFileHandle parent, string name, WindowsOpen mode)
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
            WindowsOpen.FileIdentity => (0x100080u, 7u, 1u, synchronousFile),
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

    internal static string[] RegisteredPrivateWaves(HostExecutionContext context) => context.References
        .Where(reference => reference.Kind == "input" && reference.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        .Select(reference => Path.GetFullPath(reference.Path, context.Root)).ToArray();

    internal static FileStream OpenDistinctDependency(string path, WaveReferenceGuard custody, bool requireSingleLink = false)
    {
        if (custody.IsRegisteredWave(path))
            throw new IOException("A private WAV cannot be read as an ordinary native dependency.");
        return custody.OpenChecked(path, requireSingleLink);
    }

    internal sealed class WaveReferenceGuard
    {
        readonly Dictionary<string, (ulong Device, ulong Index)> originals =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        internal string[] PrivateWaves
        {
            set
            {
                if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
                foreach (var wave in value)
                    if (!originals.ContainsKey(wave))
                        originals.Add(wave, ReadPhysicalIdentity(wave));
            }
        }

        internal bool IsRegisteredWave(string path) => originals.ContainsKey(path);
        internal bool HasWaves => originals.Count != 0;

        internal FileStream OpenChecked(string path, bool requireSingleLink)
        {
            var stream = OpenPhysicalReadFile(path, requireSingleLink: requireSingleLink);
            try { Verify(path, stream); return stream; }
            catch { stream.Dispose(); throw; }
        }

        internal void Verify(string path, Stream opened)
        {
            if (originals.Count == 0) return;
            var actual = PhysicalIdentity(opened);
            if (originals.TryGetValue(path, out var original))
            {
                if (actual != original) throw new IOException("The registered private WAV changed its physical identity.");
                return;
            }
            if (originals.ContainsValue(actual))
                throw new IOException("A registered metadata reference or native dependency aliases a private WAV.");
            if (actual != ReadPhysicalIdentity(path))
                throw new IOException("The held metadata descriptor differs from the selected physical file.");
        }
    }

    public static (ulong Device, ulong Index) PhysicalIdentity(Stream stream)
    {
        if (stream is not FileStream physical)
            throw new IOException("A protected reference requires a held physical file descriptor.");
        var identity = OpenedFileIdentity(physical.SafeFileHandle);
        return (identity.Device, identity.Index);
    }

    static (ulong Device, ulong Index) ReadPhysicalIdentity(string source)
    {
        using var file = OpenFileIdentity(source);
        var identity = OpenedFileIdentity(file);
        return (identity.Device, identity.Index);
    }

    static SafeFileHandle OpenFileIdentity(string source)
    {
        if (OperatingSystem.IsWindows())
        {
            using var parents = new WindowsAncestors(source, source, null);
            return OpenWindowsChild(parents.Source, Path.GetFileName(source), WindowsOpen.FileIdentity);
        }
        using var parent = OpenLinuxParent(Path.GetDirectoryName(source)!, null);
        const int pathOnly = 0x200000, closeOnExec = 0x80000;
        var descriptor = OpenAt(parent.DangerousGetHandle(), Path.GetFileName(source), LinuxNoFollow() | pathOnly | closeOnExec);
        if (descriptor < 0) throw MoveError("Linux physical reference could not be inspected", Marshal.GetLastPInvokeError());
        return new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
    }

    internal readonly record struct FileStamp(ulong Device, ulong IndexLow, ulong IndexHigh, long Size,
        long Changed, uint ChangedFraction, long Written, uint WrittenFraction)
    {
        internal (ulong, ulong, ulong) PhysicalId => (Device, IndexLow, IndexHigh);
    }

    internal static FileStamp ReadFileStamp(string source)
    {
        using var file = OpenFileIdentity(source);
        return ReadFileStamp(file);
    }

    internal static FileStamp ReadFileStamp(SafeFileHandle file)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(file, out var identity) || (identity.Attributes & 0x410) != 0 || identity.Links == 0
                || !GetFileInformationByHandleEx(file, 0 /* FileBasicInfo */, out var times, (uint)Marshal.SizeOf<WindowsFileTimes>()))
                throw new IOException("The tool member needs a physical regular Windows file with observable change time.");
            var queried = GetWindowsFileId(file, 18 /* FileIdInfo */, out var id, (uint)Marshal.SizeOf<WindowsFileId>());
            return WindowsFileStamp(identity, times, queried ? id : null);
        }
        const uint required = 0x3c5; // type, link count, write/change time, inode, size
        if (StatX(file, "", 0x1000 /* AT_EMPTY_PATH */, required, out var stat) != 0 || (stat.Mask & required) != required
            || (stat.Mode & 0xf000) != 0x8000 || stat.LinkCount == 0)
            throw new IOException("The tool member needs a physical regular Linux file with observable change time.");
        return new(((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode, 0,
            checked((long)stat.Size), stat.ChangeSeconds, stat.ChangeNanoseconds, stat.WriteSeconds, stat.WriteNanoseconds);
    }

    internal static FileStamp WindowsFileStamp(WindowsFileInfo file, WindowsFileTimes times, WindowsFileId? id)
    {
        // A legacy file index cannot resolve the full identity on ReFS.
        if (id is not { } physical || (physical.IndexLow == 0 && physical.IndexHigh == 0))
            throw new IOException("The tool member needs an available full Windows physical file ID.");
        return new(physical.VolumeSerial, physical.IndexLow, physical.IndexHigh,
            checked((long)(((ulong)file.SizeHigh << 32) | file.SizeLow)), times.Changed, 0, times.Written, 0);
    }

    static (ulong Device, ulong Index, uint Links) OpenedFileIdentity(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0 || info.Links == 0)
                throw new IOException("The opened reference must be a physical regular Windows file.");
            return (info.VolumeSerial, ((ulong)info.IndexHigh << 32) | info.IndexLow, info.Links);
        }
        var stat = LinuxStat(handle, "", 0x1000 /* AT_EMPTY_PATH */);
        if ((stat.Mask & 0x105) != 0x105 || (stat.Mode & 0xf000) != 0x8000 || stat.LinkCount == 0)
            throw new IOException("The opened reference must be a physical regular Linux file.");
        return (((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode, stat.LinkCount);
    }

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
                    throw new IOException(requireSingleLink ? "The input must be a single-link physical Windows file."
                        : "The input must be a physical Windows file without reparse points.");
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
            if ((info.Mode & 0xf000) != 0x8000 || requireSingleLink && ((info.Mask & 4) == 0 || info.LinkCount != 1))
                throw new IOException(requireSingleLink ? "The input must be a single-link physical Linux file."
                    : "The input must be a physical regular Linux file.");
            return new FileStream(file, FileAccess.Read);
        }
        catch { file.Dispose(); throw; }
    }

    internal static WindowsFileInfo WindowsDirectoryInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw MoveError("Windows directory identity is unavailable", Marshal.GetLastPInvokeError());
        if ((info.Attributes & 0x410) != 0x10) throw new IOException("The move requires physical Windows directories without reparse points.");
        return info;
    }

    internal sealed class WindowsAncestors : IDisposable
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
            _ = WindowsDirectoryInfo(handle);
            return handle;
        }

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle.Dispose();
        }
    }

    internal static SafeFileHandle OpenLinuxParent(string directory, Action<string>? beforePhysicalOpen = null)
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
    internal static int LinuxNoFollow() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => 0x8000,
        Architecture.X64 => 0x20000,
        _ => throw new PlatformNotSupportedException("Protected Linux file access requires x64 or arm64.")
    };

    internal static LinuxDirectoryStat LinuxStat(SafeFileHandle parent, string name, int flags)
    {
        const uint required = 0x905; // STATX_TYPE, STATX_NLINK, STATX_INO and STATX_BTIME
        if (StatX(parent, name, flags, required, out var actual) != 0)
            throw MoveError("Linux directory identity is unavailable", Marshal.GetLastPInvokeError());
        return actual;
    }

    internal static IOException MoveError(string message, int error) => new(message + " (" + error + ").", new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowsFileInfo
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowsFileTimes
    {
        internal long Created, Accessed, Written, Changed;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowsFileId
    {
        internal ulong VolumeSerial, IndexLow, IndexHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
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
    internal struct LinuxDirectoryStat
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
    internal static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out WindowsFileTimes info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowsFileId(SafeFileHandle handle, int infoClass, out WindowsFileId id, uint size);
    [DllImport("ntdll.dll")]
    static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr allocationSize, uint fileAttributes, uint share, uint disposition, uint options, IntPtr eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    internal static extern uint RtlNtStatusToDosError(int status);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    internal static extern int OpenAt(IntPtr directory, string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    internal static extern int StatX(SafeFileHandle directory, string path, int flags, uint mask, out LinuxDirectoryStat info);
}
