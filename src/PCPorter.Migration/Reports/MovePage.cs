using System.Globalization;
using System.Text;
using PCPorter.Reports;

namespace PCPorter.Migration.Reports;

/// <summary>The state a row of a move page shows (its label always comes from here).</summary>
public enum Mark { Done, Skipped, Failed, ToDo, Note, Deleted, Waiting }

/// <summary>
/// The parts the move pages share (Backup.html, Migration.html, CHECKLIST.html, BEFORE-YOU-WIPE.html), on top of the
/// report kit: the summary box, the section list, rows with a label, plain counts and sizes. Every value goes through
/// <see cref="E"/> (redacted, then HTML-encoded); links are made only to Windows' own ms-settings: pages and to the
/// pages beside it, never to a value from the old PC.
/// </summary>
public static class MovePage
{
    public static string E(string? s) => ReportKit.E(s);

    public static string Label(Mark m) => m switch
    {
        Mark.Done => "Done", Mark.Skipped => "Skipped", Mark.Failed => "Failed", Mark.ToDo => "To do",
        Mark.Deleted => "Deleted", Mark.Waiting => "Waiting", _ => "Note",
    };

    public static string Cls(Mark m) => m switch { Mark.Done or Mark.Deleted => "good", Mark.Failed => "bad", Mark.ToDo or Mark.Waiting => "look", _ => "note" };

    /// <summary>The summary box, the section list and the start of main.</summary>
    /// <param name="sections">(anchor id, title) of each section, in order.</param>
    public static void Open(StringBuilder h, string title, string eyebrow, string heading, string line, Mark level, IEnumerable<string> facts,
        IReadOnlyList<(string Id, string Title)> sections, string? script = null, string? extraCss = null, string? pageKey = null)
    {
        ReportKit.Head(h, title, extraCss, script);
        h.Append("<a class=\"skip\" href=\"#main\">Skip to the page</a>");
        h.Append("<nav class=\"toc\" aria-label=\"Sections\"><strong>Sections</strong><ol>");
        foreach (var (id, t) in sections) h.Append($"<li><a href=\"#{id}\">{E(t)}</a></li>");
        h.Append(pageKey is null ? "</ol></nav><main id=\"main\">" : $"</ol></nav><main id=\"main\" data-page=\"{E(pageKey)}\">");
        var icon = level switch { Mark.Done or Mark.Deleted => "OK", Mark.Failed => "!", _ => "i" };
        h.Append($"<header id=\"summary\" class=\"verdict {Cls(level)}\"><div class=\"icon\" aria-hidden=\"true\">{icon}</div><div>");
        h.Append($"<p class=\"eyebrow\">{E(eyebrow)}</p><h1>{E(heading)}</h1><p>{E(line)}</p><ul class=\"facts\">");
        foreach (var f in facts) h.Append($"<li>{E(f)}</li>");
        h.Append("</ul></div></header>");
    }

    public static void Close(StringBuilder h, string footer, string? script = null)
    {
        h.Append($"</main><footer>{E(footer)}</footer>");
        if (script is not null) h.Append("<script>").Append(script).Append("</script>");
        h.Append("</body></html>");
    }

    /// <summary>One row: its label from <paramref name="mark"/>, a title, text and an optional "Why is this here?" detail.</summary>
    /// <param name="linkHtml">A link made by PCPorter itself (<see cref="SettingsLink"/>, a page beside this one), shown under the text.</param>
    public static string Row(Mark mark, string title, string? text, string? detail = null, string? linkHtml = null)
    {
        var sb = new StringBuilder($"<div class=\"row {Cls(mark)}\" data-mark=\"{mark}\"><span class=\"chip {Cls(mark)}\">{Label(mark)}</span><div><b>{E(title)}</b>");
        if (!string.IsNullOrWhiteSpace(text)) sb.Append($"<p>{E(text)}</p>");
        if (!string.IsNullOrEmpty(linkHtml)) sb.Append($"<p>{linkHtml}</p>");
        if (!string.IsNullOrWhiteSpace(detail)) sb.Append($"<details><summary>Details</summary><p>{E(detail)}</p></details>");
        return sb.Append("</div></div>").ToString();
    }

    /// <summary>A table with a header row; every cell is encoded.</summary>
    public static void Table(StringBuilder h, IReadOnlyList<string> head, IEnumerable<IReadOnlyList<string?>> rows)
    {
        h.Append("<table><thead><tr>");
        foreach (var c in head) h.Append($"<th scope=\"col\">{E(c)}</th>");
        h.Append("</tr></thead><tbody>");
        foreach (var r in rows)
        {
            h.Append("<tr>");
            foreach (var c in r) h.Append($"<td>{E(c)}</td>");
            h.Append("</tr>");
        }
        h.Append("</tbody></table>");
    }

    /// <summary>A link to one of Windows' own settings pages; anything else is shown as text, never as a link.</summary>
    public static string SettingsLink(string? link, string text = "Open the setting")
    {
        if (link is null) return "";
        return IsSettingsLink(link) ? $"<a href=\"{link}\">{E(text)}</a>" : $"<span class=\"url\">{E(link)}</span>";
    }

    /// <summary>ms-settings:page (letters, digits, dashes): the only links the move pages make.</summary>
    public static bool IsSettingsLink(string link) =>
        link.StartsWith("ms-settings:", StringComparison.Ordinal) && link.Length is > 12 and < 80
        && link[12..].All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>A step's text without its title repeated in front ("Wi-Fi \"Home\": Wi-Fi \"Home\": enter ...").</summary>
    public static string Detail(string title, string detail) =>
        detail.StartsWith(title + ":", StringComparison.Ordinal) && detail.Length > title.Length + 2 ? char.ToUpperInvariant(detail[title.Length + 2]) + detail[(title.Length + 3)..] : detail;

    public static string S(int n) => n == 1 ? "" : "s";

    public static string Count(int n, string one, string? many = null) =>
        n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many ?? one + "s");

    public static string Size(long bytes) => bytes switch
    {
        >= 1_000_000_000_000 => (bytes / 1e12).ToString("0.#", CultureInfo.InvariantCulture) + " TB",
        >= 1_000_000_000 => (bytes / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1_000_000 => (bytes / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        >= 1_000 => (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    /// <summary>A UTC time from backup.db or a journal ("O" format), shown in this PC's time zone; null when absent or unreadable.</summary>
    public static string? When(string? utc) =>
        DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? When(t) : null;

    public static string When(DateTimeOffset t) => t.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"1 more" / "12 more" after a list cut at <paramref name="shown"/>.</summary>
    public static string? More(int total, int shown, string where) => total > shown ? $"{total - shown:N0} more are listed in {where}." : null;
}
