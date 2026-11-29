using System.Runtime.InteropServices;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Restore;

/// <param name="Valid">The signature and every certificate of its chain are valid and not revoked, checked online now.</param>
public sealed record RevocationResult(bool Valid, string? Why);

/// <summary>Re-checks a signed file's signature online, revocation of the whole chain included (plan 6). Tests fake it.</summary>
public interface IRevocationChecker
{
    RevocationResult Check(string path);
}

/// <summary>An opted-in quarantined file and whether it may be restored.</summary>
public sealed record OptInVerdict(QuarantineRow Row, bool Allowed, string Why);

/// <summary>
/// The last gate for quarantined files the owner opted back in (plan 6, hard rule 5): only files signed validly when
/// backed up, present to read, scanned by Defender with a clean result (the owner's own scan is not enough here), and
/// whose signature still holds online with no revoked certificate anywhere in the chain. Everything else is refused.
/// </summary>
public static class OptInCheck
{
    public static IReadOnlyList<OptInVerdict> Check(IBackupReader reader, PreScanResult scan, IRevocationChecker revocation)
    {
        var list = new List<OptInVerdict>();
        foreach (var row in reader.Quarantine().Where(q => q.OptedIn))
        {
            OptInVerdict Refuse(string why) => new(row, false, why);
            if (!string.Equals(row.SignatureStatus, "valid", StringComparison.Ordinal)) { list.Add(Refuse("It was not validly signed when it was backed up.")); continue; }
            if (reader.QuarantinedFile(row) is not { } path) { list.Add(Refuse("The backup does not hold this file.")); continue; }
            if (!scan.ScannedByDefender) { list.Add(Refuse("Microsoft Defender did not scan it; programs are only restored with a clean Defender result.")); continue; }
            if (scan.Blocks(path)) { list.Add(Refuse("Microsoft Defender found a threat in it.")); continue; }
            var online = revocation.Check(path);
            list.Add(online.Valid ? new OptInVerdict(row, true, "Signed, not revoked, and Defender found nothing.")
                : Refuse($"Its signature does not hold any more: {online.Why ?? "it could not be checked online"}."));
        }
        return list;
    }
}

/// <summary>
/// The real check: WinVerifyTrust on the file's embedded signature with revocation checking for the whole chain
/// (WTD_REVOKE_WHOLECHAIN), which may go online. A revocation server that cannot be reached counts as not valid.
/// Never used by tests.
/// </summary>
public sealed class OnlineRevocationChecker : IRevocationChecker
{
    public RevocationResult Check(string path)
    {
        var pathPtr = Marshal.StringToHGlobalUni(path);
        var file = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = pathPtr }, file, false);
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");          // WINTRUST_ACTION_GENERIC_VERIFY_V2
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,                       // WTD_UI_NONE
                fdwRevocationChecks = 1,              // WTD_REVOKE_WHOLECHAIN
                dwUnionChoice = 1,                    // WTD_CHOICE_FILE
                pUnion = file,
                dwStateAction = 1,                    // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x40,                   // WTD_REVOCATION_CHECK_CHAIN
            };
            int hr;
            try { hr = WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
            finally
            {
                data.dwStateAction = 2;               // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
            return hr == 0 ? new RevocationResult(true, null) : new RevocationResult(false, unchecked((uint)hr) switch
            {
                0x800B010C => "a certificate in its chain was revoked",
                0x80092013 => "the revocation server could not be reached",
                0x800B0101 => "a certificate in its chain has expired",
                0x800B0100 => "it is not signed",
                _ => $"the check failed (0x{hr:X8})",
            });
        }
        finally
        {
            Marshal.FreeHGlobal(file);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WINTRUST_FILE_INFO { public uint cbStruct; public IntPtr pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData, pSIPClientData;
        public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
        public IntPtr pUnion;
        public uint dwStateAction;
        public IntPtr hWVTStateData, pwszURLReference;
        public uint dwProvFlags, dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
