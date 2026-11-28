using System.Diagnostics;

namespace PCPorter.TestKit;

/// <summary>Helpers for test folders that hold links, odd names and long paths.</summary>
public static class TempTree
{
    /// <summary>
    /// Deletes a test folder through \\?\ paths (names with trailing dots, paths over 260 characters). Links are removed
    /// themselves, never walked into (a junction loop or a junction to a real folder stays safe).
    /// </summary>
    public static void Remove(string path)
    {
        var p = Prefix(path);
        if (!Directory.Exists(p)) return;
        RemoveInside(p);
        Directory.Delete(p);
    }

    static void RemoveInside(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.Directory))
            {
                if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) RemoveInside(entry.FullName);
                entry.Attributes = FileAttributes.Directory;
                Directory.Delete(entry.FullName);         // a link: only the link goes
            }
            else
            {
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }
        }
    }

    static string Prefix(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + Path.GetFullPath(path);

    /// <summary>Runs a cmd.exe built-in (mklink /J, mklink /H: no administrator rights needed). True when it succeeded.</summary>
    public static bool Cmd(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("/c");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0;
    }
}
