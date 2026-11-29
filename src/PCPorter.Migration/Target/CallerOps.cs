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
            default:
                throw new CallerOperationFailedException($"\"{op.Name}\" is not an operation PCPorter carries out.");
        }
    }
}
