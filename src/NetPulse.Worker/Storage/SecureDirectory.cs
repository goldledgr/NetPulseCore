using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NetPulse.Worker.Storage;

/// <summary>
/// Creates the worker's data folder with an ACL of Administrators + SYSTEM: full control,
/// Users: read (PRD §6.3). Refuses a folder that someone else pre-created or redirected.
/// </summary>
public static class SecureDirectory
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    public static string WorkerDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetPulseCore");

    public static DirectoryInfo Ensure(string path)
    {
        var dir = new DirectoryInfo(path);
        if (dir.Exists)
        {
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SecurityException($"'{path}' is a link to another location. Delete it and start NetPulse again.");

            var owner = dir.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || !(owner.Equals(Administrators) || owner.Equals(LocalSystem)))
                throw new SecurityException($"'{path}' was created by another account. Delete it and start NetPulse again.");
        }
        else
        {
            dir.Create();
        }

        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
        return dir;
    }
}
