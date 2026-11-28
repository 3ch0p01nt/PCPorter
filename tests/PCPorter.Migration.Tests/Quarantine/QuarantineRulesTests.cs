using PCPorter.Collectors;
using PCPorter.Migration.Quarantine;

namespace PCPorter.Migration.Tests.Quarantine;

public class QuarantineRulesTests
{
    static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0];
    static readonly byte[] Mz = [(byte)'M', (byte)'Z', 0x90, 0];
    static readonly byte[] Text = "hello"u8.ToArray();

    [Theory]
    [InlineData("setup.EXE")]
    [InlineData("helper.dll")]
    [InlineData("run.ps1")]
    [InlineData("start.cmd")]
    [InlineData("go.bat")]
    [InlineData("x.vbs")]
    [InlineData("x.js")]
    [InlineData("x.hta")]
    [InlineData("tool.jar")]
    [InlineData("tweak.reg")]
    [InlineData("app.msix")]
    [InlineData("app.msi")]
    [InlineData("screen.scr")]
    [InlineData("evil.exe.")]          // Windows ignores the trailing dot: it is still a program
    [InlineData("evil.exe ")]
    public void Programs_scripts_and_installers_are_quarantined_by_extension(string name) =>
        Assert.Equal(QuarantineReason.Extension, QuarantineRules.Classify(name, Text));

    [Theory]
    [InlineData("budget.xlsm")]
    [InlineData("letter.docm")]
    [InlineData("deck.pptm")]
    [InlineData("template.dotm")]
    [InlineData("addin.xlam")]
    public void Office_files_that_can_hold_macros_are_quarantined(string name) =>
        Assert.Equal(QuarantineReason.Macro, QuarantineRules.Classify(name, Text));

    [Theory]
    [InlineData("windows.iso")]
    [InlineData("disk.img")]
    [InlineData("vm.vhd")]
    [InlineData("vm.VHDX")]
    public void Disk_images_are_quarantined(string name) =>
        Assert.Equal(QuarantineReason.DiskImage, QuarantineRules.Classify(name, Text));

    [Theory]
    [InlineData("holiday.jpg")]
    [InlineData("notes.txt")]
    [InlineData("noextension")]
    public void A_program_renamed_to_look_like_a_document_is_found_by_its_MZ_header(string name)
    {
        Assert.Equal(QuarantineReason.MzHeader, QuarantineRules.Classify(name, Mz));
        Assert.Equal(QuarantineReason.MzHeader, QuarantineRules.Classify(name, "ZM"u8));
    }

    [Theory]
    [InlineData("holiday.jpg")]
    [InlineData("letter.docx")]
    [InlineData("budget.xlsx")]
    [InlineData("photos.zip")]          // archives are copied; Defender scans inside them on the new PC
    [InlineData("song.mp3")]
    public void Ordinary_files_are_copied(string name) =>
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify(name, Jpeg));

    [Fact]
    public void Short_or_empty_files_are_not_mistaken_for_programs()
    {
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("a.txt", ReadOnlySpan<byte>.Empty));
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("a.txt", "M"u8));
    }

    [Fact]
    public void Shortcuts_to_programs_are_quarantined_shortcuts_to_documents_are_not()
    {
        Assert.Equal(QuarantineReason.Shortcut, QuarantineRules.Classify("Tool.lnk", Text, () => @"C:\Tools\x.exe"));
        Assert.Equal(QuarantineReason.Shortcut, QuarantineRules.Classify("Run.url", Text, () => "file:///C:/Tools/run.ps1"));
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("Letter.lnk", Text, () => @"C:\Users\bob\Documents\letter.docx"));
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("Site.url", Text, () => "https://example.com/"));
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("Broken.lnk", Text, () => null));
        Assert.Equal(QuarantineReason.None, QuarantineRules.Classify("Tool.lnk", Text));      // no reader given: not judged here
    }

    [Fact]
    public void Each_reason_has_a_stored_code_and_plain_words()
    {
        foreach (var r in Enum.GetValues<QuarantineReason>().Where(r => r != QuarantineReason.None))
        {
            Assert.Matches("^[a-z-]+$", QuarantineRules.Code(r));
            Assert.False(string.IsNullOrWhiteSpace(QuarantineRules.Describe(r)));
        }
        Assert.Equal("mz-header", QuarantineRules.Code(QuarantineReason.MzHeader));
        Assert.Equal("extension", QuarantineRules.Code(QuarantineReason.Extension));
    }

    [Theory]
    [InlineData(SignatureStatus.Valid, true)]
    [InlineData(SignatureStatus.Unsigned, false)]
    [InlineData(SignatureStatus.Invalid, false)]
    [InlineData(SignatureStatus.NotChecked, false)]
    [InlineData(SignatureStatus.FileMissing, false)]
    public void Only_validly_signed_files_can_be_opted_back_in(SignatureStatus status, bool allowed)
    {
        Assert.Equal(allowed, QuarantineRules.CanOptIn(new SignatureInfo(status, "Contoso", false)));
        Assert.Equal(allowed, QuarantineRules.CanOptIn(new SignatureInfo(status, "Contoso", false, ViaCatalog: true)));
    }

    [Fact]
    public void Header_bytes_needed_is_small() => Assert.InRange(QuarantineRules.HeaderBytes, 2, 64);
}
