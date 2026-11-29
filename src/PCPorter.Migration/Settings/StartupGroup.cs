using System.Text;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Persistence;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Security;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <summary>A program that started with Windows on the old PC (Run keys, Startup folders).</summary>
/// <param name="User">The user it started for; null: for everyone.</param>
/// <param name="Command">As the old PC stored it, with passwords masked.</param>
/// <param name="Program">The program it starts, as the old PC knew it.</param>
/// <param name="Unsigned">Not validly signed (or not checked): disabled on the new PC until the owner reviews it.</param>
/// <param name="Flagged">Why the Health report flagged it on the old PC; such entries are not carried over.</param>
public sealed record StartupEntry(string? User, string Location, string Name, string Command, string? Program, string? Signer,
    SignatureStatus Signature, bool Unsigned, bool Disabled, string? Flagged);

/// <summary>A scheduled task that is not part of Windows.</summary>
/// <param name="Path">\Folder\Name in Task Scheduler.</param>
/// <param name="Definition">The task file (XML) to recreate it; null when it held a password-like value or could not be read.</param>
public sealed record ScheduledTaskEntry(string Path, string Command, string? Program, string? Signer, SignatureStatus Signature, bool Unsigned,
    bool Disabled, bool Hidden, string? Definition, string? Flagged);

/// <summary>Item "settings", key "startup".</summary>
public sealed record StartupPayload(IReadOnlyList<StartupEntry> Apps, IReadOnlyList<ScheduledTaskEntry> Tasks, IReadOnlyList<string> Notes);

/// <summary>
/// Startup apps and non-Microsoft scheduled tasks (plan 7.4, section 6), read with the Health report's own readers
/// and scored by its rules: each with its program's signer; unsigned ones are marked (disabled until reviewed) and
/// the ones the Health report flags are not carried over. Commands are stored with passwords masked; a task file
/// that holds a password-like value is not kept. The restore only brings back entries of apps it installed.
/// </summary>
public sealed partial class StartupGroup : ISettingsGroup
{
    public const string GroupId = "startup";
    const long MaxTaskFileBytes = 1 << 20;

    [GeneratedRegex(@"\\(Run|RunOnce|RunServices|RunServicesOnce|Policies\\Explorer\\Run)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunKey();

    public string Id => GroupId;
    public string Label => "Startup apps and scheduled tasks";

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public StartupPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var warnings = new List<string>();
        var source = context.OldPc;
        var sids = context.Users.Select(u => u.Sid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<PersistenceEntry>();
        entries.AddRange(RegistryPersistence.Read(source, warnings, ct).Where(e => e.Kind == EntryKind.Autostart && RunKey().IsMatch(e.Location)));
        entries.AddRange(FilePersistence.Read(source, null, warnings, ct).Where(e => e.Location.StartsWith("Startup folder", StringComparison.Ordinal)));
        entries.AddRange(TaskPersistence.Read(source, warnings, ct).Where(e => e.Kind == EntryKind.Task && !IsMicrosoftTask(e.Location)));

        var cache = new Dictionary<string, SignatureInfo>(StringComparer.OrdinalIgnoreCase);
        var apps = new List<StartupEntry>();
        var tasks = new List<ScheduledTaskEntry>();
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e.User is { } u && !sids.Contains(u.Sid)) continue;
            var item = PersistenceCollector.Evaluate(e, source, context.Signatures, cache, warnings);
            bool unsigned = item.SignatureStatus != SignatureStatus.Valid;
            string? flagged = item.Severity >= Severity.Medium ? item.Reason : null;
            var command = Redactor.Redact(e.Command);
            if (e.Kind == EntryKind.Task)
            {
                var path = e.Location["Task Scheduler".Length..] + "\\" + e.Name;
                tasks.Add(new ScheduledTaskEntry(path, command, item.PayloadPath, item.Signer, item.SignatureStatus, unsigned, item.Disabled,
                    e.TaskHidden, Definition(source, path, warnings), flagged));
            }
            else
                apps.Add(new StartupEntry(e.User?.UserName, e.Location, e.Name, command, item.PayloadPath, item.Signer, item.SignatureStatus,
                    unsigned, item.Disabled, flagged));
        }
        var own = warnings.Select(Redactor.Redact).ToList();
        if (apps.Count(a => a.Unsigned) + tasks.Count(t => t.Unsigned) is > 0 and var n)
            own.Add($"{n} startup app(s) or task(s) are not signed (or could not be checked): they stay turned off on the new PC until you review them.");
        foreach (var note in own) notes.Add(note);
        return new StartupPayload(
            apps.OrderBy(a => a.User ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Location, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            tasks.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList(), own);
    }

    /// <summary>Windows' own tasks live under \Microsoft\ in Task Scheduler.</summary>
    public static bool IsMicrosoftTask(string location) =>
        location.Equals(@"Task Scheduler\Microsoft", StringComparison.OrdinalIgnoreCase) || location.StartsWith(@"Task Scheduler\Microsoft\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The task file's XML, unless it holds a password-like value (then the task is recreated by hand).</summary>
    static string? Definition(ISystemSource source, string taskPath, List<string> warnings)
    {
        if (source.MapPath(@"%SystemRoot%\System32\Tasks" + taskPath) is not { } file || !SourcePresence.IsFile(file)) return null;
        string xml;
        try
        {
            using var reader = new StreamReader(new MemoryStream(SourceFiles.ReadAllBytes(file, MaxTaskFileBytes)), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            xml = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"The task {taskPath} could not be read: {e.Message}");
            return null;
        }
        if (Redactor.Redact(xml) == xml) return xml;
        warnings.Add($"The task {taskPath} holds a password-like value; it is listed but not kept, so it is set up again by hand.");
        return null;
    }
}
