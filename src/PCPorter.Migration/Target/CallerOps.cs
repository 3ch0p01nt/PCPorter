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
            default:
                throw new CallerOperationFailedException($"\"{op.Name}\" is not an operation PCPorter carries out.");
        }
    }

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
