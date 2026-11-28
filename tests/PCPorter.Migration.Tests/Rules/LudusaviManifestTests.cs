using System.Diagnostics;
using System.Text;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Rules;

/// <summary>Task 2.5a: the Ludusavi manifest in its YAML format, the bundled snapshot, and hostile files.</summary>
public sealed class LudusaviManifestTests
{
    /// <summary>The example of the manifest's README, in its shape (placeholders, tags, when, installDir, registry, steam).</summary>
    const string Sample = """
        # comment
        Sample Title:
          files:
            <base>/saves:
              tags:
                - save
            <base>/settings.json:
              when:
                - os: windows
                - os: linux
              tags:
                - config
            <base>/other:
              when:
                - os: mac
                  store: steam
            <winAppData>/Sample/<storeUserId>/*.sav: {}
          installDir:
            SampleTitle: {}
          registry:
            HKEY_CURRENT_USER/Software/Sample Title:
              tags:
                - save
                - config
          steam:
            id: 123
        "Quoted: Name #1":
          alias: Sample Title
        'It''s Here':
          files:
            <winDocuments>/My Games/It's Here:
              tags:
              - save
        Empty Game:
        """;

    [Fact]
    public void A_manifest_sample_is_read_with_paths_tags_constraints_registry_and_ids()
    {
        var games = LudusaviManifest.Parse(Sample).ToDictionary(g => g.Name);
        Assert.Equal(["Sample Title", "Quoted: Name #1", "It's Here"], games.Keys);
        var g = games["Sample Title"];
        Assert.Equal(["<base>/saves", "<base>/settings.json", "<base>/other", "<winAppData>/Sample/<storeUserId>/*.sav"], g.Files.Select(f => f.Path));
        Assert.Equal(["config"], g.Files[1].Tags);
        Assert.Equal([new GameConstraint("windows", null), new GameConstraint("linux", null)], g.Files[1].When);
        Assert.Equal([new GameConstraint("mac", "steam")], g.Files[2].When);
        Assert.Equal([true, true, false, true], g.Files.Select(f => f.OnWindows));
        Assert.Equal("HKEY_CURRENT_USER/Software/Sample Title", g.Registry.Single().Path);
        Assert.Equal(["save", "config"], g.Registry.Single().Tags);
        Assert.Equal(["SampleTitle"], g.InstallDirs);
        Assert.Equal(123, g.SteamId);
        Assert.Equal("Sample Title", games["Quoted: Name #1"].Alias);
        Assert.Equal(["save"], games["It's Here"].Files.Single().Tags);                    // a sequence at its key's indent
        Assert.Equal("<winDocuments>/My Games/It's Here", games["It's Here"].Files.Single().Path);
    }

    [Fact]
    public void The_bundled_snapshot_loads_and_holds_common_games_with_Windows_paths()
    {
        var games = LudusaviManifest.Bundled();
        Assert.True(games.Count >= 8);
        Assert.Contains(games, g => g.Name == "Stardew Valley" && g.Files.Any(f => f.Path.StartsWith("<winAppData>/", StringComparison.Ordinal)));
        Assert.Contains(games, g => g.Name == "Cities: Skylines" && g.SteamId == 255710);
        Assert.Contains(games, g => g.Registry.Count > 0);
        Assert.All(games, g => Assert.True(g.Files.Count > 0));
        using var s = typeof(LudusaviManifest).Assembly.GetManifestResourceStream(LudusaviManifest.ResourceName)!;
        Assert.Contains("CC BY-NC-SA 4.0", new StreamReader(s).ReadToEnd());                 // attribution travels with the data
    }

    [Theory]
    [InlineData("a: &x b\nc: *x")]
    [InlineData("a: *x")]
    [InlineData("a: !!str b")]
    [InlineData("a: |\n  text")]
    [InlineData("a: [1, 2]")]
    [InlineData("a:\n\tb: c")]
    [InlineData("a: 1\na: 2")]
    [InlineData("a: \"open")]
    [InlineData("a: 1\n---\nb: 2")]
    [InlineData("a:\n  b: 1\n c: 2")]
    [InlineData("just text")]
    public void Unsupported_or_broken_yaml_is_refused(string yaml) => Assert.Throws<InvalidDataException>(() => MiniYaml.Parse(yaml));

    [Fact]
    public void Nesting_deeper_than_the_cap_is_refused()
    {
        var sb = new StringBuilder();
        for (int i = 0; i <= MiniYaml.MaxDepth + 1; i++) sb.Append(new string(' ', i * 2)).Append("k").Append(i).Append(":\n");
        Assert.Throws<InvalidDataException>(() => MiniYaml.Parse(sb.ToString()));
    }

    [Fact]
    public void Random_input_is_refused_or_read_but_never_crashes()
    {
        var rng = new Random(7);
        const string alphabet = " :-\"'#\n\r{}[]<>/abcXYZ019&*!|\\\t";
        for (int i = 0; i < 3000; i++)
        {
            var text = new string(Enumerable.Range(0, rng.Next(0, 120)).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
            try { LudusaviManifest.Parse(text); }
            catch (InvalidDataException) { }
        }
    }

    [Fact]
    public void A_large_manifest_is_read_in_linear_time()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 40_000; i++)
            sb.Append($"Game {i}:\n  files:\n    <winAppData>/G{i}/saves:\n      tags:\n        - save\n  steam:\n    id: {i + 1}\n");
        var watch = Stopwatch.StartNew();
        Assert.Equal(40_000, LudusaviManifest.Parse(sb.ToString()).Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }
}
