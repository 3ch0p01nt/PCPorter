using System.Security.Cryptography;
using System.Text;
using PCPorter.Migration.Items;
using static PCPorter.Migration.Reports.MovePage;

namespace PCPorter.Migration.Reports;

/// <summary>One tick-box step of a checklist page.</summary>
/// <param name="Id">Stable, so the page remembers its tick box (section/what).</param>
/// <param name="Link">A Windows settings page (ms-settings:, made a link) or anything else (shown as text).</param>
/// <param name="Known">PCPorter already knows it is done (ticked and labelled Done), or null: the owner ticks it.</param>
public sealed record CheckStep(string Id, string Title, string Detail, string? Link = null, bool? Known = null);

public sealed record CheckSection(string Id, string Title, IReadOnlyList<CheckStep> Steps, string? Intro = null);

/// <summary>
/// CHECKLIST.html (plan 10, task 5.3) and the other tick-box pages (BEFORE-YOU-WIPE.html): static, works without
/// script and on paper; Windows settings pages are deep links (ms-settings:); one small inline script, allowed by its
/// hash only, remembers the tick boxes in this browser (nothing leaves the PC). Every value is redacted and encoded.
/// </summary>
public static class ChecklistPage
{
    public const string FileName = MoveFiles.Checklist;

    /// <summary>Remembers the tick boxes per page (its data-page key) in this browser's local storage; the page works without it.</summary>
    public const string Script =
        "(function(){var m=document.querySelector('main[data-page]');if(!m)return;var k='pcporter-checklist:'+m.getAttribute('data-page');var s={};" +
        "try{s=JSON.parse(localStorage.getItem(k)||'{}')||{}}catch(e){s={}}" +
        "var b=document.querySelectorAll('input[data-step]');for(var i=0;i<b.length;i++){(function(x){var id=x.getAttribute('data-step');" +
        "if(s[id]===true)x.checked=true;x.addEventListener('change',function(){s[id]=x.checked;try{localStorage.setItem(k,JSON.stringify(s))}catch(e){}})})(b[i])}})();";

    const string ExtraCss = ".step{padding:10px 0;border-bottom:1px solid var(--line)}.step p{margin:2px 0 0 28px}.step label{display:flex;gap:10px;align-items:flex-start}.step input{margin-top:6px;width:18px;height:18px;flex:none}@media print{.step input{appearance:auto}}";

    static readonly (string Id, string Title)[] SectionTitles =
        [("accounts", "Accounts and sign-in"), ("browsers", "Browsers"), ("wifi", "Wi-Fi"), ("security", "Security"), ("licences", "Licences"), ("devices", "Printers and devices"), ("apps", "Apps")];

    /// <summary>The backup's checklist (the checklist item's payload) as sections, in the plan's order.</summary>
    public static IReadOnlyList<CheckSection> Sections(ChecklistPayload checklist) =>
        SectionTitles.Select(t => new CheckSection(t.Id, t.Title, checklist.Entries.Where(e => e.Section == t.Id)
                .Select(e => new CheckStep(e.Id, e.Title, Detail(e.Title, e.Detail) + (e.LiveOnly ? " (From an old drive this cannot be done automatically.)" : ""), e.Link)).ToList()))
            .Concat(checklist.Entries.Where(e => !SectionTitles.Any(t => t.Id == e.Section)).GroupBy(e => e.Section)
                .Select(g => new CheckSection(g.Key, g.Key, g.Select(e => new CheckStep(e.Id, e.Title, Detail(e.Title, e.Detail), e.Link)).ToList())))
            .Where(s => s.Steps.Count > 0).ToList();

    /// <param name="pageKey">What the page's tick boxes are remembered under (the backup's id); only its hash is written.</param>
    public static string Render(string title, string heading, string line, IReadOnlyList<CheckSection> sections, string pageKey, string? footerNote = null,
        IReadOnlyList<(string Title, string Html)>? after = null)
    {
        int steps = sections.Sum(s => s.Steps.Count), known = sections.Sum(s => s.Steps.Count(x => x.Known == true));
        var toc = new List<(string, string)> { ("summary", "Summary") };
        toc.AddRange(sections.Select(s => (Anchor(s.Id), s.Title)));
        foreach (var (t, _) in after ?? []) toc.Add((Anchor(t), t));
        var h = new StringBuilder(32 * 1024);
        var facts = new List<string> { Count(steps, "step") };
        if (known > 0) facts.Add($"{known} already done");
        facts.Add("Tick each step when it is done; this browser remembers the ticks.");
        Open(h, title, "PCPorter", heading, line, steps == known ? Mark.Done : Mark.ToDo, facts, toc, Script, ExtraCss, Key(pageKey));
        foreach (var s in sections)
        {
            h.Append($"<section id=\"{Anchor(s.Id)}\"><h2>{E(s.Title)}</h2>");
            if (s.Intro is not null) h.Append($"<p>{E(s.Intro)}</p>");
            foreach (var step in s.Steps)
            {
                var id = Key(step.Id);
                h.Append($"<div class=\"step\"><label><input type=\"checkbox\" data-step=\"{id}\"{(step.Known == true ? " checked" : "")}> <span>");
                if (step.Known == true) h.Append($"<span class=\"chip good\">{Label(Mark.Done)}</span> ");
                h.Append($"<b>{E(step.Title)}</b></span></label><p>{E(step.Detail)}</p>");
                if (step.Link is { } link) h.Append($"<p>{SettingsLink(link, "Open the setting")}</p>");
                h.Append("</div>");
            }
            h.Append("</section>");
        }
        foreach (var (t, html) in after ?? []) h.Append($"<section id=\"{Anchor(t)}\"><h2>{E(t)}</h2>{html}</section>");
        Close(h, (footerNote is null ? "" : footerNote + " ") + "Made by PCPorter. Nothing was sent anywhere; this page needs no internet.", Script);
        return h.ToString();
    }

    /// <summary>CHECKLIST.html of a backup's checklist.</summary>
    public static string RenderChecklist(ChecklistPayload checklist, string pageKey) =>
        Render("PCPorter checklist", "Manual steps for the new PC",
            checklist.FromRunningPc ? "Things only you can do: sign-ins, licences, and what cannot move by itself."
                : "Things only you can do: sign-ins, licences, and what cannot move by itself. The backup was made from the old PC's drive, so a few more steps are here (marked).",
            Sections(checklist), pageKey);

    /// <summary>A short, stable token for a tick box or a page (letters and digits only).</summary>
    static string Key(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    static string Anchor(string s) => "s-" + Key(s);
}
