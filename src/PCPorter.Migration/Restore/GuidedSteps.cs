namespace PCPorter.Migration.Restore;

/// <summary>One step the owner does by hand while PCPorter waits (plan 7 legend "G"): a browser's import page is open.</summary>
/// <param name="File">The file to pick on that page (bookmarks HTML, the temporary password CSV); null when there is none.</param>
public sealed record GuidedStep(string Title, string Instructions, string? File);

/// <summary>The owner's side of a guided step (the app shows it with Done and Skip).</summary>
public interface IGuidedSteps
{
    /// <summary>Blocks until the owner says the step is done (true) or skips it (false).</summary>
    /// <exception cref="OperationCanceledException">The run was cancelled.</exception>
    bool WaitUntilDone(GuidedStep step, CancellationToken ct);
}

/// <summary>No owner at the screen (the CLI, a test): every guided step is skipped.</summary>
public sealed class NoGuidedSteps : IGuidedSteps
{
    public static readonly NoGuidedSteps Instance = new();
    public bool WaitUntilDone(GuidedStep step, CancellationToken ct) => false;
}

/// <summary>
/// The temporary home of a browser password export while the owner imports it (plan 7.6, task 4.7): one folder per use
/// under %LocalAppData%\PCPorter\import of the account running PCPorter (only ever the signed-in user: the import is a
/// caller step), on a fixed drive of this PC, never on the backup drive, with an ACL that lets only SYSTEM,
/// Administrators and the signed-in user in (not inherited). The file is overwritten with zeros and deleted when the
/// step ends, however it ends (done, skipped, failed, cancelled); what a crash or a power cut left is swept at the
/// next start of any import, and by the secrets clean-up (task 4.9).
/// </summary>
public sealed class PasswordImports
{
    /// <param name="root">The folder that holds the per-use folders (tests: a temp folder).</param>
    /// <exception cref="ArgumentException">Not a folder on a fixed drive of this PC.</exception>
    public PasswordImports(string root)
    {
        Root = Path.GetFullPath(root);
        if (Path.GetPathRoot(Root) is not { Length: 3 } drive || new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new ArgumentException($"{Root} is not on a fixed drive of this PC; a password export is never put there.", nameof(root));
    }

    public string Root { get; }

    /// <summary>%LocalAppData%\PCPorter\import of the account running PCPorter. Refused inside a test run.</summary>
    public static PasswordImports ForThisUser()
    {
        if (TestHost.Active) throw new InvalidOperationException("A test run never uses PCPorter's real folders on this PC.");
        return new PasswordImports(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCPorter", "import"));
    }

    /// <summary>Writes <paramref name="content"/> as <paramref name="fileName"/> into a new private folder, hands its path to <paramref name="use"/>, then wipes it.</summary>
    /// <exception cref="InvalidOperationException">A folder in the way is a link (PCPorter never writes through one).</exception>
    public T With<T>(byte[] content, string fileName, Func<string, T> use)
    {
        Sweep();
        if (fileName.Length is 0 or > 100 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName is "." or "..") fileName = "passwords.csv";
        Directory.CreateDirectory(Root);
        if (new DirectoryInfo(Root).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException($"{Root} is a link; the password export is not put there.");
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        try
        {
            Core.Case.CaseFolder.CreatePrivate(folder);
            var file = Path.Combine(folder, fileName);
            using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                fs.Write(content);
                fs.Flush(flushToDisk: true);
            }
            return use(file);
        }
        finally { Wipe(folder); }
    }

    /// <summary>Removes every per-use folder (a crash's leftovers). Returns how many files were wiped.</summary>
    public int Sweep()
    {
        if (!Directory.Exists(Root) || new DirectoryInfo(Root).Attributes.HasFlag(FileAttributes.ReparsePoint)) return 0;
        int n = 0;
        foreach (var dir in Directory.EnumerateDirectories(Root)) n += Wipe(dir);
        foreach (var file in Directory.EnumerateFiles(Root)) { WipeFile(file); n++; }
        return n;
    }

    /// <summary>The folder's ACL is set and not inherited (for the tests and the report).</summary>
    public static bool IsPrivate(string folder) => new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected;

    static int Wipe(string folder)
    {
        if (!Directory.Exists(folder)) return 0;
        var info = new DirectoryInfo(folder);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { info.Delete(); return 0; }       // the link only, never its target
        int n = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) { WipeFile(file); n++; }
        Directory.Delete(folder, recursive: true);
        return n;
    }

    /// <summary>Zeros over the content, then the file is deleted (never to the Recycle Bin).</summary>
    public static void WipeFile(string file)
    {
        var info = new FileInfo(file);
        if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            info.Attributes = FileAttributes.Normal;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None);
            var zeros = new byte[64 * 1024];
            for (long left = fs.Length; left > 0; left -= zeros.Length) fs.Write(zeros, 0, (int)Math.Min(zeros.Length, left));
            fs.Flush(flushToDisk: true);
        }
        info.Delete();
    }
}
