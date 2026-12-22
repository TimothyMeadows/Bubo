using System.Runtime.InteropServices;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Microsoft.Win32.SafeHandles;
using static Hephaera.AssetProduction.NativeFileCustody;

namespace Bubo.Performance.Infrastructure;

public sealed partial class NativePerformanceDirectoryMover
{
    IPreparedCaptureCompletionMarker IPreparedCaptureCompletionStore.Stage(string destination, ReadOnlySpan<byte> bytes)
    {
        if (!Path.IsPathFullyQualified(destination) || Path.GetFileName(destination) != "completed.json"
            || bytes.Length is < 1 or > 65_536)
            throw new InvalidOperationException("Capture completion requires a bounded receipt and exact attempt destination.");
        if (OperatingSystem.IsWindows()) return new WindowsCaptureCompletion(destination, bytes.ToArray());
        if (OperatingSystem.IsLinux()) return new LinuxCaptureCompletion(destination, bytes.ToArray());
        throw new PlatformNotSupportedException("Protected capture completion requires Windows or Linux.");
    }

    abstract class PhysicalCaptureCompletion(string destination, byte[] expected) : IPreparedCaptureCompletionMarker
    {
        protected readonly string Destination = destination;
        protected static string RetiredName() => ".retired-completion-" + Guid.NewGuid().ToString("N");

        public abstract string? StagedPath { get; }
        public abstract void VerifyStaged(CancellationToken cancellation);
        public abstract void Publish();
        public abstract void VerifyPublished(CancellationToken cancellation);
        public abstract void Retire();
        public abstract void Dispose();

        protected FileStream Write(SafeFileHandle handle)
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(handle, FileAccess.ReadWrite);
                stream.Write(expected);
                stream.Flush(flushToDisk: true);
                return stream;
            }
            catch
            {
                if (stream is not null) stream.Dispose();
                else handle.Dispose();
                throw;
            }
        }

        protected void VerifyBytes(FileStream stream, CancellationToken cancellation)
        {
            stream.Position = 0;
            Span<byte> buffer = stackalloc byte[4096];
            var remaining = expected.AsSpan();
            while (!remaining.IsEmpty)
            {
                cancellation.ThrowIfCancellationRequested();
                var chunk = buffer[..Math.Min(remaining.Length, buffer.Length)];
                var count = stream.Read(chunk);
                if (count < 1 || !chunk[..count].SequenceEqual(remaining[..count]))
                    throw new IOException("The owned completion file differs from the exact capture receipt.");
                remaining = remaining[count..];
            }
            if (stream.ReadByte() != -1) throw new IOException("The owned completion file exceeds its exact byte length.");
        }

        protected static void Invalidate(FileStream stream)
        {
            stream.SetLength(0);
            stream.Flush(flushToDisk: true);
        }
    }

    sealed class WindowsCaptureCompletion : PhysicalCaptureCompletion
    {
        readonly WindowsAncestors parents;
        readonly FileStream receipt;
        readonly PerformanceDirectoryIdentity owner;
        readonly string stageName = ".completion-" + Guid.NewGuid().ToString("N") + ".pending";

        internal WindowsCaptureCompletion(string destination, byte[] expected) : base(destination, expected)
        {
            parents = new WindowsAncestors(destination, destination, null);
            try
            {
                receipt = Write(OpenWindowsChild(parents.Source, stageName, WindowsOpen.CompletionStage));
                try { owner = FileIdentityWindows(receipt.SafeFileHandle, requireSingleLink: true); }
                catch { receipt.Dispose(); throw; }
            }
            catch { parents.Dispose(); throw; }
        }

        public override string StagedPath => Path.Combine(Path.GetDirectoryName(Destination)!, stageName);

        public override void VerifyStaged(CancellationToken cancellation)
        {
            RequireOwner(stageName);
            VerifyBytes(receipt, cancellation);
        }

        public override void Publish()
        {
            RequireOwner(stageName);
            if (!RenameWindowsEntry(receipt.SafeFileHandle, parents.Destination, Path.GetFileName(Destination)))
                throw new IOException("A different entry already occupies the capture completion path.");
        }

        public override void VerifyPublished(CancellationToken cancellation)
        {
            var name = Path.GetFileName(Destination);
            RequireOwner(name);
            VerifyBytes(receipt, cancellation);
            RequireOwner(name);
        }

        public override void Retire()
        {
            Invalidate(receipt);
            var completed = Path.GetFileName(Destination);
            if (!Owns(completed, requireSingleLink: false) && !Owns(stageName, requireSingleLink: false)) return;
            if (!RenameWindowsEntry(receipt.SafeFileHandle, parents.Destination, RetiredName()))
                throw new IOException("A different capture entry occupies the completion retirement name.");
        }

        void RequireOwner(string name)
        {
            if (!Owns(name, requireSingleLink: true))
                throw new IOException("The capture completion path no longer names its exact physical file.");
        }

        bool Owns(string name, bool requireSingleLink)
        {
            try
            {
                using var observed = OpenWindowsChild(parents.Destination, name, WindowsOpen.ObserveCompletion);
                return FileIdentityWindows(observed, requireSingleLink) == owner;
            }
            catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 })
            {
                return false;
            }
        }

        static PerformanceDirectoryIdentity FileIdentityWindows(SafeFileHandle handle, bool requireSingleLink)
        {
            if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & 0x410) != 0 || requireSingleLink && info.Links != 1)
                throw new IOException("Capture completion must be a physical single-link Windows file.");
            var inode = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            var creation = ((long)info.CreationHigh << 32) | info.CreationLow;
            return Identity(info.VolumeSerial, inode, checked((creation - UnixEpochFileTime) * 100));
        }

        public override void Dispose()
        {
            receipt.Dispose();
            parents.Dispose();
        }
    }

    sealed class LinuxCaptureCompletion : PhysicalCaptureCompletion
    {
        const int NoReplace = 1, NoFollow = 0x100, Follow = 0x400, EmptyPath = 0x1000;
        const uint IdentityAndLinks = 0x905;
        readonly string parentPath;
        readonly SafeFileHandle parent;
        readonly FileStream receipt;
        readonly LinuxDirectoryStat owner;
        readonly PerformanceDirectoryIdentity parentOwner;

        internal LinuxCaptureCompletion(string destination, byte[] expected) : base(destination, expected)
        {
            parentPath = Path.GetDirectoryName(destination)!;
            parent = OpenLinuxParent(parentPath);
            try
            {
                parentOwner = LinuxHandleIdentity(parent);
                const int temporary = 0x400000, readWrite = 2, closeOnExec = 0x80000;
                const uint privateMode = 0x180;
                var directory = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
                var descriptor = OpenAtExclusive(parent, ".", temporary | directory | readWrite | closeOnExec | LinuxNoFollow(), privateMode);
                if (descriptor < 0)
                    throw MoveError("Linux capture completion requires an anonymous file on the protected attempt filesystem", Marshal.GetLastPInvokeError());
                receipt = Write(new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true));
                try
                {
                    owner = Entry(receipt.SafeFileHandle, "", EmptyPath)
                        ?? throw new IOException("Linux did not expose the anonymous completion file identity.");
                    if (!LinuxEntryHasIdentity(owner) || owner.LinkCount != 0 || (owner.Mode & 0xf000) != 0x8000)
                        throw new IOException("The staged capture marker is not a private anonymous file.");
                }
                catch { receipt.Dispose(); throw; }
            }
            catch { parent.Dispose(); throw; }
        }

        public override string? StagedPath => null;

        public override void VerifyStaged(CancellationToken cancellation)
        {
            if (Entry(receipt.SafeFileHandle, "", EmptyPath) is not { LinkCount: 0 } staged || !IsSameLinuxEntry(owner, staged))
                throw new IOException("The anonymous capture marker changed before publication.");
            VerifyBytes(receipt, cancellation);
        }

        public override void Publish()
        {
            if (!LinuxParentIsCurrent(parentPath, parentOwner))
                throw new IOException("The protected capture attempt directory changed before publishing.");
            var source = FormattableString.Invariant($"/proc/self/fd/{receipt.SafeFileHandle.DangerousGetHandle()}");
            if (LinkAt(new IntPtr(-100), source, parent, Path.GetFileName(Destination), Follow) != 0)
                throw MoveError("Linux could not publish the exact anonymous capture marker without replacement", Marshal.GetLastPInvokeError());
        }

        public override void VerifyPublished(CancellationToken cancellation)
        {
            RequireOwner();
            VerifyBytes(receipt, cancellation);
            RequireOwner();
        }

        void RequireOwner()
        {
            if (!LinuxParentIsCurrent(parentPath, parentOwner)
                || Entry(parent, Path.GetFileName(Destination), NoFollow) is not { LinkCount: 1 } observed
                || !IsSameLinuxEntry(owner, observed))
                throw new IOException("The published capture marker changed its protected path or physical identity.");
        }

        public override void Retire()
        {
            Invalidate(receipt);
            var name = Path.GetFileName(Destination);
            if (Entry(parent, name, NoFollow) is not { } observed || !IsSameLinuxEntry(owner, observed)) return;

            var quarantine = RetiredName();
            if (RenameAt2(parent, name, parent, quarantine, NoReplace) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (Entry(parent, name, NoFollow) is not { } current || !IsSameLinuxEntry(owner, current)) return;
                throw MoveError("Linux invalidated the owned marker but could not move it out of the completion path", error);
            }
            if (Entry(parent, quarantine, NoFollow) is { } retired && IsSameLinuxEntry(owner, retired)) return;

            // Linux no-replace rename cannot compare inode identity inside the syscall.
            // If a competing entry moved, preserve it and try to reseat it without replacing another occupant.
            if (RenameAt2(parent, quarantine, parent, name, NoReplace) != 0)
                throw MoveError("Linux preserved a competing completion entry in recovery and could not reseat it", Marshal.GetLastPInvokeError());
        }

        static LinuxDirectoryStat? Entry(SafeFileHandle descriptor, string name, int flags) =>
            StatX(descriptor, name, flags, IdentityAndLinks, out var info) == 0 && (info.Mask & IdentityAndLinks) == IdentityAndLinks
                ? info : null;

        [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
        static extern int LinkAt(IntPtr sourceParent, string source, SafeFileHandle destinationParent, string destination, int flags);

        public override void Dispose()
        {
            receipt.Dispose();
            parent.Dispose();
        }
    }
}
