using System.Text;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Rules;

public class RuleFileTests
{
    const string Good = """
        {
          "format": 1,
          "id": "notepad-plus-plus",
          "name": "Notepad++",
          "processes": ["notepad++.exe"],
          "restoreAfterInstall": true,
          "files": ["%AppData%\\Notepad++\\config.xml", "%AppData%\\Notepad++\\*.xml", "%LocalAppData%\\Notepad++\\**"],
          "skip": [{ "path": "%AppData%\\Notepad++\\backup", "reason": "Unsaved-file backups of the old PC." }],
          "registry": ["HKCU\\Software\\Notepad++"]
        }
        """;

    static string With(string field, string json) => Good.Replace(field, json);

    [Fact]
    public void A_valid_rule_file_loads()
    {
        var rule = RuleFile.Parse(Good, "test.json");
        Assert.Equal("notepad-plus-plus", rule.Id);
        Assert.Equal("Notepad++", rule.Name);
        Assert.Equal(["notepad++.exe"], rule.Processes);
        Assert.True(rule.RestoreAfterInstall);
        Assert.Equal(3, rule.Files.Count);
        Assert.Equal(RuleRoot.AppData, rule.Files[0].Root);
        Assert.Equal(@"AppData\Roaming\Notepad++\config.xml", rule.Files[0].ProfileRelative);
        Assert.Equal(@"AppData\Local\Notepad++\**", rule.Files[2].ProfileRelative);
        var skip = Assert.Single(rule.Skip);
        Assert.Equal(@"AppData\Roaming\Notepad++\backup", skip.Path.ProfileRelative);
        Assert.Equal("Unsaved-file backups of the old PC.", skip.Reason);
        Assert.Equal([@"HKCU\Software\Notepad++"], rule.Registry);
        Assert.Equal("test.json", rule.Source);
    }

    [Fact]
    public void Optional_fields_can_be_left_out()
    {
        var rule = RuleFile.Parse("""{ "format": 1, "id": "x", "name": "X" }""", "x.json");
        Assert.Empty(rule.Files);
        Assert.Empty(rule.Skip);
        Assert.Empty(rule.Registry);
        Assert.Empty(rule.Processes);
        Assert.False(rule.RestoreAfterInstall);
    }

    public static TheoryData<string, string, string> Hostile => new()
    {
        { "unknown field", With("\"format\": 1,", "\"format\": 1, \"run\": \"calc.exe\","), "run" },
        { "duplicate field", With("\"format\": 1,", "\"format\": 1, \"id\": \"other\","), "" },
        { "missing id", """{ "format": 1, "name": "X" }""", "id" },
        { "newer format", With("\"format\": 1,", "\"format\": 2,"), "format" },
        { "bad id", With("\"id\": \"notepad-plus-plus\"", "\"id\": \"../../evil\""), "id" },
        { "null field", With("\"name\": \"Notepad++\"", "\"name\": null"), "" },
        { "wrong type", With("\"restoreAfterInstall\": true", "\"restoreAfterInstall\": \"yes\""), "" },
        { "comment", "// hi\n" + Good, "" },
        { "trailing comma", Good.Replace("\"HKCU\\\\Software\\\\Notepad++\"]", "\"HKCU\\\\Software\\\\Notepad++\",]"), "" },
        { "not json", "this is not json", "" },
        { "too deep", """{ "format": 1, "id": "x", "name": "X", "skip": [ { "path": [[[[[[[[]]]]]]]] } ] }""", "depth" },
        { "path traversal", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%\\\\..\\\\..\\\\..\\\\Windows\\\\win.ini"), ".." },
        { "absolute path", With("%AppData%\\\\Notepad++\\\\config.xml", "C:\\\\Windows\\\\System32"), "%" },
        { "unc path", With("%AppData%\\\\Notepad++\\\\config.xml", "\\\\\\\\server\\\\share\\\\x"), "%" },
        { "unknown variable", With("%AppData%\\\\Notepad++\\\\config.xml", "%SystemRoot%\\\\System32"), "SystemRoot" },
        { "variable not at the start", With("%AppData%\\\\Notepad++\\\\config.xml", "x\\\\%AppData%"), "%" },
        { "forward slashes", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%/Notepad++/config.xml"), "/" },
        { "stream name", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%\\\\a.txt:evil"), ":" },
        { "device path", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%\\\\?\\\\x"), "?" },
        { "dot segment", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%\\\\.\\\\x"), "." },
        { "empty segment", With("%AppData%\\\\Notepad++\\\\config.xml", "%AppData%\\\\\\\\x"), "empty" },
        { "registry outside HKCU Software", With("HKCU\\\\Software\\\\Notepad++", "HKLM\\\\SOFTWARE\\\\Microsoft"), "HKCU" },
        { "registry Run key", With("HKCU\\\\Software\\\\Notepad++", "HKCU\\\\Software\\\\Microsoft\\\\Windows\\\\CurrentVersion\\\\Run"), "Run" },
        { "registry classes", With("HKCU\\\\Software\\\\Notepad++", "HKCU\\\\Software\\\\Classes\\\\exefile"), "Classes" },
        { "registry traversal", With("HKCU\\\\Software\\\\Notepad++", "HKCU\\\\Software\\\\..\\\\Environment"), ".." },
        { "process with a path", With("\"notepad++.exe\"", "\"C:\\\\Tools\\\\notepad++.exe\""), "process" },
        { "process not an exe", With("\"notepad++.exe\"", "\"notepad++\""), "process" },
        { "empty skip reason", With("\"Unsaved-file backups of the old PC.\"", "\"\""), "reason" },
        { "too many files", With("\"%AppData%\\\\Notepad++\\\\*.xml\",", string.Concat(Enumerable.Repeat("\"%AppData%\\\\a\",", 101))), "100" },
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Hostile_rule_files_are_rejected(string what, string json, string mentions)
    {
        var e = Assert.Throws<RuleFileException>(() => RuleFile.Parse(json, "evil.json"));
        Assert.Contains("evil.json", e.Message);
        Assert.Contains(mentions, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(what));
    }

    [Fact]
    public void A_huge_file_is_refused_before_it_is_read()
    {
        var dir = Directory.CreateTempSubdirectory("pcporter-rules");
        try
        {
            var path = Path.Combine(dir.FullName, "big.json");
            File.WriteAllText(path, Good + new string(' ', RuleFile.MaxBytes));
            var e = Assert.Throws<RuleFileException>(() => RuleFile.Load(path));
            Assert.Contains("KB", e.Message);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void A_folder_loads_the_good_files_and_reports_the_bad_ones()
    {
        var dir = Directory.CreateTempSubdirectory("pcporter-rules");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "good.json"), Good, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir.FullName, "bad.json"), With("\"format\": 1,", "\"format\": 1, \"exec\": 1,"));
            File.WriteAllText(Path.Combine(dir.FullName, "same-id.json"), Good);
            File.WriteAllText(Path.Combine(dir.FullName, "readme.txt"), "not a rule");
            var set = RuleSet.LoadFolder(dir.FullName);
            var rule = Assert.Single(set.Rules);
            Assert.Equal("notepad-plus-plus", rule.Id);
            Assert.Equal(2, set.Problems.Count);
            Assert.Contains(set.Problems, p => p.Contains("bad.json") && p.Contains("exec"));
            Assert.Contains(set.Problems, p => p.Contains("same-id.json") && p.Contains("notepad-plus-plus"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void A_missing_folder_is_an_empty_rule_set() =>
        Assert.Empty(RuleSet.LoadFolder(Path.Combine(Path.GetTempPath(), "pcporter-no-such-rules-" + Guid.NewGuid())).Rules);

    [Fact]
    public void The_built_in_rules_are_all_valid_with_unique_ids()
    {
        var set = RuleSet.BuiltIn();
        Assert.Empty(set.Problems);
        Assert.True(set.Rules.Count >= 5, $"{set.Rules.Count} built-in rules");
        Assert.Equal(set.Rules.Count, set.Rules.Select(r => r.Id).Distinct().Count());
        Assert.Contains(set.Rules, r => r.Id == "firefox" && r.Skip.Count > 0);
        Assert.Contains(set.Rules, r => r.Id == "sticky-notes" && r.Files.Any(f => f.Root == RuleRoot.LocalAppData));
    }

    [Fact]
    public void An_owner_rule_cannot_replace_a_built_in_one()
    {
        var combined = RuleSet.Combine(RuleSet.BuiltIn(), new RuleSet([RuleFile.Parse(With("\"id\": \"notepad-plus-plus\"", "\"id\": \"firefox\""), "mine.json")], []));
        Assert.Single(combined.Rules, r => r.Id == "firefox");
        Assert.DoesNotContain(combined.Rules, r => r.Source == "mine.json");
        Assert.Contains(combined.Problems, p => p.Contains("mine.json") && p.Contains("firefox"));
    }
}
