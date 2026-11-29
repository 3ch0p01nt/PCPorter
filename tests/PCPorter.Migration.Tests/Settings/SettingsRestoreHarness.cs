using System.Security.Cryptography;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// A backup with settings payloads for old user bob, restored by the settings item through the real run into a fake
/// or redirected new PC where dennis (signed in) is paired with bob; undone through the run's journal.
/// </summary>
public sealed class SettingsRestoreHarness : IDisposable
{
    public const string Me = "S-1-5-21-1-2-3-1001", Bob = "S-1-5-21-9-9-9-1001", Profile = @"C:\Users\dennis";
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-settings-restore");
    int _runs;

    public FakeBackupReader Backup { get; } = new FakeBackupReader().AddUser(Bob, "bob");
    public string Folder => _dir.FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    public SettingsRestoreHarness Payload(string group, string json)
    {
        Backup.AddPayload(SettingsItem.ItemId, group, json);
        return this;
    }

    /// <summary>A file a setting needs, kept in the backup at <paramref name="stored"/>.</summary>
    public SettingFile Keep(string role, string stored, byte[] bytes, string original = @"C:\Users\bob\old.bin")
    {
        Backup.AddStored(stored, bytes);
        return new SettingFile(role, original, stored, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public static SettingValue Text(string key, string name, string text, RegType type = RegType.String) => new(@"HKCU\" + key, name, type, Text: text);
    public static SettingValue Number(string key, string name, long n) => new(@"HKCU\" + key, name, RegType.DWord, Text: n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public RestoreContext Context(ITargetSystem target, IReadOnlyList<NewPcAccount>? accounts = null) =>
        new(Backup, target) { Pairs = UserPairing.Default(Backup, accounts ?? [new NewPcAccount(Me, "dennis", Profile)], target) };

    public sealed record Ran(RestoreRunResult Result, RestorePaths Paths, RestoreContext Context, SettingsItem Item)
    {
        public JournalAction Action(string key) => Result.Actions.Single(a => a.Key == key);
    }

    /// <summary>The settings item's ticked actions (or those <paramref name="pick"/> chooses) through the run.</summary>
    public Ran Run(ITargetSystem target, SettingsItem? item = null, Func<RestoreAction, bool>? pick = null, IReadOnlyList<NewPcAccount>? accounts = null)
    {
        item ??= new SettingsItem();
        var context = Context(target, accounts);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "run" + ++_runs));
        var selected = item.Preview(context, default).Where(pick ?? (a => a.Selected)).ToList();
        var result = new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [item], Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege(),
        }).Run();
        return new Ran(result, paths, context, item);
    }

    public UndoResult Undo(Ran ran, ITargetSystem target) =>
        RestoreRuns.Undo(ran.Paths, ran.Result.RunId, target, new UndoServices { Items = [ran.Item], Context = ran.Context with { Target = target } });

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    /// <summary>The value as the fake or redirected target has it, as text.</summary>
    public static string? TextOf(ITargetSystem t, string key, string name) => t.GetValue(RegistryRoot.User, key, name) is { } v ? RegValueDecoder.AsString((v.Type, v.Data)) : null;
}
