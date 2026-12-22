using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Hephaera.AssetProduction;

public static class PrivateAttemptDirectory
{
    const UnixFileMode OwnerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates a fresh attempt with inheritable owner-only access before any private write.</summary>
    public static void Create(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var parent = Path.GetDirectoryName(directory)
            ?? throw new IOException("A private attempt requires a parent directory.");
        Directory.CreateDirectory(parent);
        if (OperatingSystem.IsWindows())
        {
            CreateWindows(directory);
            return;
        }
        if (MakeDirectory(directory, (uint)OwnerMode) != 0)
            throw CreationError(Marshal.GetLastPInvokeError());
        if (File.GetUnixFileMode(directory) != OwnerMode)
            throw new IOException("The filesystem did not retain owner-only permissions for the private attempt.");
    }

    [SupportedOSPlatform("windows")]
    static void CreateWindows(string directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new IOException("The private attempt needs the current worker's Windows SID.");
        var ownerRights = new SecurityIdentifier("S-1-3-4");
        const InheritanceFlags descendants = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var requested = new DirectorySecurity();
        requested.SetOwner(owner);
        requested.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        requested.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            descendants, PropagationFlags.None, AccessControlType.Allow));
        // Descendants can default to a group owner under an elevated Windows token.
        // OWNER RIGHTS suppresses implicit READ_CONTROL and WRITE_DAC for that owner.
        requested.AddAccessRule(new FileSystemAccessRule(ownerRights, FileSystemRights.Synchronize,
            descendants, PropagationFlags.None, AccessControlType.Allow));

        var descriptor = GCHandle.Alloc(requested.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor.AddrOfPinnedObject()
            };
            var exactPath = directory.StartsWith(@"\\?\", StringComparison.Ordinal) ? directory
                : directory.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + directory[2..]
                : @"\\?\" + directory;
            if (!MakeWindowsDirectory(exactPath, ref attributes))
                throw CreationError(Marshal.GetLastPInvokeError());
        }
        finally { descriptor.Free(); }

        var created = new DirectoryInfo(directory);
        if (!created.Exists || (created.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The newly created private attempt is unavailable or is a reparse point.");
        var actual = created.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var rules = actual.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        if (!actual.AreAccessRulesProtected || !owner.Equals(actual.GetOwner(typeof(SecurityIdentifier)))
            || rules.Length != 2 || !rules.Any(rule => ExactRule(rule, owner, FileSystemRights.FullControl))
            || !rules.Any(rule => ExactRule(rule, ownerRights, FileSystemRights.Synchronize)))
            throw new IOException("The filesystem did not retain the protected, inheritable owner-only ACL for the private attempt.");

        static bool ExactRule(FileSystemAccessRule rule, SecurityIdentifier sid, FileSystemRights rights) =>
            sid.Equals(rule.IdentityReference) && !rule.IsInherited && rule.AccessControlType == AccessControlType.Allow
            && rule.FileSystemRights == rights && rule.InheritanceFlags == descendants && rule.PropagationFlags == PropagationFlags.None;
    }

    static IOException CreationError(int error) =>
        new("A fresh private attempt directory could not be created.", new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MakeWindowsDirectory(string path, ref SecurityAttributes attributes);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    static extern int MakeDirectory(string path, uint mode);
}
