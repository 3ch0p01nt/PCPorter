using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PCPorter.Migration.Restore;

/// <summary>
/// SeRestorePrivilege for one thread only (spike 0.8 recipe): ImpersonateSelf, OpenThreadToken, AdjustTokenPrivileges
/// checked with GetLastError (1300: the token does not hold it, as in every non-elevated process), RevertToSelf on
/// Dispose. With it the restore's file writer can make the paired user the owner of what it writes; without it Windows
/// refuses another user's SID with error 1307. Impersonation belongs to the OS thread, so it is only used on a
/// dedicated thread (<see cref="OnWriterThread{T}"/>), never on a pool thread.
/// </summary>
public sealed class RestorePrivilege : IDisposable
{
    const uint TokenAdjustPrivileges = 0x20, TokenQuery = 0x8, PrivilegeEnabled = 0x2;

    readonly int _thread = Environment.CurrentManagedThreadId;
    bool _reverted;

    RestorePrivilege(bool held) => Held = held;

    /// <summary>The thread's token holds SeRestorePrivilege and it is enabled now.</summary>
    public bool Held { get; }

    /// <summary>Starts impersonating this process on the calling thread and enables the privilege there.</summary>
    /// <exception cref="Win32Exception">The thread token could not be made or adjusted.</exception>
    public static RestorePrivilege EnableOnThisThread()
    {
        if (!ImpersonateSelf(2 /* SecurityImpersonation */)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (!OpenThreadToken(GetCurrentThread(), TokenAdjustPrivileges | TokenQuery, true, out var token)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            using (token)
            {
                if (!LookupPrivilegeValue(null, "SeRestorePrivilege", out var luid)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = PrivilegeEnabled };
                bool ok = AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                int error = Marshal.GetLastPInvokeError();
                if (!ok) throw new Win32Exception(error);
                return new RestorePrivilege(error == 0);                                 // true with 1300 (ERROR_NOT_ALL_ASSIGNED): not held
            }
        }
        catch
        {
            RevertToSelf();
            throw;
        }
    }

    public void Dispose()
    {
        if (_reverted) return;
        if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("The privilege must be dropped on the thread that enabled it.");
        _reverted = true;
        RevertToSelf();
    }

    /// <summary>Whether the calling thread impersonates (has a thread token) now; for tests.</summary>
    internal static bool ThreadHasToken()
    {
        if (!OpenThreadToken(GetCurrentThread(), TokenQuery, true, out var token)) return false;
        token.Dispose();
        return true;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a new, dedicated thread with <paramref name="privilege"/> held for exactly that
    /// work, and returns its result (or rethrows its exception) on the calling thread.
    /// </summary>
    public static T OnWriterThread<T>(Func<IDisposable> privilege, Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { using (privilege()) result = work(); }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
        }) { IsBackground = true, Name = "PCPorter restore writer" };
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TokenPrivileges { public uint Count; public long Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ImpersonateSelf(int level);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool RevertToSelf();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LookupPrivilegeValueW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivileges state,
        int length, IntPtr previous, IntPtr returnLength);
}
