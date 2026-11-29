using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.Migration.Tests.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// The fixture drive backed up with every item (as Gate 4 does), and a restore of it into a fake new PC, for the move
/// pages' tests. Everything lives under one temporary folder.
/// </summary>
internal sealed class MoveFixture : IDisposable
{
    public const string Me = "S-1-5-21-1-2-3-1001";
    public static readonly IReadOnlyList<NewPcAccount> Accounts = [new(Me, "dennis", @"C:\Users\dennis")];

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-move-pages");
    public string Root => _dir.FullName;
    public string Backup => Path.Combine(_dir.FullName, "backup");
    public string ImportRoot => Path.Combine(_dir.FullName, "localappdata", "PCPorter", "import");
    public RestorePaths Paths => RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
    public string OldDriveRoot { get; private set; } = "";
    public BackupJobResult? Job { get; private set; }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Folders in the page text that differ per run, as stable names.</summary>
    public (string, string)[] Scrub => [(Backup, "<backup>"), (OldDriveRoot, "<olddrive>"), (Root, "<tmp>")];

    public BackupJobResult BackUp(bool settings = true, bool secrets = true, bool appData = true)
    {
        using var drive = OldPcDrive.Create();
        OldDriveRoot = drive.Root;
        drive.AddBackupEdgeCases();
        if (settings) drive.AddSettings();
        if (secrets) drive.AddSecrets();
        if (appData) drive.AddAppData();
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            Job = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = Backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(Backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, GateFourTests.BackupItems(), o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Full }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in Job.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
        return Job;
    }

    /// <summary>
    /// Restores the ticked actions of every item into <paramref name="target"/>, except those <paramref name="leaveOut"/>
    /// picks (they stay out of the run, so a check afterwards finds them missing).
    /// </summary>
    public (RestoreRunResult Run, GateFourTests.Tools Tools) Restore(FakeTargetSystem target, Func<RestoreAction, bool>? leaveOut = null)
    {
        GateFourTests.PlantNewPc(target, (key, name, value) => target.PlantValue(RegistryRoot.Machine, key, name, value));
        var tools = new GateFourTests.Tools(ImportRoot);
        using var reader = new FolderBackupReader(Backup);
        var items = tools.Items();
        var context = new RestoreContext(reader, target) { Pairs = UserPairing.Default(reader, Accounts, target) };
        var selected = items.SelectMany(i => i.Preview(context, default))
            .Where(a => a.Selected && !a.Locked && (a.Bytes ?? 0) < (1L << 30) && !(leaveOut?.Invoke(a) ?? false)).ToList();
        var run = new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = items, Selected = selected, Paths = Paths, WriterPrivilege = () => new GateFourTests.NoPrivilege(),
        }).Run();
        return (run, tools);
    }
}
