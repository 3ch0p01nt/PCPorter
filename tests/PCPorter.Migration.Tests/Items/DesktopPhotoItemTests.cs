using System.Buffers.Binary;
using System.IO.Compression;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.10: the desktop "photo" (screenshots + icon positions), running old PC only; the files are written.</summary>
public sealed class DesktopPhotoItemTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-photo");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    sealed class FakeCapturer(string sid) : IDesktopCapturer
    {
        public int Captures { get; private set; }
        public string? AccountSid => sid;

        public DesktopCapture Capture()
        {
            Captures++;
            var red = Enumerable.Range(0, 4 * 3).SelectMany(_ => new byte[] { 0, 0, 255, 0 }).ToArray();
            return new DesktopCapture([new ScreenImage(4, 3, red), new ScreenImage(2, 2, new byte[16])],
                [new DesktopIcon("Recycle Bin", 10, 10), new DesktopIcon("report.docx", 10, 110)]);
        }
    }

    sealed class NoVolume : IVolumeProbe { public VolumeFacts? Read(string path) => null; }
    sealed class NoSnapshots : ISnapshotProvider { public ISnapshot Create(string volumeRoot) => throw new InvalidOperationException("no snapshots"); }

    (BackupContext Context, BackupSource Source, FakeSystemSource OldPc) Live()
    {
        var profile = Directory.CreateDirectory(Path.Combine(_dir.FullName, "Users", "bob")).FullName;
        var bob = new UserProfile(OldPcDrive.BobSid, "bob", profile, null, profile);
        var oldPc = new FakeSystemSource(@"C:\", users: [bob], live: true);
        var source = BackupSource.Live([new SelectedFolder(profile, @"users\bob", RootKind.Profile)], new NoVolume(), new NoSnapshots(), oldPc);
        var rules = RuleSet.Default();
        Directory.CreateDirectory(BackupFolder);
        return (new BackupContext(oldPc, source, BackupFolder, rules, new ExcludeRules(rules), TimeProvider.System), source, oldPc);
    }

    [Fact]
    public void On_the_running_old_PC_the_screenshots_and_icon_positions_are_written()
    {
        var (context, source, oldPc) = Live();
        using (source)
        using (oldPc)
        {
            var item = new DesktopPhotoItem(new FakeCapturer(OldPcDrive.BobSid));
            using (var store = BackupStore.Open(BackupLayout.Db(BackupFolder)))
                item.Backup(context, store, item.Inventory(context, CancellationToken.None).Where(e => e.Selected).ToList(), CancellationToken.None);

            using var read = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
            var p = ItemJson.Read<DesktopPhotoPayload>(read.Payload(DesktopPhotoItem.ItemId, DesktopPhotoItem.PayloadKey)!);
            Assert.Equal(("bob", "6x3"), (p.User, p.Resolution));
            Assert.Equal([Path.Combine("desktop-photo", "bob", "screen-1.png"), Path.Combine("desktop-photo", "bob", "screen-2.png")], p.Screenshots);
            Assert.Equal(new DesktopIcon("report.docx", 10, 110), p.Icons[1]);
            var (w, h, rgb) = Decode(File.ReadAllBytes(Path.Combine(BackupFolder, p.Screenshots[0])));
            Assert.Equal((4, 3), (w, h));
            Assert.Equal([0, 255, 0, 0], rgb[..4]);                                  // filter byte, then the first pixel: red
        }
    }

    [Fact]
    public void From_an_old_drive_or_another_account_there_is_no_photo()
    {
        var (context, source, oldPc) = Live();
        using (source)
        using (oldPc)
        {
            var capturer = new FakeCapturer("S-1-5-21-9-9-9-1001");                  // PCPorter runs as another account
            var item = new DesktopPhotoItem(capturer);
            var entry = item.Inventory(context, CancellationToken.None).Single();
            Assert.False(entry.Selected);
            using var store = BackupStore.Open(BackupLayout.Db(BackupFolder));
            var result = item.Backup(context, store, [entry], CancellationToken.None);
            Assert.Equal(0, capturer.Captures);
            Assert.Null(store.Payload(DesktopPhotoItem.ItemId, DesktopPhotoItem.PayloadKey));
            Assert.Contains("running old PC", result.Notes.Single(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(BackupFolder, DesktopPhotoItem.ItemId)));
        }

        using var drive = OldPcDrive.Create();
        using var old = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var rules = RuleSet.Default();
        var offline = new BackupContext(old.OldPc, old, BackupFolder, rules, new ExcludeRules(rules), TimeProvider.System);
        var bobsCapturer = new FakeCapturer(OldPcDrive.BobSid);
        Assert.False(new DesktopPhotoItem(bobsCapturer).Inventory(offline, CancellationToken.None).Single().Selected);    // a drive has no screen
    }

    /// <summary>Reads back what <see cref="Png.Encode"/> wrote: checks the signature and every chunk's CRC, returns IHDR's size and the raw scanlines.</summary>
    static (int W, int H, byte[] Raw) Decode(byte[] png)
    {
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        int w = 0, h = 0, at = 8;
        using var idat = new MemoryStream();
        while (at < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var type = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            var body = png.AsSpan(at + 8, len);
            var crc = new System.IO.Hashing.Crc32();
            crc.Append(png.AsSpan(at + 4, 4 + len));
            Assert.Equal(crc.GetCurrentHashAsUInt32(), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + len)));
            if (type == "IHDR") (w, h) = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]));
            if (type == "IDAT") idat.Write(body);
            at += 12 + len;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        Assert.Equal(h * (1 + w * 3), raw.Length);
        return (w, h, raw.ToArray());
    }
}
