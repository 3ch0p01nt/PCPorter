using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Serilog;

namespace PCPorter.App.Move;

/// <summary>
/// The direct members of this PC's Administrators group (NetLocalGroupGetMembers, level 0: their SIDs). Members through
/// another group (a domain group) are not expanded: such an account counts as not an administrator, so no sign-in task
/// is made for it (the safe side: the owner opens PCPorter and picks Finish my move).
/// </summary>
public static class LocalAdmins
{
    public static IReadOnlySet<string> Sids()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string group;
        try { group = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { return set; }
        group = group[(group.LastIndexOf('\\') + 1)..];                 // "BUILTIN\Administrators" -> the local name
        IntPtr buffer = IntPtr.Zero;
        IntPtr resume = IntPtr.Zero;
        int rc = NetLocalGroupGetMembers(null, group, 0, out buffer, -1, out int read, out _, ref resume);
        try
        {
            if (rc != 0) { Log.Warning("The Administrators group could not be listed (error {Code})", rc); return set; }
            for (int i = 0; i < read; i++)
            {
                var sid = Marshal.ReadIntPtr(buffer, i * IntPtr.Size);
                if (sid != IntPtr.Zero) set.Add(new SecurityIdentifier(sid).Value);
            }
        }
        finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
        return set;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buffer, int maxLength, out int read, out int total, ref IntPtr resume);

    [DllImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int NetApiBufferFree(IntPtr buffer);
}
