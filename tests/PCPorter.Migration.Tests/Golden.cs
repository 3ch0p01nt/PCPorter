namespace PCPorter.Migration.Tests;

/// <summary>
/// Golden-file check for item payloads: compares text with tests/PCPorter.Migration.Tests/Golden/&lt;name&gt;. Run
/// scripts/regress.ps1 -Accept (PCPORTER_ACCEPT=1) to rewrite them, then review with git diff. A mismatch writes
/// &lt;name&gt;.received next to the golden file.
/// </summary>
public static class Golden
{
    static readonly string Folder = FindFolder();

    static string FindFolder()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PCPorter.Migration.Tests.csproj"))) return Path.Combine(d.FullName, "Golden");
        throw new InvalidOperationException("Could not find the PCPorter.Migration.Tests project folder.");
    }

    public static void Check(string name, string actual)
    {
        Directory.CreateDirectory(Folder);
        var golden = Path.Combine(Folder, name);
        var received = golden + ".received.txt";        // git-ignored
        actual = actual.Replace("\r\n", "\n");
        if (Environment.GetEnvironmentVariable("PCPORTER_ACCEPT") == "1")
        {
            File.WriteAllText(golden, actual);
            File.Delete(received);
            return;
        }
        if (!File.Exists(golden))
        {
            File.WriteAllText(received, actual);
            Assert.Fail($"No golden file for '{name}'. Review {received}, then run scripts/regress.ps1 -Accept.");
        }
        var expected = File.ReadAllText(golden).Replace("\r\n", "\n");
        if (expected == actual) { File.Delete(received); return; }
        File.WriteAllText(received, actual);
        var e = expected.Split('\n');
        var a = actual.Split('\n');
        int i = 0;
        while (i < e.Length && i < a.Length && e[i] == a[i]) i++;
        Assert.Fail($"'{name}' changed at line {i + 1}:\n  golden:   {(i < e.Length ? e[i] : "<end>")}\n  received: {(i < a.Length ? a[i] : "<end>")}\nCompare {golden} with {received}.");
    }
}
