using System.Collections.Frozen;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Files;

public enum SecretKind { SshKey, GpgKey, PasswordVault, CryptoWallet, Certificate, PasswordExport, VpnConnection }

public sealed record SecretMatch(SecretKind Kind, string Reason);

/// <summary>
/// The one place that says which files are secrets (plan 2026-11-28 section 5.5): SSH and GPG keys, password vaults,
/// crypto wallets, certificates with private keys and browser/password-manager exports. The excludes, the
/// don't-lose-it finder and undo all ask here, so a secret goes only to secrets\, never to files\.
/// </summary>
public static class SecretPaths
{
    static readonly FrozenDictionary<string, SecretMatch> Folders = new Dictionary<string, SecretMatch>(StringComparer.OrdinalIgnoreCase)
    {
        [".ssh"] = new(SecretKind.SshKey, "SSH keys"),
        [".gnupg"] = new(SecretKind.GpgKey, "GPG keys"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Profile-relative folders whose whole content is secret.</summary>
    static readonly (PathPattern Pattern, SecretMatch Match)[] ProfileFolders =
    [
        (PathPattern.Parse(@"AppData\Roaming\gnupg"), new(SecretKind.GpgKey, "GPG keys (Gpg4win)")),
        (PathPattern.Parse(@"AppData\Roaming\Bitcoin\wallets"), new(SecretKind.CryptoWallet, "a Bitcoin Core wallet")),
        (PathPattern.Parse(@"AppData\Roaming\Electrum\wallets"), new(SecretKind.CryptoWallet, "an Electrum wallet")),
        (PathPattern.Parse(@"AppData\Roaming\Exodus"), new(SecretKind.CryptoWallet, "the Exodus wallet")),
        (PathPattern.Parse(@"AppData\Roaming\atomic"), new(SecretKind.CryptoWallet, "the Atomic wallet")),
        (PathPattern.Parse(@"AppData\Roaming\Ethereum\keystore"), new(SecretKind.CryptoWallet, "Ethereum wallet keys")),
    ];

    static readonly FrozenDictionary<string, SecretMatch> Extensions = new Dictionary<string, SecretMatch>(StringComparer.OrdinalIgnoreCase)
    {
        [".kdbx"] = new(SecretKind.PasswordVault, "a KeePass password database"),
        [".kdb"] = new(SecretKind.PasswordVault, "a KeePass password database"),
        [".1pif"] = new(SecretKind.PasswordVault, "a 1Password export"),
        [".1pux"] = new(SecretKind.PasswordVault, "a 1Password export"),
        [".pfx"] = new(SecretKind.Certificate, "a certificate with its private key"),
        [".p12"] = new(SecretKind.Certificate, "a certificate with its private key"),
        [".ppk"] = new(SecretKind.SshKey, "a PuTTY private key"),
        [".keystore"] = new(SecretKind.CryptoWallet, "a keystore (wallet or signing keys)"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> SshKeyNames = FrozenSet.ToFrozenSet(
        ["id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "id_ecdsa_sk", "id_ed25519_sk"], StringComparer.OrdinalIgnoreCase);

    /// <param name="path">A path relative to a user profile or a drive ("\" or "/" separated).</param>
    /// <param name="isDirectory">A folder: only folder rules apply (a folder named "x.kdbx" is not a vault).</param>
    public static SecretMatch? Classify(string path, bool isDirectory = false)
    {
        var segments = PathPattern.Split(path);
        if (segments.Length == 0) return null;
        foreach (var s in segments)
        {
            if (Folders.TryGetValue(s, out var folder)) return folder;
            if (s.EndsWith(".opvault", StringComparison.OrdinalIgnoreCase)) return new(SecretKind.PasswordVault, "a 1Password vault");
        }
        foreach (var (pattern, match) in ProfileFolders)
            if (pattern.Matches(path)) return match;
        if (isDirectory) return null;

        var name = segments[^1];
        if (Extensions.TryGetValue(Path.GetExtension(name), out var byExtension)) return byExtension;
        if (SshKeyNames.Contains(name)) return new(SecretKind.SshKey, "an SSH private key");
        if (name.Equals("wallet.dat", StringComparison.OrdinalIgnoreCase)) return new(SecretKind.CryptoWallet, "a crypto wallet");
        if (name.Equals("rasphone.pbk", StringComparison.OrdinalIgnoreCase)) return new(SecretKind.VpnConnection, "VPN connections");
        if (IsPasswordExport(name)) return new(SecretKind.PasswordExport, "a password export (plain text passwords)");
        return null;
    }

    /// <summary>Browser and password-manager exports: Chrome/Edge "... Passwords.csv", Firefox logins.csv, Bitwarden, LastPass, 1Password.</summary>
    static bool IsPasswordExport(string name)
    {
        var ext = Path.GetExtension(name);
        bool csv = ext.Equals(".csv", StringComparison.OrdinalIgnoreCase);
        if (name.StartsWith("bitwarden_export", StringComparison.OrdinalIgnoreCase)) return csv || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
        if (!csv) return false;
        return name.Contains("password", StringComparison.OrdinalIgnoreCase)
            || name.Equals("logins.csv", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("lastpass_export", StringComparison.OrdinalIgnoreCase);
    }
}
