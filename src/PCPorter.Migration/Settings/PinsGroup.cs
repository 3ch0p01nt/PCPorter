using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using PCPorter.Collectors.Persistence;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <summary>Exports the Start pins of the account PCPorter runs as (live old PC only; spike 0.9: Export-StartLayout, no admin needed).</summary>
public interface IStartLayoutExporter
{
    /// <summary>The account whose pins <see cref="Export"/> writes (Export-StartLayout acts as the caller).</summary>
    string? AccountSid { get; }

    /// <summary>Writes the layout JSON into <paramref name="workFolder"/>; returns its path, or null when it could not.</summary>
    string? Export(string workFolder);
}

/// <summary>The real exporter: Windows PowerShell's Export-StartLayout, with a time limit. Never run by the tests.</summary>
public sealed class PowerShellStartLayoutExporter : IStartLayoutExporter
{
    public string? AccountSid => WindowsIdentity.GetCurrent().User?.Value;

    public string? Export(string workFolder)
    {
        Directory.CreateDirectory(workFolder);
        var file = Path.Combine(workFolder, "start-layout.json");
        var exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", $"Export-StartLayout -Path '{file.Replace("'", "''")}'" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return null;
        if (!p.WaitForExit(TimeSpan.FromSeconds(60))) { try { p.Kill(true); } catch (InvalidOperationException) { } return null; }
        return p.ExitCode == 0 && File.Exists(file) ? file : null;
    }
}

/// <summary>A pinned taskbar shortcut.</summary>
public sealed record TaskbarPin(string Name, string? Target);

/// <param name="StartPins">From Export-StartLayout (live only): the apps pinned to Start, in order.</param>
public sealed record PinsUser(string User, string? Sid, IReadOnlyList<SettingFile> Files, IReadOnlyList<TaskbarPin> Taskbar, IReadOnlyList<string>? StartPins);

/// <summary>Item "settings", key "pins": Start and taskbar pins (plan 7.5, best effort).</summary>
public sealed record PinsPayload(IReadOnlyList<PinsUser> Users, IReadOnlyList<string> Notes);

/// <summary>
/// Start and taskbar pins (plan 7.5, spike 0.9). Live old PC: the signed-in user's Start layout from Export-StartLayout
/// (through <see cref="SettingsTools.StartLayout"/>, into the private work folder), applied once on the new PC where
/// Windows allows it. Always: start2.bin is kept (never copied back: undocumented, build-bound) and the taskbar's
/// pinned shortcuts are listed with their targets.
/// </summary>
public sealed class PinsGroup : ISettingsGroup
{
    public const string GroupId = "pins";
    public const string StartBin = @"AppData\Local\Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState\start2.bin";
    public const string TaskbarFolder = @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar";

    public string Id => GroupId;
    public string Label => "Start and taskbar pins";

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public PinsPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var users = new List<PinsUser>();
        foreach (var user in context.Users)
        {
            ct.ThrowIfCancellationRequested();
            if (user.OriginalPath is not { } home) continue;
            var files = new List<SettingFile>();
            IReadOnlyList<string>? startPins = null;
            if (context.OldPc.IsLive && context.Tools.StartLayout is { } startLayout && string.Equals(startLayout.AccountSid, user.Sid, StringComparison.OrdinalIgnoreCase))
                (files, startPins) = Exported(context, startLayout, user, own);
            else
                own.Add($"Start pins of {user.UserName} are listed for the checklist only: they can be carried over automatically only from the running old PC, signed in as {user.UserName}.");
            var bin = home + "\\" + StartBin;
            if (SettingsRead.Keep(context, GroupId, user.UserName, "Start pins (start2.bin, kept only)", context.OldPc.MapForUser(bin, user), bin,
                    "start2.bin", 4L << 20, _ => true, own) is { } kept)
                files.Add(kept);
            users.Add(new PinsUser(user.UserName, user.Sid, files, Taskbar(context, user, home), startPins));
        }
        foreach (var n in own) notes.Add(n);
        return new PinsPayload(users, own);
    }

    /// <summary>Export-StartLayout into a private work subfolder, the JSON checked and copied into the backup, the work copy removed.</summary>
    static (List<SettingFile>, IReadOnlyList<string>?) Exported(SettingsContext context, IStartLayoutExporter startLayout, UserProfile user, List<string> notes)
    {
        var work = Path.Combine(context.WorkFolder, "start-layout-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (startLayout.Export(work) is not { } file || !File.Exists(file))
            {
                notes.Add($"The Start pins of {user.UserName} could not be exported; they are listed for the checklist instead.");
                return ([], null);
            }
            var bytes = File.ReadAllBytes(file);
            var pins = Pins(bytes);
            if (pins is null)
            {
                notes.Add($"The exported Start layout of {user.UserName} was not a Start layout; it was not kept.");
                return ([], null);
            }
            var stored = Path.Combine(SettingsItem.ItemId, GroupId, Backup.NameMap.Safe(user.UserName).Name, "start-layout.json");
            var target = Path.Combine(context.BackupFolder, stored);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
            return ([new SettingFile("Start pins (Export-StartLayout)", "Export-StartLayout", stored, bytes.Length,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)))], pins);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notes.Add($"A temporary Start layout could not be removed from {work}: {e.Message}"); }
        }
    }

    /// <summary>The pinned apps of an Export-StartLayout file ({"pinnedList":[{"desktopAppLink":...}|{"packagedAppId":...}]}); null when it is not one.</summary>
    public static IReadOnlyList<string>? Pins(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("pinnedList", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;
            var pins = new List<string>();
            foreach (var pin in list.EnumerateArray().Take(500))
                if (pin.ValueKind == JsonValueKind.Object)
                    foreach (var p in pin.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v) { pins.Add(v); break; }
            return pins;
        }
        catch (JsonException) { return null; }
    }

    static List<TaskbarPin> Taskbar(SettingsContext context, UserProfile user, string home)
    {
        var list = new List<TaskbarPin>();
        if (context.OldPc.MapForUser(home + "\\" + TaskbarFolder, user) is not { } folder) return list;
        foreach (var lnk in SourceFiles.Files(folder, "*.lnk").Order(StringComparer.OrdinalIgnoreCase).Take(200))
            list.Add(new TaskbarPin(Path.GetFileNameWithoutExtension(lnk), FilePersistence.ReadShortcut(lnk).Target));
        return list;
    }
}
