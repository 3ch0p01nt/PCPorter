using System.Text;
using PCPorter.Collectors.Apps;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.5c: Steam and Epic libraries kept for re-linking; appmanifest_*.acf round trip.</summary>
public sealed class GameLibrariesItemTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-games");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public GameLibrariesItemTests() => _drive.AddGameLibraries();

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    [Fact]
    public void The_libraries_and_manifests_survive_a_backup_byte_for_byte()
    {
        var before = _drive.Fingerprint();
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = BackupFolder, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = _drive.Root,
                Location = CaseLocation.Check(BackupFolder, scannedRoot: _drive.Root), Power = new PowerStatus(false, null, null),
            }, [new GameLibrariesItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick });
        var outcome = result.Items.Single();
        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(before, _drive.Fingerprint());

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
        var p = ItemJson.Read<GameLibrariesPayload>(store.Payload(GameLibrariesItem.ItemId, GameLibrariesItem.PayloadKey)!);

        Assert.Equal(@"C:\Program Files (x86)\Steam", p.SteamRoot);
        Assert.Equal(File.ReadAllBytes(_drive.At(@"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf")), p.LibraryFolders!.Bytes);
        Assert.Equal([(@"C:\Program Files (x86)\Steam", true), (@"D:\SteamLibrary", false), (@"C:\Games\SteamLibrary", true)], p.Steam.Select(l => (l.Path, l.Read)));

        // The round trip: the manifest that comes back is the very file the old PC had.
        var tf2 = p.Steam[0].Games.Single();
        Assert.Equal(("440", "Team Fortress 2\u2122", "Team Fortress 2", "appmanifest_440.acf"), (tf2.AppId, tf2.Name, tf2.InstallDir, tf2.Manifest.Name));
        Assert.Equal(File.ReadAllBytes(_drive.At(@"C:\Program Files (x86)\Steam\steamapps\appmanifest_440.acf")), tf2.Manifest.Bytes);
        Assert.Equal(OldPcDrive.Tf2Manifest, Encoding.UTF8.GetString(tf2.Manifest.Bytes));
        Assert.Equal("Hades", p.Steam[2].Games.Single().Name);
        Assert.Contains(p.Notes, n => n.StartsWith("appmanifest_9.acf is not a Steam game manifest", StringComparison.Ordinal));

        var epic = p.Epic.Single();
        Assert.Equal(("Sugar", "Rocket League", @"C:\Program Files\Epic Games\rocketleague"), (epic.AppName, epic.DisplayName, epic.InstallLocation));
        Assert.Equal(File.ReadAllBytes(_drive.At(@"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\0A1B2C3D.item")), epic.Manifest.Bytes);
        Assert.Contains(p.Notes, n => n.StartsWith("broken.item", StringComparison.Ordinal));
        Assert.NotNull(p.EpicLauncherInstalled);

        // A libraryfolders.vdf for the new PC reads back (with Steam's own parser rules) as the same libraries and games.
        var vdf = Vdf.Parse(GameLibrariesItem.LibraryFoldersVdf(p.Steam)).Child("libraryfolders")!;
        Assert.Equal(p.Steam.Select(l => l.Path), vdf.Children.Values.Select(c => c["path"]));
        Assert.Equal(["440"], vdf.Child("0")!.Child("apps")!.Values.Keys);
        Assert.Equal(["1145360"], vdf.Child("2")!.Child("apps")!.Values.Keys);
    }

    [Fact]
    public void A_PC_without_launchers_has_no_libraries()
    {
        using var empty = OldPcDrive.Create();
        using var source = BackupSource.OldDrive(empty.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        using (source.Confine())
        {
            var p = GameLibrariesItem.Read(source.OldPc!);
            Assert.Null(p.SteamRoot);
            Assert.Empty(p.Epic);
        }
    }
}
