using PCPorter.Migration.Files;

namespace PCPorter.Migration.Tests.Files;

public class SecretPathsTests
{
    [Theory]
    [InlineData(@".ssh\id_ed25519", SecretKind.SshKey)]
    [InlineData(@".ssh\config", SecretKind.SshKey)]
    [InlineData(@".SSH", SecretKind.SshKey)]
    [InlineData(@"Documents\old keys\id_rsa", SecretKind.SshKey)]
    [InlineData(@"Documents\server.ppk", SecretKind.SshKey)]
    [InlineData(@".gnupg\private-keys-v1.d\abc.key", SecretKind.GpgKey)]
    [InlineData(@"AppData\Roaming\gnupg\pubring.kbx", SecretKind.GpgKey)]
    [InlineData(@"Documents\Passwords.kdbx", SecretKind.PasswordVault)]
    [InlineData(@"Documents\old.kdb", SecretKind.PasswordVault)]
    [InlineData(@"Dropbox-copy\export.1pux", SecretKind.PasswordVault)]
    [InlineData(@"Documents\Family.opvault\default\profile.js", SecretKind.PasswordVault)]
    [InlineData(@"AppData\Roaming\Bitcoin\wallet.dat", SecretKind.CryptoWallet)]
    [InlineData(@"AppData\Roaming\Electrum\wallets\default_wallet", SecretKind.CryptoWallet)]
    [InlineData(@"AppData\Roaming\Exodus\exodus.wallet\seed.seco", SecretKind.CryptoWallet)]
    [InlineData(@"AppData\Roaming\atomic\Local Storage\leveldb\000003.log", SecretKind.CryptoWallet)]
    [InlineData(@"AppData\Roaming\Ethereum\keystore\UTC--2020", SecretKind.CryptoWallet)]
    [InlineData(@"Documents\certs\me.pfx", SecretKind.Certificate)]
    [InlineData(@"Documents\certs\me.P12", SecretKind.Certificate)]
    [InlineData(@"Downloads\Chrome Passwords.csv", SecretKind.PasswordExport)]
    [InlineData(@"Downloads\Microsoft Edge Passwords.csv", SecretKind.PasswordExport)]
    [InlineData(@"Downloads\logins.csv", SecretKind.PasswordExport)]
    [InlineData(@"Downloads\bitwarden_export_20261101.json", SecretKind.PasswordExport)]
    [InlineData(@"Downloads\lastpass_export.csv", SecretKind.PasswordExport)]
    [InlineData(@"Desktop\1PasswordExport-ABC.csv", SecretKind.PasswordExport)]
    public void Secrets_are_recognised(string path, SecretKind kind)
    {
        var m = SecretPaths.Classify(path);
        Assert.NotNull(m);
        Assert.Equal(kind, m.Kind);
        Assert.False(string.IsNullOrWhiteSpace(m.Reason));
    }

    [Theory]
    [InlineData(@"Documents\letter.docx")]
    [InlineData(@"Documents\passwords policy.docx")]       // not an export: not a .csv
    [InlineData(@"Documents\budget.csv")]
    [InlineData(@".ssh-notes.txt")]
    [InlineData(@"Documents\id_rsa.pub.txt")]
    [InlineData(@"Pictures\wallet.jpg")]
    [InlineData(@"Documents\certs\me.cer")]                 // a public certificate
    [InlineData(@"AppData\Roaming\Code\User\settings.json")]
    public void Ordinary_files_are_not_secrets(string path) => Assert.Null(SecretPaths.Classify(path));

    [Fact]
    public void A_public_ssh_key_inside_ssh_still_goes_with_the_secrets() =>
        Assert.Equal(SecretKind.SshKey, SecretPaths.Classify(@".ssh\id_ed25519.pub")?.Kind);

    [Fact]
    public void Folders_can_be_classified_so_the_whole_folder_is_routed() =>
        Assert.Equal(SecretKind.GpgKey, SecretPaths.Classify(".gnupg", isDirectory: true)?.Kind);

    [Fact]
    public void Forward_slashes_work_too() => Assert.NotNull(SecretPaths.Classify("Documents/vault.kdbx"));
}
