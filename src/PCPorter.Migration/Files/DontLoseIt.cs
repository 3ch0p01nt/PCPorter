using System.Collections.Frozen;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Files;

public enum FindKind { PasswordVault, CryptoWallet, OutlookData, VirtualDisk, MoneyData, OneNote }

/// <param name="Large">Worth a mention in the preview because of its size (virtual disks over <see cref="DontLoseIt.LargeBytes"/>).</param>
public sealed record Find(FindKind Kind, string Label, bool Large);

/// <summary>
/// The don't-lose-it finder (plan 5.6, gap #8): files people only miss after the old PC is gone. Password vaults and
/// crypto wallets come from <see cref="SecretPaths"/> (so they go to secrets\), plus Outlook data files (PST, never the
/// OST copy), virtual disks, Quicken/QuickBooks/TurboTax data and OneNote notebooks kept outside OneDrive.
/// </summary>
public static class DontLoseIt
{
    public const long LargeBytes = 1L << 30;

    static readonly FrozenDictionary<string, (FindKind Kind, string Label)> Extensions = new Dictionary<string, (FindKind, string)>(StringComparer.OrdinalIgnoreCase)
    {
        [".pst"] = (FindKind.OutlookData, "Outlook data file"),
        [".vhd"] = (FindKind.VirtualDisk, "Virtual disk"),
        [".vhdx"] = (FindKind.VirtualDisk, "Virtual disk"),
        [".vmdk"] = (FindKind.VirtualDisk, "Virtual disk"),
        [".vdi"] = (FindKind.VirtualDisk, "Virtual disk"),
        [".qcow2"] = (FindKind.VirtualDisk, "Virtual disk"),
        [".qdf"] = (FindKind.MoneyData, "Quicken data"),
        [".qbw"] = (FindKind.MoneyData, "QuickBooks company file"),
        [".qbb"] = (FindKind.MoneyData, "QuickBooks backup"),
        [".one"] = (FindKind.OneNote, "OneNote notebook section"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <param name="path">Relative to a profile or a drive ("\" separated).</param>
    public static Find? Classify(string path, long size)
    {
        var segments = PathPattern.Split(path);
        if (segments.Length == 0) return null;
        if (SecretPaths.Classify(path) is { Kind: SecretKind.PasswordVault or SecretKind.CryptoWallet } secret)
            return new Find(secret.Kind == SecretKind.PasswordVault ? FindKind.PasswordVault : FindKind.CryptoWallet, Capital(secret.Reason), false);
        var name = segments[^1];
        if (IsTurboTax(name)) return new Find(FindKind.MoneyData, "TurboTax return", false);
        if (!Extensions.TryGetValue(Path.GetExtension(name), out var hit)) return null;
        if (hit.Kind == FindKind.OneNote && segments.Any(Core.Case.CaseLocation.IsSyncedFolderName)) return null;      // syncs by itself
        return new Find(hit.Kind, hit.Label, hit.Kind == FindKind.VirtualDisk && size >= LargeBytes);
    }

    /// <summary>TurboTax names its returns by year: .tax2023, .tax2024 ...</summary>
    static bool IsTurboTax(string name)
    {
        var ext = Path.GetExtension(name);
        return ext.Length == 8 && ext.StartsWith(".tax", StringComparison.OrdinalIgnoreCase) && ext[4..].All(char.IsAsciiDigit);
    }

    static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
