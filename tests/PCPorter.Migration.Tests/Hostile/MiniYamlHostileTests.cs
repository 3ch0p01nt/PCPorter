using System.Text;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;
using Xunit.Abstractions;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: <see cref="MiniYaml"/> and <see cref="LudusaviManifest"/> on hostile text. Today only the bundled snapshot
/// is parsed, but the manifest reader takes any manifest (up to <see cref="LudusaviManifest.MaxBytes"/>), so it must
/// stay bounded: only <see cref="InvalidDataException"/>, no hang, and memory in line with the node cap.
/// </summary>
public sealed class MiniYamlHostileTests(ITestOutputHelper output)
{
    const string Manifest = """
        Some Game:
          files:
            <winAppData>/Some Game/save*.dat:
              tags:
                - save
              when:
                - os: windows
                  store: steam
            "<home>/Saved Games/Some \"Game\"": {}
          registry:
            HKEY_CURRENT_USER/Software/Some Game:
              tags: [] # comment
          installDir:
            SomeGame: {}
          steam:
            id: 12345
        'Other '' Game':
          alias: Some Game
        """;

    static void Parses(string yaml) => Bounded.Allows(() => MiniYaml.Parse(yaml), 4 * Bounded.MB + 16L * yaml.Length, typeof(InvalidDataException));
    static void Bad(string yaml) => Bounded.Refuses<InvalidDataException>(() => MiniYaml.Parse(yaml), 4 * Bounded.MB + 16L * yaml.Length);

    [Fact]
    public void The_sample_manifest_parses() => Assert.Equal(2, LudusaviManifest.Parse(Manifest).Count);

    [Fact]
    public void A_manifest_cut_short_anywhere_or_garbage_only_throws_InvalidDataException()
    {
        var rng = new Random(7);
        const string Yaml = "- :'\"#\\ {}[]\nab";
        var cases = Bounded.Truncations(Manifest)
            .Concat(Bounded.Garbage(seed: 1).Select(b => Encoding.Latin1.GetString(b)))
            .Concat(Enumerable.Range(0, 2000).Select(_ => new string(Enumerable.Range(0, rng.Next(1, 80)).Select(_ => Yaml[rng.Next(Yaml.Length)]).ToArray())));
        Bounded.Each(cases, y => MiniYaml.Parse(y), Bounded.MB, typeof(InvalidDataException));
        Bounded.Each(Bounded.Truncations(Manifest), y => LudusaviManifest.Parse(y), Bounded.MB, typeof(InvalidDataException));
    }

    [Fact]
    public void Deep_nesting_by_dashes_keys_or_indentation_stops_at_the_depth_cap()
    {
        Bad(string.Concat(Enumerable.Repeat("- ", 100_000)) + "a: b");
        Bad(string.Concat(Enumerable.Range(0, 300).Select(i => new string(' ', 2 * i) + "- a:\n")));
        Bad(string.Concat(Enumerable.Range(0, 300).Select(i => new string(' ', i) + "a:\n")) + new string(' ', 300) + "b: c");
        Bad(string.Concat(Enumerable.Range(0, 300).Select(i => new string(' ', 2 * i) + "-\n")) + "x");
        Bad(string.Concat(Enumerable.Range(0, 300).Select(i => new string(' ', 2 * i) + "\"k\":\n")) + "x");
        Parses(string.Concat(Enumerable.Repeat("- ", 100_000)) + "x");          // "- - x" is an item whose text is "- x"
    }

    [Theory]
    [InlineData("a: \"abc")]
    [InlineData("a: 'abc")]
    [InlineData("\"abc: d")]
    [InlineData("'abc: d")]
    [InlineData("- \"x")]
    [InlineData("a: \"x\" y")]
    [InlineData("a: \"\\\"")]
    [InlineData("a: \"\\u\"")]
    [InlineData("a: \"\\u1\"")]
    [InlineData("a: \"\\u12\"")]
    [InlineData("a: \"\\u123\"")]
    [InlineData("a: \"\\uZZZZ\"")]
    [InlineData("a: \"\\x41\"")]
    [InlineData("a: \"x\\\"")]
    [InlineData("a: &anchor x")]
    [InlineData("a: *alias")]
    [InlineData("a: |")]
    [InlineData("a: [x]")]
    [InlineData("a: b\n---\nc: d")]
    [InlineData("a:\tb")]
    [InlineData("a: b\na: c")]
    [InlineData(": b")]
    [InlineData("a: b\n  c: d")]
    public void Unclosed_quotes_bad_escapes_and_unsupported_yaml_are_refused(string yaml) => Bad(yaml);

    [Fact]
    public void A_unicode_escape_at_the_very_end_of_a_value_is_read()
    {
        var map = Assert.IsType<YamlMap>(MiniYaml.Parse("a: \"x\\u0041\""));
        Assert.Equal("xA", Assert.IsType<YamlScalar>(map["a"]).Value);
    }

    [Fact]
    public void A_very_long_line_is_read_once()
    {
        var yaml = "a: " + new string('x', 4_000_000);
        var (thrown, allocated) = Bounded.Measure(() => MiniYaml.Parse(yaml), 8L * yaml.Length);
        Assert.Null(thrown);
        output.WriteLine($"one line of {yaml.Length:N0} chars: {allocated:N0} bytes allocated");
        Bad("a: \"" + new string('x', 4_000_000));
    }

    [Fact]
    public void Blank_lines_cost_nothing_per_line()
    {
        var blank = new string('\n', 8_000_000) + string.Concat(Enumerable.Repeat("   \r\n", 1_000_000));
        var (thrown, allocated) = Bounded.Measure(() => LudusaviManifest.Parse(blank), Bounded.MB);
        Assert.Null(thrown);
        output.WriteLine($"{blank.Length:N0} chars of blank lines: {allocated:N0} bytes allocated");
    }

    [Fact]
    public void Short_lines_stop_at_the_node_cap_before_the_rest_is_read()
    {
        // 6 million "- a" lines, over MiniYaml.MaxNodes (every line kept makes at least one node): stopped while the
        // lines are read, at about 70 bytes per line. Splitting all the text first, then building nodes until the cap,
        // took over twice that (and 2 GB for a 64 MB manifest of such lines).
        var yaml = string.Concat(Enumerable.Repeat("- a\n", 6_000_000));
        var (thrown, allocated) = Bounded.Measure(() => LudusaviManifest.Parse(yaml), 100L * MiniYaml.MaxNodes, seconds: 30);
        Assert.IsType<InvalidDataException>(thrown);
        output.WriteLine($"{yaml.Length:N0} chars of short lines: {allocated:N0} bytes allocated before {thrown!.Message}");
    }
}
