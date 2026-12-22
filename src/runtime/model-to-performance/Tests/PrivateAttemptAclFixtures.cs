using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Hephaera.AssetProduction;

[SupportedOSPlatform("windows")]
static class PrivateAttemptAclFixtures
{
    const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Access;
    static SecurityIdentifier Everyone => new(WellKnownSidType.WorldSid, null);
    static SecurityIdentifier OwnerRights => new("S-1-3-4");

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
        check(Rules(directory.Parent!.GetAccessControl(Sections)).Any(rule => Everyone.Equals(rule.IdentityReference) && !rule.IsInherited
                && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute)),
            "the ordinary parent retains its explicit broad Windows access");
        var security = directory.GetAccessControl(Sections);
        check(security.AreAccessRulesProtected && owner.Equals(security.GetOwner(typeof(SecurityIdentifier)))
            && PrivateRules(security, owner, inherited: false),
            "the Windows attempt has a protected current-user ACL and suppresses implicit owner access");
        foreach (var relative in files)
        {
            var path = Path.Combine(attempt, relative);
            var child = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl(Sections)
                : (FileSystemSecurity)new FileInfo(path).GetAccessControl(Sections);
            var childOwner = child.GetOwner(typeof(SecurityIdentifier));
            check((owner.Equals(childOwner) || identity.Owner?.Equals(childOwner) is true)
                && PrivateRules(child, owner, inherited: true),
                "the Windows artifact inherits current-user access and suppresses implicit rights for its token owner: " + relative);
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

    static bool PrivateRules(FileSystemSecurity security, SecurityIdentifier owner, bool inherited)
    {
        var rules = Rules(security).ToArray();
        return rules.Length == 2 && rules.All(rule => rule.IsInherited == inherited && rule.AccessControlType == AccessControlType.Allow)
            && rules.Any(rule => owner.Equals(rule.IdentityReference) && rule.FileSystemRights == FileSystemRights.FullControl)
            && rules.Any(rule => OwnerRights.Equals(rule.IdentityReference) && rule.FileSystemRights == FileSystemRights.Synchronize);
    }
}
