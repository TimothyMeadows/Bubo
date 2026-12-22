using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Hephaera.AssetProduction;

[SupportedOSPlatform("windows")]
static class PrivateAttemptAclFixtures
{
    const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Access;
    static SecurityIdentifier Everyone => new(WellKnownSidType.WorldSid, null);

    internal static void Share(DirectoryInfo directory)
    {
        var security = directory.GetAccessControl(Sections);
        security.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    internal static void Check(string attempt, Action<bool, string> check, params string[] files)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User!;
        var directory = new DirectoryInfo(attempt);
        check(Rules(directory.Parent!.GetAccessControl(Sections)).Any(rule => Everyone.Equals(rule.IdentityReference)
                && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute)),
            "the ordinary parent retains its explicit broad Windows access");
        var security = directory.GetAccessControl(Sections);
        check(security.AreAccessRulesProtected && OwnerOnly(security, owner, inherited: false),
            "the Windows attempt has a protected ACL for the current user only");
        foreach (var relative in files)
        {
            var path = Path.Combine(attempt, relative);
            var child = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl(Sections)
                : (FileSystemSecurity)new FileInfo(path).GetAccessControl(Sections);
            check(OwnerOnly(child, owner, inherited: true),
                "the actual Windows artifact or nested worker directory inherits only the current-user ACL: " + relative);
        }
    }

    internal static void ExistingDirectoryRemainsUntouched(string shared, Action<bool, string> check)
    {
        var existing = Directory.CreateDirectory(Path.Combine(shared, "occupied"));
        string Access() => existing.GetAccessControl(Sections).GetSecurityDescriptorSddlForm(Sections);
        var original = Access();
        var rejected = false;
        try { PrivateAttemptDirectory.Create(existing.FullName); }
        catch (IOException) { rejected = true; }
        check(rejected && original == Access(), "an existing shared Windows directory cannot be reused or have its ACL changed");
    }

    static IEnumerable<FileSystemAccessRule> Rules(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

    static bool OwnerOnly(FileSystemSecurity security, SecurityIdentifier owner, bool inherited)
    {
        var rules = Rules(security).ToArray();
        return owner.Equals(security.GetOwner(typeof(SecurityIdentifier))) && rules.Length == 1 && rules.All(rule =>
            owner.Equals(rule.IdentityReference) && rule.IsInherited == inherited
            && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FileSystemRights.FullControl);
    }
}
