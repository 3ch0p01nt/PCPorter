using System.Text;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: an owner's rule file (rules\apps\*.json) may come from anyone. Whatever it holds, <see cref="RuleFile"/>
/// throws only <see cref="RuleFileException"/>, the one type <see cref="RuleSet"/> catches, so one bad file is reported
/// and the other rules still load.
/// </summary>
public sealed class RuleFileHostileTests
{
    static readonly (string Field, string Value)[] Fields =
    [
        ("format", "1"),
        ("id", "\"notepad-plus-plus\""),
        ("name", "\"Notepad++\""),
        ("processes", "[\"notepad++.exe\"]"),
        ("restoreAfterInstall", "true"),
        ("files", "[\"%AppData%\\\\Notepad++\\\\config.xml\"]"),
        ("skip", "[{ \"path\": \"%AppData%\\\\Notepad++\\\\backup\", \"reason\": \"Unsaved-file backups.\" }]"),
        ("registry", "[\"HKCU\\\\Software\\\\Notepad++\"]"),
    ];

    /// <summary>The valid rule file with <paramref name="field"/> set to <paramref name="value"/> (its raw JSON).</summary>
    static string With(string? field = null, string? value = null, string id = "notepad-plus-plus") =>
        "{\n" + string.Join(",\n", Fields.Select(f => $"  \"{f.Field}\": {(f.Field == field ? value : f.Field == "id" ? $"\"{id}\"" : f.Value)}")) + "\n}";

    static void Rejected(string json) => Bounded.Refuses<RuleFileException>(() => RuleFile.Parse(json, "hostile.json"), Bounded.MB);

    [Fact]
    public void The_base_rule_file_is_valid() => Assert.Equal("notepad-plus-plus", RuleFile.Parse(With(), "good.json").Id);

    [Theory]
    [InlineData("files", "[null]")]
    [InlineData("files", "[\"%AppData%\\\\a\", null]")]
    [InlineData("processes", "[null]")]
    [InlineData("registry", "[null]")]
    [InlineData("skip", "[null]")]
    [InlineData("skip", "[{ \"path\": \"%AppData%\\\\a\", \"reason\": \"r\" }, null]")]
    public void Null_elements_in_a_list_are_a_bad_rule_file_not_a_crash(string field, string value) => Rejected(With(field, value));

    [Theory]
    [InlineData("format", "null")]
    [InlineData("format", "\"1\"")]
    [InlineData("format", "1e400")]
    [InlineData("format", "99999999999999999999")]
    [InlineData("format", "1.5")]
    [InlineData("id", "null")]
    [InlineData("id", "7")]
    [InlineData("name", "null")]
    [InlineData("name", "[\"a\"]")]
    [InlineData("processes", "null")]
    [InlineData("processes", "\"a.exe\"")]
    [InlineData("restoreAfterInstall", "\"yes\"")]
    [InlineData("restoreAfterInstall", "null")]
    [InlineData("files", "null")]
    [InlineData("files", "[1]")]
    [InlineData("files", "[{}]")]
    [InlineData("files", "\"%AppData%\\\\x\"")]
    [InlineData("skip", "null")]
    [InlineData("skip", "{}")]
    [InlineData("skip", "[{}]")]
    [InlineData("skip", "[[]]")]
    [InlineData("skip", "[{ \"path\": null, \"reason\": \"x\" }]")]
    [InlineData("skip", "[{ \"path\": \"%AppData%\\\\x\" }]")]
    [InlineData("skip", "[{ \"path\": \"%AppData%\\\\x\", \"reason\": null }]")]
    [InlineData("skip", "[{ \"path\": 5, \"reason\": \"x\" }]")]
    [InlineData("registry", "[[\"HKCU\\\\Software\\\\x\"]]")]
    public void Wrong_types_and_nulls_in_any_field_are_a_bad_rule_file(string field, string value) => Rejected(With(field, value));

    [Fact]
    public void A_rule_file_cut_short_anywhere_is_a_bad_rule_file()
    {
        // Every prefix is refused (none is a whole rule file): only RuleFileException, no other type.
        Bounded.Each(Bounded.Truncations(With()), cut => RuleFile.Parse(cut, "cut.json"), Bounded.MB, typeof(RuleFileException));
        Assert.All(Bounded.Truncations(With()), cut => Assert.Throws<RuleFileException>(() => RuleFile.Parse(cut, "cut.json")));
    }

    [Fact]
    public void Garbage_bytes_are_a_bad_rule_file()
    {
        Bounded.Each(Bounded.Garbage(), bytes => RuleFile.Parse(bytes, "garbage.json"), Bounded.MB, typeof(RuleFileException));
        foreach (var root in new[] { "null", "[]", "\"x\"", "1", "true", "{}", "[null]", "", ((char)0xFEFF).ToString() }) Rejected(root);
    }

    [Fact]
    public void Deep_nesting_and_a_huge_file_are_refused_within_the_size_cap()
    {
        Rejected(new string('[', 100_000) + new string(']', 100_000));
        Rejected(With("processes", new string('[', 50) + "\"a.exe\"" + new string(']', 50)));
        Rejected(With("skip", new string('{', 3000)));
        // Over the 64 KB cap: refused before it is parsed.
        var huge = Encoding.UTF8.GetBytes(With("name", "\"" + new string('a', RuleFile.MaxBytes) + "\""));
        Bounded.Refuses<RuleFileException>(() => RuleFile.Parse(huge, "huge.json"), Bounded.MB);
        // A many-element list under the cap: counted and refused.
        var many = With("processes", "[" + string.Join(",", Enumerable.Repeat("\"a.exe\"", 7000)) + "]");
        Assert.True(Encoding.UTF8.GetByteCount(many) < RuleFile.MaxBytes);
        Rejected(many);
    }

    [Fact]
    public void One_hostile_owner_rule_file_does_not_stop_the_others_from_loading()
    {
        var folder = Directory.CreateTempSubdirectory("pcporter-hostile-rules").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "a-null.json"), With("processes", "[null]", id: "a-null"));
            File.WriteAllText(Path.Combine(folder, "b-skip.json"), With("skip", "[null]", id: "b-skip"));
            File.WriteAllBytes(Path.Combine(folder, "c-garbage.json"), [0xFF, 0xFE, 0x00, 0x7B]);
            File.WriteAllText(Path.Combine(folder, "d-good.json"), With());
            RuleSet set = null!;
            Bounded.Allows(() => set = RuleSet.LoadFolder(folder), 4 * Bounded.MB);
            Assert.Equal("notepad-plus-plus", Assert.Single(set.Rules).Id);
            Assert.Equal(3, set.Problems.Count);
        }
        finally { TempTree.Remove(folder); }
    }
}
