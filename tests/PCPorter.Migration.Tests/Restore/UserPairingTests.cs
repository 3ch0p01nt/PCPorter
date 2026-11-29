using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>Task 3.4: who gets which old user's files, and into which real folders (plan 7.1 pairing rules, OneDrive on the new PC).</summary>
public sealed class UserPairingTests
{
    const string Me = "S-1-5-21-1-2-3-1001", Kid = "S-1-5-21-1-2-3-1002", Entra = "S-1-12-1-111-222-333-444";
    const string OldBob = "S-1-5-21-9-9-9-1001", OldAnn = "S-1-5-21-9-9-9-1002", OldTom = "S-1-5-21-9-9-9-1003";

    static readonly IReadOnlyList<NewPcAccount> Accounts =
    [
        new(Me, "dennis", @"C:\Users\dennis"),
        new(Kid, "ann", @"C:\Users\ann"),
    ];

    static IRegKey Software() => RegSpec.Root().Key(@"Microsoft\Windows NT\CurrentVersion\ProfileList", p => p
        .Key("S-1-5-18", k => k.Exp("ProfileImagePath", @"%systemroot%\system32\config\systemprofile"))
        .Key("S-1-5-19", k => k.Exp("ProfileImagePath", @"%systemroot%\ServiceProfiles\LocalService"))
        .Key(Me, k => k.Exp("ProfileImagePath", @"%SystemDrive%\Users\dennis"))
        .Key(Kid, k => k.Str("ProfileImagePath", @"C:\Users\ann"))
        .Key(Entra, k => k.Str("ProfileImagePath", @"D:\Users\work.user"))
        .Key(Me + ".bak", k => k.Str("ProfileImagePath", @"C:\Users\dennis.OLD"))
        .Key("S-1-5-21-1-2-3-1005", k => k.Str("Flags", "0"))
        .Key("S-1-5-21-1-2-3-1006", k => k.Str("ProfileImagePath", @"\\server\profiles\x"))).ToFake();

    [Fact]
    public void Only_people_who_signed_in_once_are_candidates()
    {
        var accounts = UserPairing.Accounts(Software(), "C:");
        Assert.Equal([("ann", Kid, @"C:\Users\ann"), ("dennis", Me, @"C:\Users\dennis"), ("work.user", Entra, @"D:\Users\work.user")],
            accounts.Select(a => (a.Name, a.Sid, a.ProfilePath)));
        Assert.Empty(UserPairing.Accounts(null));
    }

    static FakeBackupReader Backup() => new FakeBackupReader()
        .AddUser(OldBob, "bob").AddUser(OldAnn, "ann").AddUser(OldTom, "tom").AddUser("S-1-5-21-9-9-9-1004", "guest", selected: false)
        .AddPayload(MigrationIds.Files, FilesItem.PayloadKey, ItemJson.Write(new FilesPayload(
            [
                new FilesRoot(@"C:\Users\bob", @"files\users\bob", RootKind.Profile, 3, 0, 0, 0, 0, 0),
                new FilesRoot(@"C:\Users\ann", @"files\users\ann", RootKind.Profile, 1, 0, 0, 0, 0, 0),
                new FilesRoot(@"C:\Users\tom", @"files\users\tom", RootKind.Profile, 1, 0, 0, 0, 0, 0),
            ], [], [])))
        .AddFile(@"users\bob\Documents\taxes.pdf", new byte[3000])
        .AddFile(@"users\bob\Pictures\cat.jpg", new byte[2000])
        .AddFile(@"users\bob\notes.txt", new byte[10])
        .AddFile(@"users\ann\Documents\homework.docx", new byte[500])
        .AddFile(@"users\tom\Desktop\game.txt", new byte[100]);

    [Fact]
    public void By_default_the_main_old_user_goes_to_the_signed_in_account_a_namesake_to_finish_my_move_and_the_rest_to_a_folder()
    {
        var pairs = UserPairing.Default(Backup(), Accounts, new FakeTargetSystem(Me));
        Assert.Equal(["bob", "ann", "tom"], pairs.Select(p => p.Old.Name));            // the unticked old user is not offered
        var bob = pairs[0];
        Assert.Equal((PairMode.Pair, Me), (bob.Mode, bob.Account!.Sid));
        Assert.Equal(@"C:\Users\dennis\Documents\taxes.pdf", bob.TargetFor(@"users\bob\Documents\taxes.pdf"));
        Assert.Equal(@"C:\Users\dennis\notes.txt", bob.TargetFor(@"users\bob\notes.txt"));
        Assert.Null(bob.TargetFor(@"users\bobby\x.txt"));

        var ann = pairs[1];
        Assert.Equal((PairMode.FinishMyMove, Kid), (ann.Mode, ann.Account!.Sid));
        Assert.Null(ann.TargetFor(@"users\ann\Documents\homework.docx"));            // restored when she signs in
        Assert.Contains("Finish my move", ann.Why, StringComparison.Ordinal);

        var tom = pairs[2];
        Assert.Equal(PairMode.Folder, tom.Mode);
        Assert.Equal(@"C:\Users\dennis\From old PC\tom\Desktop\game.txt", tom.TargetFor(@"users\tom\Desktop\game.txt"));
    }

    [Fact]
    public void The_largest_old_profile_is_the_main_user()
    {
        var reader = Backup().AddFile(@"users\tom\Videos\film.mp4", new byte[100_000]);
        var pairs = UserPairing.Default(reader, Accounts, new FakeTargetSystem(Me));
        Assert.Equal(PairMode.Pair, pairs.Single(p => p.Old.Name == "tom").Mode);
        Assert.Equal(PairMode.Folder, pairs.Single(p => p.Old.Name == "bob").Mode);
    }

    [Fact]
    public void Pairing_rules_hold_when_the_owner_changes_a_pair()
    {
        var reader = Backup();
        var target = new FakeTargetSystem(Me);
        var pairs = UserPairing.Default(reader, Accounts, target);
        Assert.Throws<ArgumentException>(() => UserPairing.Change(pairs, OldTom, PairMode.Pair, Kid, reader, Accounts, target));          // only the signed-in account now
        Assert.Throws<ArgumentException>(() => UserPairing.Change(pairs, OldTom, PairMode.FinishMyMove, Me, reader, Accounts, target));
        Assert.Throws<ArgumentException>(() => UserPairing.Change(pairs, OldTom, PairMode.FinishMyMove, "S-1-5-21-1-2-3-1009", reader, Accounts, target)); // never signed in
        Assert.Throws<ArgumentException>(() => UserPairing.Change(pairs, OldTom, PairMode.Skip, Me, reader, Accounts, target));
        Assert.Throws<ArgumentException>(() => UserPairing.Change(pairs, "S-1-5-21-0", PairMode.Skip, null, reader, Accounts, target));

        var skipped = UserPairing.Change(pairs, OldTom, PairMode.Skip, null, reader, Accounts, target);
        Assert.Equal(PairMode.Skip, skipped[2].Mode);
        Assert.Null(skipped[2].TargetFor(@"users\tom\Desktop\game.txt"));
        var toKid = UserPairing.Change(skipped, OldTom, PairMode.FinishMyMove, Kid, reader, Accounts, target);
        Assert.Equal((PairMode.FinishMyMove, Kid), (toKid[2].Mode, toKid[2].Account!.Sid));
        Assert.Equal(pairs[0], toKid[0]);
    }

    const string Shell = UserPairing.ShellFolders;

    [Fact]
    public void The_real_folders_come_from_the_paired_users_own_User_Shell_Folders()
    {
        var target = new FakeTargetSystem(Me)
            .PlantValue(RegistryRoot.User, Shell, "Personal", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"%USERPROFILE%\Docs")))
            .PlantValue(RegistryRoot.User, Shell, "My Pictures", TargetValue.String(@"D:\Photos"))
            .PlantValue(RegistryRoot.User, Shell, "Desktop", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"\\nas\home\dennis\Desktop")))
            .PlantValue(RegistryRoot.User, Shell, "My Music", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"%NOSUCHVAR%\Music")))
            .PlantValue(RegistryRoot.User, "Environment", "PROJECTS", TargetValue.String(@"E:\Work"))
            .PlantValue(RegistryRoot.User, Shell, "My Video", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"%PROJECTS%\Videos")));
        var bob = UserPairing.Default(Backup(), Accounts, target)[0];
        var folders = bob.Folders.ToDictionary(f => f.OldName);
        Assert.Equal(@"C:\Users\dennis\Docs", folders["Documents"].Path);              // the paired user's profile, not PCPorter's
        Assert.Equal(@"D:\Photos", folders["Pictures"].Path);
        Assert.Equal(@"E:\Work\Videos", folders["Videos"].Path);                       // the user's own environment
        Assert.Equal(@"C:\Users\dennis\Desktop", folders["Desktop"].Path);             // a network folder: the local default
        Assert.Contains(@"\\nas\home", folders["Desktop"].Note, StringComparison.Ordinal);
        Assert.Equal(@"C:\Users\dennis\Music", folders["Music"].Path);
        Assert.NotNull(folders["Music"].Note);
        Assert.Equal(@"C:\Users\dennis\Downloads", folders["Downloads"].Path);          // not set: the default
        Assert.Equal(@"D:\Photos\cat.jpg", bob.TargetFor(@"users\bob\Pictures\cat.jpg"));
        Assert.Equal(3000, folders["Documents"].Bytes);
        Assert.All(bob.Folders, f => Assert.False(f.InOneDrive));
        Assert.Empty(target.Writes);
    }

    sealed class Cloud(long? free) : ICloudSpace
    {
        public int Asked;
        public long? FreeBytes(NewPcAccount account) { Asked++; return free; }
    }

    static FakeTargetSystem OneDriveBackup() => new FakeTargetSystem(Me)
        .PlantValue(RegistryRoot.User, "Environment", "OneDrive", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"%USERPROFILE%\OneDrive")))
        .PlantValue(RegistryRoot.User, Shell, "Personal", TargetValue.String(@"C:\Users\dennis\OneDrive\Documents"))
        .PlantValue(RegistryRoot.User, Shell, "My Pictures", TargetValue.String(@"C:\Users\dennis\OneDrive - Contoso\Pictures"));

    [Fact]
    public void A_OneDrive_folder_that_would_not_fit_is_restored_to_a_local_folder_by_default()
    {
        var cloud = new Cloud(2500);
        var bob = UserPairing.Default(Backup(), Accounts, OneDriveBackup(), cloud)[0];
        var docs = bob.Folders.Single(f => f.OldName == "Documents");
        Assert.True(docs.InOneDrive);
        Assert.Equal((3000L, 2500L, OneDriveChoice.LocalFolder), (docs.Bytes, docs.CloudFree!.Value, docs.Choice!.Value));
        Assert.Equal(@"C:\Users\dennis\From old PC\Documents", docs.Effective);
        Assert.Equal(@"C:\Users\dennis\From old PC\Documents\taxes.pdf", bob.TargetFor(@"users\bob\Documents\taxes.pdf"));
        Assert.Contains("pause OneDrive first", docs.Warning, StringComparison.Ordinal);

        var pictures = bob.Folders.Single(f => f.OldName == "Pictures");             // a OneDrive folder found by its place in the profile
        Assert.True(pictures.InOneDrive);
        Assert.Equal(OneDriveChoice.Upload, pictures.Choice);                           // 2000 bytes fit into 2500
        Assert.Equal(@"C:\Users\dennis\OneDrive - Contoso\Pictures\cat.jpg", bob.TargetFor(@"users\bob\Pictures\cat.jpg"));
        Assert.Equal(1, cloud.Asked);
        Assert.Null(bob.Folders.Single(f => f.OldName == "Desktop").Warning);

        var chosen = UserPairing.Choose([bob], OldBob, "Documents", OneDriveChoice.Upload)[0];
        Assert.Equal(@"C:\Users\dennis\OneDrive\Documents\taxes.pdf", chosen.TargetFor(@"users\bob\Documents\taxes.pdf"));
    }

    [Fact]
    public void With_the_free_cloud_space_unknown_the_local_folder_is_the_default()
    {
        var bob = UserPairing.Default(Backup(), Accounts, OneDriveBackup())[0];
        var docs = bob.Folders.Single(f => f.OldName == "Documents");
        Assert.Null(docs.CloudFree);
        Assert.Equal(OneDriveChoice.LocalFolder, docs.Choice);
        Assert.Contains("unknown", docs.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_profile_for_the_signed_in_account_nothing_is_paired()
    {
        var pairs = UserPairing.Default(Backup(), [Accounts[1]], new FakeTargetSystem(Me));
        Assert.Equal([PairMode.Skip, PairMode.FinishMyMove, PairMode.Skip], pairs.Select(p => p.Mode));
    }
}
