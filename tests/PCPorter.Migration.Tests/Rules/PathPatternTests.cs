using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Rules;

public class PathPatternTests
{
    [Theory]
    [InlineData(@"AppData\Roaming\Notepad++", @"AppData\Roaming\Notepad++", true)]
    [InlineData(@"AppData\Roaming\Notepad++", @"AppData\Roaming\notepad++\config.xml", true)]     // a folder covers what is in it
    [InlineData(@"AppData\Roaming\Notepad++", @"AppData\Roaming\Notepad++Old", false)]
    [InlineData(@"AppData\Roaming\Notepad++", @"AppData\Roaming", false)]
    [InlineData(@"AppData\Roaming\Notepad++\*.xml", @"AppData\Roaming\Notepad++\config.xml", true)]
    [InlineData(@"AppData\Roaming\Notepad++\*.xml", @"AppData\Roaming\Notepad++\config.json", false)]
    [InlineData(@"AppData\Local\Packages\*\LocalCache", @"AppData\Local\Packages\App_123\LocalCache\x\y.bin", true)]
    [InlineData(@"AppData\Local\Packages\*\LocalCache", @"AppData\Local\Packages\App_123\LocalState\y.bin", false)]
    [InlineData(@"AppData\Local\Foo\**\settings.json", @"AppData\Local\Foo\settings.json", true)]
    [InlineData(@"AppData\Local\Foo\**\settings.json", @"AppData\Local\Foo\a\b\settings.json", true)]
    [InlineData(@"AppData\Local\Foo\**\settings.json", @"AppData\Local\Foo\a\b\other.json", false)]
    [InlineData(@"AppData\Local\Foo\**", @"AppData\Local\Foo\a\b\c.txt", true)]
    [InlineData(@"OneDrive*", @"OneDrive - Contoso\file.txt", true)]
    public void Matches_a_path_or_anything_under_it(string pattern, string path, bool expected) =>
        Assert.Equal(expected, PathPattern.Parse(pattern).Matches(path));

    [Theory]
    [InlineData(@"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState", @"AppData\Local", true)]
    [InlineData(@"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState", @"AppData\Local\Packages", true)]
    [InlineData(@"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState", @"AppData\Local\Google", false)]
    [InlineData(@"AppData\Local\Packages\*\LocalState", @"AppData\Local\Packages\Anything", true)]
    [InlineData(@"AppData\Local\Foo\**\x.json", @"AppData\Local\Foo\deep\deeper", true)]
    [InlineData(@"AppData\Local\Foo", @"AppData\Local\Foo\inside", true)]
    public void Tells_whether_a_folder_can_hold_a_match(string pattern, string folder, bool expected) =>
        Assert.Equal(expected, PathPattern.Parse(pattern).CouldMatchInside(folder));

    [Fact]
    public void Separators_and_case_do_not_matter_in_the_path() =>
        Assert.True(PathPattern.Parse(@"AppData\Roaming\Code\User").Matches("appdata/roaming/code/user/settings.json"));
}
