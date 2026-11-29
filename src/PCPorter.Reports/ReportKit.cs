using System.Net;
using System.Security.Cryptography;
using System.Text;
using PCPorter.Core.Case;
using PCPorter.Core.Security;

namespace PCPorter.Reports;

/// <summary>
/// The shared kit of PCPorter's static pages (HealthReport.html, Backup.html, Migration.html, CHECKLIST.html): one
/// self-contained file, no network, a strict Content-Security-Policy, the same look in light and dark and on paper, and
/// every value redacted and HTML-encoded on the way out. A page may carry one small inline script, allowed by its hash
/// only (the page works the same without it).
/// </summary>
public static class ReportKit
{
    /// <summary>Redact, then HTML-encode. Everything that came from a PC goes through here.</summary>
    public static string E(string? s) => s is null ? "" : WebUtility.HtmlEncode(Redactor.Redact(s));

    /// <summary>The CSP source for one inline script: <c>'sha256-...'</c> of its exact text.</summary>
    public static string ScriptHash(string script) => "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script))) + "'";

    /// <summary>
    /// The page head up to and including &lt;body&gt;: the strict policy (no network; a script only when given, by its
    /// hash), the title and the kit's styles plus <paramref name="extraCss"/>.
    /// </summary>
    public static void Head(StringBuilder h, string title, string? extraCss = null, string? script = null)
    {
        var scripts = script is null ? "" : "; script-src " + ScriptHash(script);
        h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        h.Append($"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:{scripts}\">");
        h.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta name=\"referrer\" content=\"no-referrer\">");
        h.Append($"<title>{E(title)}</title><style>{Css}{extraCss}</style></head><body>");
    }

    /// <summary>
    /// Writes a page (UTF-8 without a BOM) into <paramref name="folder"/>, replacing an older copy. Refused when the folder
    /// is cloud-synced or on the network (<see cref="CaseLocation"/>): reports and checklists name the owner's files.
    /// </summary>
    /// <exception cref="IOException">The folder is not a place for PCPorter's pages.</exception>
    public static string Write(string folder, string fileName, string text)
    {
        if (CaseLocation.Check(folder) is { IsAllowed: false } where)
            throw new IOException($"{fileName} was not written: {where.Reason}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        var temp = path + ".partial";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return path;
    }

    public const string Css = """
        :root{--bg:#fff;--fg:#1b1b1b;--muted:#5c5c5c;--line:#d6d6d6;--card:#f7f7f7;--good:#0f7b0f;--note:#005fb8;--look:#9d5d00;--bad:#c42b1c;color-scheme:light dark}
        @media (prefers-color-scheme:dark){:root{--bg:#1c1c1c;--fg:#f3f3f3;--muted:#b5b5b5;--line:#3d3d3d;--card:#262626;--good:#6ccb5f;--note:#60cdff;--look:#fce100;--bad:#ff99a4}}
        *{box-sizing:border-box}body{margin:0;font:16px/1.55 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;background:var(--bg);color:var(--fg);display:grid;grid-template-columns:220px minmax(0,900px);gap:32px;padding:32px}
        .skip{position:absolute;left:-999px}.skip:focus{left:8px;top:8px;background:var(--bg);padding:8px}
        .toc{position:sticky;top:32px;align-self:start;font-size:14px}.toc ol{padding-left:18px}.toc a{color:var(--fg)}
        h1{font-size:32px;margin:0 0 4px}h2{font-size:22px;margin:40px 0 12px;border-bottom:1px solid var(--line);padding-bottom:6px}h3{font-size:17px;margin:24px 0 8px}
        .verdict{display:flex;gap:20px;padding:24px;border-radius:12px;background:var(--card);border-left:8px solid currentColor}
        .verdict>div:last-child{color:var(--fg)}.verdict .icon{font-size:30px;font-weight:700;width:52px;height:52px;border-radius:50%;border:3px solid currentColor;display:grid;place-items:center;flex:none}
        .eyebrow{margin:0;color:var(--muted);font-size:14px}.facts{display:flex;flex-wrap:wrap;gap:8px 24px;padding:0;list-style:none;margin:12px 0 0}
        .good{color:var(--good)}.note{color:var(--note)}.look{color:var(--look)}.bad{color:var(--bad)}
        .row{display:flex;gap:12px;align-items:flex-start;padding:10px 0;border-bottom:1px solid var(--line)}.row>div{color:var(--fg);flex:1}.row p{margin:2px 0}
        .chip{flex:none;font-size:12px;font-weight:600;border:1.5px solid currentColor;border-radius:99px;padding:1px 10px;margin-top:3px;white-space:nowrap}
        details summary{cursor:pointer;color:var(--note)}details p{color:var(--muted)}.group{margin:8px 0}.group summary{color:var(--fg)}
        .todo{padding-left:22px}.todo li{margin-bottom:14px}.todo p{margin:2px 0}.ok{color:var(--good)}.muted{color:var(--muted)}.partial{color:var(--look)}
        table{border-collapse:collapse;width:100%;font-size:14px}th,td{text-align:left;padding:6px 8px;border-bottom:1px solid var(--line);vertical-align:top}code{font-size:13px;word-break:break-all}.url{word-break:break-all}
        footer{grid-column:2;color:var(--muted);font-size:14px;margin:40px 0;border-top:1px solid var(--line);padding-top:12px}
        @media (max-width:900px){body{grid-template-columns:1fr;padding:16px}.toc{position:static}footer{grid-column:1}}
        @media print{body{display:block;background:#fff;color:#000;padding:0}.toc,.skip{display:none}section{break-before:page}.verdict{background:#fff}details::details-content{content-visibility:visible;display:block}details summary{display:none}}
        """;
}
