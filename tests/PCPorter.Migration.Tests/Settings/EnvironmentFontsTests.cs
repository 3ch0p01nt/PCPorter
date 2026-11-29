using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6f: environment variables (user and machine, PATH split) and user fonts (valid .ttf/.otf/.ttc only).</summary>
public sealed class EnvironmentFontsTests
{
    [Fact]
    public void Environment_variables_are_kept_with_path_split_and_risky_ones_left_out()
    {
        using var f = new SettingsFixture(plantFiles: false);
        var json = f.Read(new EnvironmentGroup());
        var p = ItemJson.Read<EnvironmentPayload>(json);
        var bob = p.Users.Single().Variables.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal([@"%USERPROFILE%\AppData\Local\Programs\Python\Python312\", @"%USERPROFILE%\bin"], bob["Path"].PathEntries);
        Assert.Equal((RegType.ExpandString, true), (bob["Path"].Type, bob["Path"].Restore));
        Assert.Equal(("code", true), (bob["EDITOR"].Value, bob["EDITOR"].Restore));
        Assert.Equal((null, false), (bob["GITHUB_TOKEN"].Value, bob["GITHUB_TOKEN"].Restore));          // never kept
        Assert.False(bob["UserInitMprLogonScript"].Restore);
        Assert.False(bob["COR_PROFILER"].Restore);
        Assert.False(bob["TEMP"].Restore);
        var machine = p.Machine.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal([@"%SystemRoot%\system32", "%SystemRoot%", @"C:\Tools\bin"], machine["Path"].PathEntries);
        Assert.Equal((false, true), (machine["ComSpec"].Restore, machine["JAVA_HOME"].Restore));
        Assert.DoesNotContain(OldPcDrive.Canary, json, StringComparison.Ordinal);
        Assert.Contains(p.Notes, n => n.StartsWith("1 environment variable(s) looked like a password", StringComparison.Ordinal));
        Golden.Check("settings-environment.json", f.Scrub(json));
    }

    [Fact]
    public void Only_real_truetype_and_opentype_fonts_are_kept()
    {
        using var f = new SettingsFixture();
        var json = f.Read(new FontsGroup());
        var fonts = ItemJson.Read<FontsPayload>(json).Users.Single().Fonts.ToDictionary(x => Path.GetFileName(x.File), StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(fonts["Lato-Regular.ttf"].Kept);
        Assert.Equal("Lato Regular (TrueType)", fonts["Lato-Regular.ttf"].Name);
        Assert.NotNull(fonts["FiraCode.otf"].Kept);                                  // registered by file name only
        Assert.NotNull(fonts["Extra.ttc"].Kept);                                     // in the folder, not registered
        Assert.Contains("Not a valid font", fonts["bad.ttf"].Skipped);               // MZ under a font name
        Assert.Equal("The file is missing.", fonts["gone.ttf"].Skipped);
        Assert.Contains("Only TrueType and OpenType", fonts["readme.txt"].Skipped);
        Assert.Equal(File.ReadAllBytes(f.Drive.At(OldPcDrive.UserFonts + @"\Lato-Regular.ttf")),
            File.ReadAllBytes(Path.Combine(f.BackupFolder, fonts["Lato-Regular.ttf"].Kept!.StoredAt)));
        Golden.Check("settings-fonts.json", f.Scrub(json));
    }

    [Theory]
    [InlineData(".ttf", new byte[] { 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(".ttf", new byte[] { (byte)'O', (byte)'T', (byte)'T', (byte)'O', 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(".otf", new byte[] { (byte)'O', (byte)'T', (byte)'T', (byte)'O', 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(".ttc", new byte[] { (byte)'t', (byte)'t', (byte)'c', (byte)'f', 0, 0, 0, 0, 0, 0, 0, 0 }, true)]
    [InlineData(".ttc", new byte[] { 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    [InlineData(".ttf", new byte[] { 0, 1, 0, 0 }, false)]                         // too short to be a font
    [InlineData(".fon", new byte[] { (byte)'M', (byte)'Z', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, false)]
    public void The_font_header_must_match_the_extension(string ext, byte[] head, bool ok) => Assert.Equal(ok, FontsGroup.IsFont(ext, head));
}
