using PCPorter.Migration.Apps;

namespace PCPorter.Migration.Target;

/// <summary>
/// The operations that act as the account running PCPorter (plan 7.4, hard rule 10): their names and argument checks.
/// Items only ever ask for them through <see cref="ITargetSystem.ActAsCaller"/>, which refuses them when PCPorter does
/// not run as the signed-in user (they would change the wrong account); the item then leaves the work for Finish my
/// move or the checklist. <see cref="CallerOperationRunner"/> carries them out on the real new PC.
/// </summary>
public static class CallerOps
{
    /// <summary>A winget install without <c>--scope</c> (Store apps, and packages with no installer for all users): into the caller's profile.</summary>
    public const string WingetForUser = "winget-install-user";

    /// <exception cref="ArgumentException">Not a package id or source winget takes.</exception>
    public static CallerOperation InstallForUser(string id, string source)
    {
        _ = WingetInstaller.InstallArgs(id, source, machine: false);
        return new CallerOperation(WingetForUser, [id, source]);
    }

    /// <summary>SystemParametersInfo(SPI_SETDESKWALLPAPER, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE): the wallpaper shows now.</summary>
    public const string Wallpaper = "set-wallpaper";
    /// <summary>The lock screen picture (Windows.System.UserProfile.LockScreen), for the caller only.</summary>
    public const string LockScreen = "set-lock-screen";

    /// <exception cref="TargetRefusedException">Not a full local path.</exception>
    public static CallerOperation SetWallpaper(string path) => new(Wallpaper, [TargetRules.CheckFile(path)]);

    /// <inheritdoc cref="SetWallpaper"/>
    public static CallerOperation SetLockScreen(string path) => new(LockScreen, [TargetRules.CheckFile(path)]);

    /// <summary>A connection to a shared printer (AddPrinterConnection): per user, for the caller.</summary>
    public const string PrinterAdd = "add-printer", PrinterRemove = "remove-printer";

    /// <exception cref="ArgumentException">Not \\server\printer.</exception>
    public static CallerOperation AddPrinter(string name) => new(PrinterAdd, [PrinterName(name)]);

    /// <inheritdoc cref="AddPrinter"/>
    public static CallerOperation RemovePrinter(string name) => new(PrinterRemove, [PrinterName(name)]);

    /// <summary>
    /// Guided pages (plan 7.5, 7.6): a Settings page, a browser's own import page, a password manager's import page.
    /// They open in the signed-in user's desktop session, unelevated, through Explorer (<see cref="ShellDesktop"/>), so
    /// a browser never runs as an administrator; only when PCPorter runs as the signed-in user.
    /// </summary>
    public const string SettingsPage = "open-settings", BrowserPage = "open-browser", WebPage = "open-web-page";

    /// <exception cref="ArgumentException">Not an ms-settings: page.</exception>
    public static CallerOperation OpenSettings(string uri) =>
        System.Text.RegularExpressions.Regex.IsMatch(uri, "^ms-settings:[a-z0-9-]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            ? new(SettingsPage, [uri]) : throw new ArgumentException($"\"{uri}\" is not a Settings page.", nameof(uri));

    /// <summary>The browsers PCPorter opens an import page in (their own EXE, so chrome:// and about: pages work).</summary>
    public static readonly IReadOnlyList<string> BrowserExes = ["chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "vivaldi.exe", "opera.exe"];

    /// <exception cref="ArgumentException">Not a browser EXE PCPorter knows, or not one of its own pages.</exception>
    public static CallerOperation OpenBrowser(string exe, string page) => new(BrowserPage, [BrowserExe(exe), BrowserUrl(page)]);

    /// <exception cref="ArgumentException">Not an https address.</exception>
    public static CallerOperation OpenWebPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && url.Length <= 512 && !url.Any(c => char.IsControl(c) || c is '"' or ' ')
            ? new(WebPage, [url]) : throw new ArgumentException($"\"{url}\" is not an https address.", nameof(url));

    public static string BrowserExe(string exe)
    {
        TargetRules.CheckFile(exe);
        return BrowserExes.Contains(Path.GetFileName(exe), StringComparer.OrdinalIgnoreCase) ? exe : throw new ArgumentException($"{exe} is not a browser PCPorter opens.", nameof(exe));
    }

    /// <summary>A browser's own page (chrome://, edge://, about:, brave://, vivaldi://, opera://) or https; no spaces, quotes or control characters.</summary>
    public static string BrowserUrl(string page) =>
        System.Text.RegularExpressions.Regex.IsMatch(page, @"^((chrome|edge|brave|vivaldi|opera)://[a-z0-9-]+(/[a-zA-Z0-9/_-]*)?|about:[a-z]+|https://[^\s""]+)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
        && page.Length <= 512
            ? page : throw new ArgumentException($"\"{page}\" is not a browser page PCPorter opens.", nameof(page));

    /// <summary>Puts the desktop icons where they were (IFolderView::SelectAndPositionItems in the running Explorer, spike 0.9).</summary>
    public const string DesktopIcons = "position-desktop-icons";

    /// <param name="resolution">The old desktop's "WIDTHxHEIGHT": the icons are not moved when the new one differs.</param>
    /// <exception cref="ArgumentException">A name that is not a plain desktop item, or no icons.</exception>
    public static CallerOperation PositionDesktopIcons(string resolution, IReadOnlyList<(string Name, int X, int Y)> icons)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(resolution, "^[0-9]{1,5}x[0-9]{1,5}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new ArgumentException($"\"{resolution}\" is not a resolution.", nameof(resolution));
        if (icons.Count is 0 or > 1000) throw new ArgumentException("No icons to place, or too many.", nameof(icons));
        var args = new List<string> { resolution };
        foreach (var (name, x, y) in icons)
        {
            if (name.Length is 0 or > 260 || name.Any(c => char.IsControl(c) || c is '|' or '\\' or '/')) throw new ArgumentException($"\"{name}\" is not a desktop item name.", nameof(icons));
            args.Add(FormattableString.Invariant($"{x}|{y}|{name}"));
        }
        return new(DesktopIcons, args);
    }

    /// <summary>\\server\printer: two plain names, nothing that climbs, no control characters.</summary>
    public static string PrinterName(string name)
    {
        var parts = name.StartsWith(@"\\", StringComparison.Ordinal) ? name[2..].Split('\\') : [];
        if (parts is not [{ Length: > 0 } server, { Length: > 0 } printer] || name.Length > 260 || name.Any(char.IsControl)
            || server.Any(c => c is '/' or ':' or '"' or '*' or '?' or '<' or '>' or '|') || printer is "." or ".." || server is "." or "..")
            throw new ArgumentException($"\"{name}\" is not a shared printer name (\\\\server\\printer).", nameof(name));
        return name;
    }
}

/// <summary>A caller operation Windows refused; its message is for the owner.</summary>
public sealed class CallerOperationFailedException(string message) : InvalidOperationException(message);

/// <summary>
/// Carries out caller operations on the real new PC (the <c>caller</c> of <see cref="RealTargetSystem.ForSignedInUser"/>).
/// Each argument is checked again here. Refused inside a test run: tests use the fake or redirected target, which only
/// record the operations.
/// </summary>
public sealed class CallerOperationRunner
{
    readonly WingetInstaller? _winget;

    /// <param name="winget">The installer for user-scope installs; null when winget is not ready (they fail with why).</param>
    /// <exception cref="InvalidOperationException">Inside a test run.</exception>
    public CallerOperationRunner(WingetInstaller? winget)
    {
        if (TestHost.Active) throw new InvalidOperationException("Caller operations are never carried out inside a test run; tests use a fake.");
        _winget = winget;
    }

    /// <exception cref="CallerOperationFailedException">It did not work (the message says why).</exception>
    public void Run(CallerOperation op)
    {
        switch (op.Name)
        {
            case CallerOps.WingetForUser when op.Args is [var id, var source]:
                _ = CallerOps.InstallForUser(id, source);
                var r = (_winget ?? throw new CallerOperationFailedException("winget is not available on this PC.")).InstallForUser(id, source);
                if (!r.Ok) throw new CallerOperationFailedException(r.Message);
                break;
            case CallerOps.Wallpaper when op.Args is [var path]:
                if (!SystemParametersInfo(0x0014 /* SPI_SETDESKWALLPAPER */, 0, TargetRules.CheckFile(path), 0x01 | 0x02 /* SPIF_UPDATEINIFILE | SPIF_SENDCHANGE */))
                    throw new CallerOperationFailedException($"Windows did not take the wallpaper (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}).");
                break;
            case CallerOps.LockScreen when op.Args is [var path]:
                try
                {
                    var file = Windows.Storage.StorageFile.GetFileFromPathAsync(TargetRules.CheckFile(path)).AsTask().GetAwaiter().GetResult();
                    Windows.System.UserProfile.LockScreen.SetImageFileAsync(file).AsTask().GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or IOException)
                {
                    throw new CallerOperationFailedException($"Windows did not take the lock screen picture: {e.Message}");
                }
                break;
            case CallerOps.PrinterAdd when op.Args is [var printer]:
                if (!AddPrinterConnection(CallerOps.PrinterName(printer)))
                    throw new CallerOperationFailedException($"Windows did not add the printer {printer} (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}); add it in Settings > Printers.");
                break;
            case CallerOps.PrinterRemove when op.Args is [var printer]:
                if (!DeletePrinterConnection(CallerOps.PrinterName(printer)) && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() is not (1801 or 2))      // already gone
                    throw new CallerOperationFailedException($"Windows did not remove the printer {printer}.");
                break;
            case CallerOps.SettingsPage when op.Args is [var uri]:
                Shell(() => ShellDesktop.Open(CallerOps.OpenSettings(uri).Args[0], null), "Settings");
                break;
            case CallerOps.WebPage when op.Args is [var url]:
                Shell(() => ShellDesktop.Open(CallerOps.OpenWebPage(url).Args[0], null), "the page");
                break;
            case CallerOps.BrowserPage when op.Args is [var exe, var page]:
                _ = CallerOps.OpenBrowser(exe, page);
                if (!File.Exists(exe)) throw new CallerOperationFailedException($"{exe} is not on this PC; open the browser's import page by hand.");
                Shell(() => ShellDesktop.Open(exe, "\"" + page + "\""), Path.GetFileNameWithoutExtension(exe));
                break;
            case CallerOps.DesktopIcons when op.Args.Count >= 2:
                var resolution = op.Args[0];
                var icons = op.Args.Skip(1).Select(a => a.Split('|', 3)).Where(p => p.Length == 3 && int.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, out _)
                    && int.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out _))
                    .Select(p => (p[2], int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture))).ToList();
                _ = CallerOps.PositionDesktopIcons(resolution, icons);
                var now = FormattableString.Invariant($"{GetSystemMetrics(78)}x{GetSystemMetrics(79)}");          // SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN
                if (now != resolution)
                    throw new CallerOperationFailedException($"The desktop icons were not moved: the old desktop was {resolution}, this one is {now} (they would land in the wrong places).");
                Shell(() => ShellDesktop.PositionIcons(icons), "the desktop icons");
                break;
            default:
                throw new CallerOperationFailedException($"\"{op.Name}\" is not an operation PCPorter carries out.");
        }
    }

    static void Shell(Action open, string what)
    {
        try { open(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            throw new CallerOperationFailedException($"Windows did not open {what}: {e.Message}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("winspool.drv", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, EntryPoint = "AddPrinterConnectionW")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool AddPrinterConnection(string name);

    [System.Runtime.InteropServices.DllImport("winspool.drv", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, EntryPoint = "DeletePrinterConnectionW")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool DeletePrinterConnection(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, EntryPoint = "SystemParametersInfoW")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool SystemParametersInfo(uint action, uint param, string value, uint winIni);
}
