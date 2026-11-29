using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Rules every move page (Backup.html, Migration.html, CHECKLIST.html, BEFORE-YOU-WIPE.html) follows, and a stable text
/// view of a page for the golden files (times, temporary folders and run ids scrubbed).
/// </summary>
public static partial class MovePageRules
{
    /// <summary>Every tag the move pages write. Anything else came from data that was not escaped.</summary>
    static readonly HashSet<string> AllowedTags =
    [
        "html", "head", "meta", "title", "style", "body", "header", "nav", "main", "section", "footer", "h1", "h2", "h3", "p", "div",
        "span", "b", "strong", "code", "br", "ul", "ol", "li", "table", "thead", "tbody", "tr", "th", "td", "details", "summary",
        "a", "label", "input", "script",
    ];

    [GeneratedRegex(@"<\s*/?\s*([a-zA-Z][a-zA-Z0-9-]*)")] private static partial Regex AnyTag();
    [GeneratedRegex(@"<[^>]*\son[a-z]+\s*=", RegexOptions.IgnoreCase)] private static partial Regex EventHandler();
    [GeneratedRegex(@"href=""([^""]*)""")] private static partial Regex Href();
    [GeneratedRegex(@"<script>(.*?)</script>", RegexOptions.Singleline)] private static partial Regex Script();
    [GeneratedRegex(@"script-src ('sha256-[A-Za-z0-9+/=]+')")] private static partial Regex ScriptSrc();
    [GeneratedRegex(@"<div class=""row [a-z]+"" data-mark=""[A-Za-z]+""><span class=""chip")] private static partial Regex RowWithChip();
    [GeneratedRegex(@"<div class=""row ")] private static partial Regex AnyRow();

    public static IReadOnlyList<string> Violations(string html)
    {
        var v = new List<string>();
        if (!html.Contains("default-src 'none'", StringComparison.Ordinal)) v.Add("The strict Content-Security-Policy is missing.");
        foreach (var tag in AnyTag().Matches(html).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct())
            if (!AllowedTags.Contains(tag)) v.Add($"Unexpected <{tag}> tag (data not escaped?).");
        // Inside a tag only: encoded text may say anything ("&lt;img src=x onerror=...&gt;" is harmless text).
        if (EventHandler().IsMatch(html) || Regex.IsMatch(html, @"<[^>]*javascript:", RegexOptions.IgnoreCase)) v.Add("An event handler or javascript: link appears.");
        foreach (var href in Href().Matches(html).Select(m => m.Groups[1].Value))
            if (href.StartsWith('#') && !html.Contains($" id=\"{href[1..]}\"", StringComparison.Ordinal)) v.Add($"The section link {href} leads nowhere.");
            else if (!(href.StartsWith('#') || href.StartsWith("ms-settings:", StringComparison.Ordinal) || Regex.IsMatch(href, @"^[A-Za-z-]+\.(html|txt)$")))
                v.Add($"A link that is not a section, a Windows settings page or a page beside it: {href}");
        if (Regex.IsMatch(html, @"<[^>]*\ssrc\s*=", RegexOptions.IgnoreCase)) v.Add("The page loads something.");
        var scripts = Script().Matches(html).Select(m => m.Groups[1].Value).ToList();
        if (scripts.Count > 1) v.Add("More than one script.");
        if (scripts.Count == 1)
        {
            var allowed = ScriptSrc().Match(html);
            if (!allowed.Success || allowed.Groups[1].Value != PCPorter.Reports.ReportKit.ScriptHash(scripts[0])) v.Add("The script is not the one the policy allows by its hash.");
            if (Regex.IsMatch(scripts[0], @"fetch|XMLHttpRequest|innerHTML|eval\(|import\(|https?:", RegexOptions.IgnoreCase)) v.Add("The script reaches out or builds HTML.");
        }
        else if (html.Contains("script-src", StringComparison.Ordinal)) v.Add("A script is allowed but there is none.");
        if (RowWithChip().Matches(html).Count != AnyRow().Matches(html).Count) v.Add("A row has no label.");
        v.AddRange(TextViolations(html));
        return v;
    }

    /// <summary>For every file PCPorter leaves for the owner (pages, HOW-TO-RESTORE.txt, restore-manual.ps1): no secret, no emoji.</summary>
    public static IReadOnlyList<string> TextViolations(string text)
    {
        var v = new List<string>();
        if (text.Contains(OldPcDrive.Canary, StringComparison.Ordinal)) v.Add("The canary secret appears.");
        foreach (var rune in text.EnumerateRunes())
            if (IsEmoji(rune)) { v.Add($"An emoji character U+{rune.Value:X4} appears."); break; }
        return v;
    }

    /// <summary>Pictographs, emoticons, dingbats and the emoji variation selector.</summary>
    static bool IsEmoji(Rune r) => r.Value is >= 0x1F000 and <= 0x1FAFF or >= 0x2600 and <= 0x27BF or 0xFE0F or >= 0x2B00 and <= 0x2BFF;

    /// <summary>With PCPORTER_PAGE_DUMP set to a folder: a copy of the page there, to look at it in a browser.</summary>
    public static void Dump(string name, string text)
    {
        if (Environment.GetEnvironmentVariable("PCPORTER_PAGE_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), text);
        }
    }

    public static void AssertHolds(string html)
    {
        var v = Violations(html);
        Assert.True(v.Count == 0, "Page rules broken:\n- " + string.Join("\n- ", v));
    }

    [GeneratedRegex(@"<style>.*?</style>|<script>.*?</script>", RegexOptions.Singleline)] private static partial Regex StyleOrScript();
    [GeneratedRegex(@"<span class=""chip [a-z]+"">([^<]*)</span>")] private static partial Regex Chip();
    [GeneratedRegex(@"</(p|li|tr|h1|h2|h3|summary|div|header|section|footer|ul|ol|table|thead|tbody|label)>|<br\s*/?>")] private static partial Regex BlockEnd();
    [GeneratedRegex(@"</t[dh]>")] private static partial Regex CellEnd();
    [GeneratedRegex(@"<input[^>]*type=""checkbox""[^>]*>")] private static partial Regex Box();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tag();
    [GeneratedRegex(@"\b\d{1,2} [A-Z][a-z]{2} \d{4}, \d{2}:\d{2}\b")] private static partial Regex Time();
    [GeneratedRegex(@"\b\d{8}T\d{6}Z_[0-9a-f]{6}\b")] private static partial Regex RunId();

    /// <summary>The page as text lines: labels in brackets, tick boxes as [ ], times and the given folders scrubbed.</summary>
    /// <param name="scrub">(text, replacement): temporary folders and the like.</param>
    public static string Extract(string html, params (string Text, string As)[] scrub)
    {
        var start = html.IndexOf("<main", StringComparison.Ordinal);
        var s = StyleOrScript().Replace(start >= 0 ? html[start..] : html, "");
        s = Chip().Replace(s, m => $"[{m.Groups[1].Value}] ");
        s = Box().Replace(s, m => m.Value.Contains(" checked", StringComparison.Ordinal) ? "[x] " : "[ ] ");
        s = s.Replace("</b><p>", "</b>: <p>", StringComparison.Ordinal);
        s = BlockEnd().Replace(s, "\n");
        s = CellEnd().Replace(s, " | ");
        s = WebUtility.HtmlDecode(Tag().Replace(s, ""));
        return Scrub(string.Join('\n', s.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim().TrimEnd('|').Trim()).Where(l => l.Length > 0)) + "\n", scrub);
    }

    /// <summary>Times, run ids and the given folders replaced; a check that nothing of this PC (user, machine name) is left.</summary>
    public static string Scrub(string text, params (string Text, string As)[] scrub)
    {
        foreach (var (t, a) in scrub.Where(x => x.Text.Length > 0).OrderByDescending(x => x.Text.Length)) text = text.Replace(t, a, StringComparison.OrdinalIgnoreCase);
        text = Time().Replace(text, "<time>");
        text = RunId().Replace(text, "<run>");
        text = text.Replace(PCPorter.Core.AppInfo.Version, "<version>", StringComparison.Ordinal);
        foreach (var mine in new[] { Environment.UserName, Environment.MachineName, Path.GetTempPath().TrimEnd('\\') })
            Assert.False(mine.Length > 3 && text.Contains(mine, StringComparison.OrdinalIgnoreCase), $"The golden text holds something of this PC: {mine}");
        return text.Replace("\r\n", "\n");
    }

    public static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
