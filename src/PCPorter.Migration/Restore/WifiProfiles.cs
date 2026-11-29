using PCPorter.Collectors.Sources;

namespace PCPorter.Migration.Restore;

/// <summary>
/// The new PC's Wi-Fi profiles (machine-wide, netsh wlan; hard rule 10 lists them). A profile's XML can hold its
/// password in plain text: implementations never log it and never leave it on disk. Tests fake it.
/// </summary>
public interface IWifiProfiles
{
    bool Exists(string name);
    /// <exception cref="InvalidOperationException">Windows did not take the profile.</exception>
    void Add(byte[] profileXml);
    void Delete(string name);
}

/// <summary>
/// netsh.exe from System32: <c>wlan add profile filename=... user=all</c> from a copy in a private work folder
/// (owner-only ACL, deleted at once, never %TEMP%), <c>wlan show profiles name=...</c>, <c>wlan delete profile name=...</c>.
/// The command lines carry the profile's name only. Refused inside a test run.
/// </summary>
public sealed class NetshWifiProfiles : IWifiProfiles
{
    readonly IProcessRunner _processes;
    readonly string _work;

    /// <param name="workFolder">A private folder of this run (made owner-only here); the profile copy lives there for one call.</param>
    /// <exception cref="InvalidOperationException">Inside a test run.</exception>
    public NetshWifiProfiles(string workFolder, IProcessRunner? processes = null)
    {
        if (TestHost.Active) throw new InvalidOperationException("Wi-Fi profiles are never changed inside a test run; tests use a fake.");
        _work = workFolder;
        _processes = processes ?? new ProcessRunner();
    }

    public static bool IsName(string name) => name.Length is > 0 and <= 255 && !name.Any(c => char.IsControl(c) || c == '"');

    public bool Exists(string name) =>
        IsName(name) && _processes.Run("netsh.exe", ["wlan", "show", "profiles", $"name={name}"], TimeSpan.FromSeconds(30)) is { TimedOut: false, ExitCode: 0 };

    public void Add(byte[] profileXml)
    {
        Core.Case.CaseFolder.CreatePrivate(_work);
        var file = Path.Combine(_work, Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            File.WriteAllBytes(file, profileXml);
            var r = _processes.Run("netsh.exe", ["wlan", "add", "profile", $"filename={file}", "user=all"], TimeSpan.FromSeconds(60));
            if (r.TimedOut || r.ExitCode != 0) throw new InvalidOperationException($"Windows did not add the Wi-Fi network (netsh {(r.TimedOut ? "timed out" : "exit code " + r.ExitCode)}).");
        }
        finally
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Delete(string name)
    {
        if (!IsName(name)) throw new ArgumentException("Not a Wi-Fi network name.", nameof(name));
        _processes.Run("netsh.exe", ["wlan", "delete", "profile", $"name={name}"], TimeSpan.FromSeconds(30));
    }
}
