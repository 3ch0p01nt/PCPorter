using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: the files a restore reads besides backup.db. A file's sidecar comes from the backup; the journal and the
/// undo copies are PCPorter's own, but a crash, a full disk or a newer PCPorter can leave them damaged. Each read throws
/// only what its callers catch (the sidecar: JsonException or InvalidDataException, the file is then restored without
/// its metadata; the journal and the undo copies: InvalidDataException, reported for the run or the row), and a journal
/// that cannot be read never hides the other runs.
/// </summary>
public sealed class RestoreFilesHostileTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-hostile-restore");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    static readonly string GoodSidecar = Encoding.UTF8.GetString(Sidecars.ToJson(new FileMetadata("O:BAG:BAD:P(A;;FA;;;BA)",
        [new AltStream("Zone.Identifier", 26, "[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray()), new AltStream("big", 99_999_999, null)])));

    /// <summary>Read, or refused with what the restore catches; when read, no stream without a name (RestoreFileWriter looks them up by name).</summary>
    static void Sidecar(string json) => Bounded.Allows(() =>
    {
        var meta = Sidecars.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.All(meta.Streams, s => Assert.NotNull(s.Name));
    }, 4 * Bounded.MB + 4L * json.Length, typeof(JsonException), typeof(InvalidDataException));

    [Theory]
    [InlineData("\"data\": \"W1pvbmVUcmFuc2Zlcl0NClpvbmVJZD0zDQo=\"", "\"data\": \"not base64!\"")]
    [InlineData("\"data\": \"W1pvbmVUcmFuc2Zlcl0NClpvbmVJZD0zDQo=\"", "\"data\": 5")]
    [InlineData("\"name\": \"Zone.Identifier\"", "\"name\": null")]
    [InlineData("\"name\": \"Zone.Identifier\",", "")]
    [InlineData("\"size\": 26", "\"size\": 99999999999999999999999")]
    [InlineData("\"size\": 26", "\"size\": -1")]
    [InlineData("\"streams\": [", "\"streams\": [null, ")]
    [InlineData("\"sddl\": \"O:BAG:BAD:P(A;;FA;;;BA)\"", "\"sddl\": 7")]
    public void A_damaged_sidecar_is_refused_with_what_the_restore_catches(string field, string hostile)
    {
        Assert.Contains(field, GoodSidecar);
        Sidecar(GoodSidecar.Replace(field, hostile));
    }

    [Fact]
    public void A_bad_base64_stream_is_InvalidDataException_not_FormatException()
    {
        var json = GoodSidecar.Replace("W1pvbmVUcmFuc2Zlcl0NClpvbmVJZD0zDQo=", "%%%");
        Bounded.Refuses<InvalidDataException>(() => Sidecars.Read(new MemoryStream(Encoding.UTF8.GetBytes(json))), Bounded.MB);
        Bounded.Refuses<JsonException>(() => Sidecars.Read(new MemoryStream("{\"version\": 1, \"streams\": [null]}"u8.ToArray())), Bounded.MB);
        var back = Sidecars.Read(new MemoryStream(Encoding.UTF8.GetBytes(GoodSidecar)));
        Assert.Equal(26, back.Streams[0].Data!.Length);
        Assert.Null(back.Streams[1].Data);
    }

    [Fact]
    public void Garbage_truncated_deep_or_huge_sidecars_stay_bounded()
    {
        Bounded.Each(Bounded.Truncations(GoodSidecar).Select(Encoding.UTF8.GetBytes).Concat(Bounded.Garbage(seed: 5)),
            b => Sidecars.Read(new MemoryStream(b)), Bounded.MB, typeof(JsonException), typeof(InvalidDataException));
        Sidecar(new string('[', 100_000));
        // 50,000 tiny streams (1.3 MB): about 16 bytes allocated per byte read, so the 64 MB cap bounds a sidecar's cost.
        var many = "{\"version\": 1, \"streams\": [" + string.Join(",", Enumerable.Repeat("{\"name\": \"a\", \"size\": 1}", 50_000)) + "]}";
        Bounded.Allows(() => Sidecars.Read(new MemoryStream(Encoding.UTF8.GetBytes(many))), 20L * many.Length, typeof(InvalidDataException));
        // Over the cap: refused without reading it all (a seekable file by its length, a stream as it is read).
        const long Cap = 64L << 20;                                            // Sidecars.MaxReadBytes
        Bounded.Refuses<InvalidDataException>(() => Sidecars.Read(new HugeStream(Cap + 1, seekable: true)), Bounded.MB);
        Bounded.Refuses<InvalidDataException>(() => Sidecars.Read(new HugeStream(4 * Cap, seekable: false)), 3 * Cap);
    }

    [Fact]
    public void A_damaged_undo_copy_is_InvalidDataException_for_its_row()
    {
        var store = new UndoStore(Path.Combine(_dir.FullName, "undo"));
        var good = store.Save(new TargetValue(RegType.String, Encoding.Unicode.GetBytes("x\0")), secret: false);
        Assert.Equal(RegType.String, store.ReadValue(good).Type);
        foreach (var bad in new[] { "", "garbage", "null", "{}", "{\"Type\": 1}", "{\"Type\": 1, \"Data\": null}", "{\"Type\": 1, \"Data\": \"%%\"}", new string('[', 10_000) })
        {
            var name = store.Save(new MemoryStream(Encoding.UTF8.GetBytes(bad)), secret: false);
            Bounded.Refuses<InvalidDataException>(() => store.ReadValue(name), Bounded.MB);
        }
        Bounded.Refuses<InvalidDataException>(() => store.ReadValue(@"..\..\x.copy"), Bounded.MB);
    }

    string NewRun(out RestorePaths paths, string id = "20261129T101500Z_aaaaaa")
    {
        paths = RestorePaths.Under(_dir.FullName);
        using var j = RestoreJournal.Open(paths.RunFolder(id));
        j.SetMeta("backup", "oldpc");
        j.Plan([new RestoreAction("files", "users\\bob\\a.txt", "a.txt", "{}")]);
        var a = j.Actions()[0];
        j.Begin(a.Id, new JournalStep(JournalStep.File, @"C:\Users\dennis\a.txt") { Existed = false }, false);
        return paths.RunFolder(id);
    }

    void Sql(string runFolder, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(runFolder, RestoreJournal.FileName), Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("UPDATE rows SET step = 'not json'")]
    [InlineData("UPDATE rows SET step = 'null'")]
    [InlineData("UPDATE rows SET step = '{}'")]
    [InlineData("UPDATE rows SET step = '{\"Kind\": \"file\", \"Target\": null}'")]
    [InlineData("UPDATE rows SET step = '{\"Kind\": \"file\", \"Target\": \"x\", \"CreatedFolders\": [null]}'")]
    [InlineData("UPDATE rows SET state = 'gone'")]
    [InlineData("UPDATE rows SET step = 42")]
    [InlineData("UPDATE actions SET status = 'maybe'")]
    [InlineData("UPDATE meta SET value = 42 WHERE key = 'backup'")]
    public void A_damaged_journal_is_InvalidDataException_and_undo_reports_it(string damage)
    {
        var run = NewRun(out var paths);
        Sql(run, damage);
        using var j = RestoreJournal.Open(run);
        Bounded.Allows(() => { j.Rows(); j.Actions(); _ = j.State; j.Meta("backup"); }, Bounded.MB, typeof(InvalidDataException));
        Bounded.Allows(() => RestoreUndo.Apply(j, new UndoStore(paths.UndoFolder("20261129T101500Z_aaaaaa")), new FakeTargetSystem("S-1-5-21-1-2-3-1001"),
            new UndoServices()), Bounded.MB, typeof(InvalidDataException));
    }

    [Fact]
    public void A_newer_or_damaged_journal_is_left_out_and_the_other_runs_are_still_listed()
    {
        NewRun(out var paths, "20261129T101500Z_aaaaaa");
        Sql(NewRun(out _, "20261129T101600Z_bbbbbb"), "PRAGMA user_version = 7");
        var garbage = Path.Combine(paths.RunsRoot, "20261129T101700Z_cccccc");
        Directory.CreateDirectory(garbage);
        File.WriteAllText(Path.Combine(garbage, RestoreJournal.FileName), "not a database at all, but long enough to have a header....................................................");
        IReadOnlyList<RunInfo> runs = [];
        Bounded.Allows(() => runs = RestoreRuns.All(paths), 4 * Bounded.MB);
        Assert.Equal("20261129T101500Z_aaaaaa", Assert.Single(runs).RunId);
        Bounded.Allows(() => RestoreRuns.Unfinished(paths), 4 * Bounded.MB);
        Bounded.Allows(() => RestoreRuns.DoneKeys(paths, "oldpc", "x"), 4 * Bounded.MB);
    }

    /// <summary>A stream of zeros of a given length that is never held in memory.</summary>
    sealed class HugeStream(long length, bool seekable) : Stream
    {
        long _position;
        public override bool CanRead => true;
        public override bool CanSeek => seekable;
        public override bool CanWrite => false;
        public override long Length => seekable ? length : throw new NotSupportedException();
        public override long Position { get => _position; set => _position = value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, n);
            _position += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
