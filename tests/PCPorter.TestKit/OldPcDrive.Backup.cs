using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PCPorter.TestKit;

/// <summary>
/// The backup edge cases of plan 2026-11-28 section 13, planted on demand (the scan goldens use the drive without them).
/// Every path here is an old-PC path (C:\...). Names Win32 would change are written through \\?\.
/// </summary>
public sealed partial class OldPcDrive
{
    public const string ZoneIdentifier = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/guide.pdf\r\n";
    /// <summary>A sparse file just over 4 GB (the 32-bit size limit) that takes almost no space.</summary>
    public const long SparseSize = (4L << 30) + (1 << 20);

    public const string LongPathFile = @"C:\Users\bob\Documents\Archive\aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\cccccccccccccccccccccccccccccccccccccccccccccccccccccccccc\dddddddddddddddddddddddddddddddddddddddddddddddddddddddddd\deep-note.txt";

    /// <summary>Set by <see cref="AddBackupEdgeCases"/>: whether this PC let the test make a case-sensitive folder (needs WSL support).</summary>
    public bool HasCaseSensitiveFolder { get; private set; }

    /// <summary>Plants the backup edge cases. Call once, before taking a <see cref="Fingerprint"/>.</summary>
    public void AddBackupEdgeCases()
    {
        // Long path, unicode, names Win32 and exFAT cannot hold.
        Raw(LongPathFile, "far down");
        Raw(@"C:\Users\bob\Documents\Résumé 履歴書.txt", "unicode");
        Raw(@"C:\Users\bob\Documents\aux.txt", "reserved device name");
        Raw(@"C:\Users\bob\Documents\notes.", "trailing dot");
        Raw(@"C:\Users\bob\Documents\draft ", "trailing space");

        // Mark of the Web on a download, a private ACL is left to the sidecar tests (it would need the test user's SID here).
        Raw(@"C:\Users\bob\Downloads\guide.pdf", "%PDF-1.7");
        File.WriteAllText(@"\\?\" + At(@"C:\Users\bob\Downloads\guide.pdf") + ":Zone.Identifier", ZoneIdentifier);

        // A junction loop (points back to the profile: following it never ends) and a hard link.
        Raw(@"C:\Users\bob\Documents\report.docx", "report body");
        Link("/J", @"C:\Users\bob\Documents\Loop", @"C:\Users\bob");
        Link("/H", @"C:\Users\bob\Desktop\report (shortcut copy).docx", @"C:\Users\bob\Documents\report.docx");

        // A cloud placeholder by attribute (OFFLINE is the one a test can set): must be skipped, never opened.
        Raw(@"C:\Users\bob\Documents\cloud-only.docx", "must not be read");
        File.SetAttributes(At(@"C:\Users\bob\Documents\cloud-only.docx"), FileAttributes.Offline | FileAttributes.Archive);

        // A sparse file over 4 GB.
        Sparse(@"C:\Users\bob\Videos\capture.raw", SparseSize);

        // Files the quarantine lists: an image that is really a program, a program, a script, a macro document, a disk image.
        File.WriteAllBytes(Long(@"C:\Users\bob\Pictures\holiday.jpg"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);
        Exe(@"C:\Users\bob\Downloads\setup.exe");
        Raw(@"C:\Users\bob\Documents\tools\clean.ps1", "Remove-Item x");
        Raw(@"C:\Users\bob\Documents\budget.xlsm", "PK macro workbook");
        Raw(@"C:\Users\bob\Downloads\installer.iso", "CD001");

        // Secrets: a KeePass vault, a password export, an SSH key.
        Raw(@"C:\Users\bob\Documents\Passwords.kdbx", "keepass");
        Raw(@"C:\Users\bob\Downloads\Chrome Passwords.csv", "name,url,username,password");
        Raw(@"C:\Users\bob\.ssh\id_ed25519", "-----BEGIN OPENSSH PRIVATE KEY-----");

        // Things the later items move (Phase 2), planted now so the fixture is complete.
        Raw(@"C:\Users\bob\Documents\Outlook Files\bob.pst", "!BDN pst");
        Raw(@"C:\Users\bob\AppData\Roaming\Microsoft\Signatures\Work.htm", "<p>Bob</p>");
        Raw(@"C:\Users\bob\AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState\plum.sqlite", "SQLite format 3");
        Raw(@"C:\Users\bob\Saved Games\Contoso Quest\slot1.sav", "save");
        Raw(@"C:\Users\bob\Documents\My Games\Racer\profile.cfg", "save");
        Raw(@"C:\Program Files (x86)\Steam\steamapps\appmanifest_440.acf", "\"AppState\" { \"appid\" \"440\" }");
        Raw(@"C:\ProgramData\Microsoft\Wlansvc\Profiles\Interfaces\{11111111-2222-3333-4444-555555555555}\{AAAAAAAA-0000-0000-0000-000000000001}.xml",
            "<WLANProfile><name>HomeWiFi</name></WLANProfile>");

        // Names that differ only in case (WSL folders): only where this PC can make a case-sensitive folder.
        var wsl = At(@"C:\Users\bob\Documents\wsl");
        Directory.CreateDirectory(wsl);
        HasCaseSensitiveFolder = TempTree.Cmd("fsutil.exe", "file", "setCaseSensitiveInfo", wsl, "enable");
        if (HasCaseSensitiveFolder)
        {
            File.WriteAllText(Path.Combine(wsl, "Makefile"), "upper");
            File.WriteAllText(Path.Combine(wsl, "makefile"), "lower");
        }
    }

    void Raw(string oldPcPath, string text) => File.WriteAllText(Long(oldPcPath), text);

    string Long(string oldPcPath)
    {
        var p = @"\\?\" + At(oldPcPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        return p;
    }

    void Link(string kind, string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(link))!);
        if (!TempTree.Cmd("mklink", kind, At(link), At(target).TrimEnd('\\')))
            throw new InvalidOperationException($"mklink {kind} failed for {link}; the fixture needs it.");
    }

    void Sparse(string oldPcPath, long size)
    {
        using var fs = new FileStream(Long(oldPcPath), FileMode.Create, FileAccess.ReadWrite);
        if (!DeviceIoControl(fs.SafeFileHandle, 0x000900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new InvalidOperationException("The temp folder's drive cannot hold sparse files; the fixture needs NTFS.");
        fs.Write(Encoding.ASCII.GetBytes("RAW1"));
        fs.SetLength(size);
        fs.Seek(-4, SeekOrigin.End);
        fs.Write(Encoding.ASCII.GetBytes("END!"));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);
}
