namespace PCPorter.TestKit;

/// <summary>
/// Secrets of plan 7.8 (task 2.8), each holding the <see cref="Canary"/> so the canary test can prove it lands only in
/// secrets\: a WPA2 Wi-Fi profile whose key material is the canary, an open network, a browser password export in
/// Downloads, an SSH key, a KeePass vault and the all-users VPN phone book. Every path is an old-PC path (C:\...).
/// </summary>
public sealed partial class OldPcDrive
{
    public const string WlanFolder = @"C:\ProgramData\Microsoft\Wlansvc\Profiles\Interfaces\{11111111-2222-3333-4444-555555555555}";

    public static string WlanProfile(string name, string authentication, string? key) => $"""
        <?xml version="1.0"?>
        <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
          <name>{name}</name>
          <SSIDConfig><SSID><name>{name}</name></SSID></SSIDConfig>
          <connectionType>ESS</connectionType>
          <MSM><security>
            <authEncryption><authentication>{authentication}</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>
            {(key is null ? "" : $"<sharedKey><keyType>passPhrase</keyType><protected>true</protected><keyMaterial>{key}</keyMaterial></sharedKey>")}
          </security></MSM>
        </WLANProfile>
        """;

    public void AddSecrets()
    {
        Raw(WlanFolder + @"\{BBBBBBBB-0000-0000-0000-000000000001}.xml", WlanProfile("Home WiFi", "WPA2PSK", Canary));
        Raw(WlanFolder + @"\{BBBBBBBB-0000-0000-0000-000000000002}.xml", WlanProfile("CafeFree", "open", null));
        Raw(@"C:\Users\bob\Downloads\Edge Passwords.csv", "name,url,username,password\r\nbank,https://bank.example/,bob," + Canary + "\r\n");
        Raw(@"C:\Users\bob\.ssh\id_rsa", "-----BEGIN OPENSSH PRIVATE KEY-----\n" + Canary + "\n-----END OPENSSH PRIVATE KEY-----\n");
        Raw(@"C:\Users\bob\Documents\Vault.kdbx", "keepass " + Canary);
        Raw(@"C:\ProgramData\Microsoft\Network\Connections\Pbk\rasphone.pbk", "[Office]\r\nPhoneNumber=office.contoso.example\r\nVpnStrategy=5\r\n");
    }
}
