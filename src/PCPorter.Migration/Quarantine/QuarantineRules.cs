using System.Collections.Frozen;
using PCPorter.Collectors;

namespace PCPorter.Migration.Quarantine;

public enum QuarantineReason { None, Extension, MzHeader, Macro, DiskImage, Shortcut, Defender }

/// <summary>
/// Which files are listed in the quarantine instead of copied (design 2026-11-27 section 4): programs, scripts and
/// installers by extension, any file that starts like a Windows program (MZ) whatever its name, Office formats that can
/// hold macros, disk images, and shortcuts that start a program. Archives are copied (Defender scans inside them on the
/// new PC). Only validly signed files can be opted back in.
/// </summary>
public static class QuarantineRules
{
    /// <summary>How many leading bytes of a file <see cref="Classify"/> looks at.</summary>
    public const int HeaderBytes = 2;

    public static readonly FrozenSet<string> Executable = FrozenSet.ToFrozenSet(
    [
        ".exe", ".dll", ".sys", ".scr", ".com", ".cpl", ".ocx", ".pif", ".msc", ".msi", ".msp", ".mst", ".bat", ".cmd",
        ".ps1", ".psm1", ".psd1", ".ps1xml", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".wsc", ".sct", ".hta", ".jar",
        ".reg", ".inf", ".appx", ".msix", ".appxbundle", ".msixbundle", ".appinstaller", ".application", ".xll",
    ], StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> Macro = FrozenSet.ToFrozenSet(
        [".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".pptm", ".potm", ".ppsm", ".ppam", ".sldm"], StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> DiskImage = FrozenSet.ToFrozenSet([".iso", ".img", ".vhd", ".vhdx"], StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> Shortcuts = FrozenSet.ToFrozenSet([".lnk", ".url"], StringComparer.OrdinalIgnoreCase);

    /// <param name="fileName">The file's name (a path works too).</param>
    /// <param name="firstBytes">The file's first <see cref="HeaderBytes"/> bytes (fewer for a smaller file).</param>
    /// <param name="shortcutTarget">For a .lnk/.url: reads where it points (null when unreadable). Not given: shortcuts are not judged.</param>
    public static QuarantineReason Classify(string fileName, ReadOnlySpan<byte> firstBytes, Func<string?>? shortcutTarget = null)
    {
        var ext = Extension(fileName);
        if (Executable.Contains(ext)) return QuarantineReason.Extension;
        if (Macro.Contains(ext)) return QuarantineReason.Macro;
        if (DiskImage.Contains(ext)) return QuarantineReason.DiskImage;
        if (firstBytes.Length >= 2 && ((firstBytes[0] == 'M' && firstBytes[1] == 'Z') || (firstBytes[0] == 'Z' && firstBytes[1] == 'M')))
            return QuarantineReason.MzHeader;
        if (Shortcuts.Contains(ext) && shortcutTarget?.Invoke() is { } target && Executable.Contains(Extension(StripUrl(target))))
            return QuarantineReason.Shortcut;
        return QuarantineReason.None;
    }

    /// <summary>Opt-in is offered only for a valid Authenticode signature (embedded or catalog).</summary>
    public static bool CanOptIn(SignatureInfo signature) => signature.Status == SignatureStatus.Valid;

    /// <summary>The value stored in backup.db (quarantine.reason).</summary>
    public static string Code(QuarantineReason reason) => reason switch
    {
        QuarantineReason.Extension => "extension",
        QuarantineReason.MzHeader => "mz-header",
        QuarantineReason.Macro => "macro",
        QuarantineReason.DiskImage => "disk-image",
        QuarantineReason.Shortcut => "shortcut",
        QuarantineReason.Defender => "defender",
        _ => "none",
    };

    public static string Describe(QuarantineReason reason) => reason switch
    {
        QuarantineReason.Extension => "A program, script or installer. Apps are installed fresh on the new PC instead.",
        QuarantineReason.MzHeader => "Its content is a Windows program, although its name says otherwise.",
        QuarantineReason.Macro => "An Office file that can hold macros (code that runs when it is opened).",
        QuarantineReason.DiskImage => "A disk image, which can hold programs that would run when it is opened.",
        QuarantineReason.Shortcut => "A shortcut that starts a program.",
        QuarantineReason.Defender => "Microsoft Defender found a threat in it.",
        _ => "",
    };

    /// <summary>The extension Windows uses: trailing dots and spaces are ignored ("evil.exe." runs as evil.exe).</summary>
    static string Extension(string name) => Path.GetExtension(name.TrimEnd('.', ' '));

    static string StripUrl(string target)
    {
        int cut = target.IndexOfAny(['?', '#']);
        return cut < 0 ? target : target[..cut];
    }
}
