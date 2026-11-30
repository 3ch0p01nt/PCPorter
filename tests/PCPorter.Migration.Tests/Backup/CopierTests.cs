using PCPorter.Collectors.Sources;
using PCPorter.Core.IO;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Tests.Backup;

public sealed class CopierTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-copier");
    readonly List<TimeSpan> _waits = [];

    public void Dispose()
    {
        foreach (var f in _dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            f.Attributes = FileAttributes.Normal;
        _dir.Delete(true);
    }

    string Target(string name = "out.bin") => Path.Combine(_dir.FullName, "backup", "files", name);

    static readonly FileTimes Times = new(
        new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    static byte[] Bytes(int n) { var b = new byte[n]; new Random(n).NextBytes(b); return b; }

    static BackupEntry Entry(string source, long size, FileAttributes attrs = FileAttributes.Archive) =>
        new(MigrationIds.Files, Path.GetFileName(source), source, EntryKind.File, size, Times, attrs);

    Copier Make(ISourceReader source, IFileWriter writer) => new(source, writer, bufferSize: 64 * 1024, wait: (t, _) => _waits.Add(t));

    static IOException Win32(int code) => new($"win32 error {code}", unchecked((int)0x80070000) | code);

    [Fact]
    public void A_file_is_copied_with_its_hash_times_and_attributes()
    {
        var data = Bytes(300_000);
        var source = new FakeSource { [@"C:\old\a.bin"] = data };
        var result = Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", data.Length, FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive), Target(), default);

        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal(FileHasher.Hash(new MemoryStream(data)), result.HashXx3);
        Assert.Equal(data.Length, result.Size);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(data, File.ReadAllBytes(Target()));
        Assert.False(File.Exists(Target() + ".partial"));
        Assert.Equal(Times.ModifiedUtc, File.GetLastWriteTimeUtc(Target()));
        Assert.Equal(Times.CreatedUtc, File.GetCreationTimeUtc(Target()));
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive, File.GetAttributes(Target()));
    }

    [Fact]
    public void A_new_file_is_written_under_its_final_name_in_one_open_with_its_times_then_flushed_then_the_row()
    {
        // Backup speed F2: one open per file (the owner's USB drive: 13 small files/s with six opens each).
        var data = Bytes(1000);
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry(@"C:\old\a.bin", data.Length)]);
        var entry = store.Entries().Single();
        var writer = new FaultyWriter();
        var copier = Make(new FakeSource { [@"C:\old\a.bin"] = data }, writer);
        writer.OnStep = step => { if (step == "flush") writer.Log.Add($"row:{store.Entries().Single().Status}"); return null; };

        var result = copier.CopyAndRecord(store, entry, Target(), default);
        store.Flush();

        Assert.Equal(["create " + Target(), "times", "row:Planned", "flush"], writer.Log);
        var row = store.Entries().Single();
        Assert.Equal(EntryStatus.Copied, row.Status);
        Assert.Equal(result.HashXx3, row.HashXx3);
        Assert.False(File.Exists(Target() + ".partial"));
    }

    [Fact]
    public void A_file_already_in_the_backup_is_replaced_through_a_partial_so_a_crash_keeps_the_old_copy()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target())!);
        File.WriteAllText(Target(), "old copy");
        var data = Bytes(1000);
        var writer = new FaultyWriter();

        var result = Make(new FakeSource { [@"C:\old\a.bin"] = data }, writer).Copy(Entry(@"C:\old\a.bin", data.Length), Target(), default);

        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal(["exists " + Target(), "create " + Target() + ".partial", "times", "flush", "rename " + Target()], writer.Log);
        Assert.Equal(data, File.ReadAllBytes(Target()));
        Assert.Equal(Times.ModifiedUtc, File.GetLastWriteTimeUtc(Target()));
    }

    [Fact]
    public void A_new_file_whose_write_fails_is_removed_from_the_backup()
    {
        var writer = new FaultyWriter { OnStep = s => s == "write" ? Win32(112) : null };
        var result = Make(new FakeSource { [@"C:\old\a.bin"] = Bytes(100_000) }, writer).Copy(Entry(@"C:\old\a.bin", 100_000), Target(), default);
        Assert.Equal(CopyFailure.DiskFull, result.Failure);
        Assert.False(File.Exists(Target()));
    }

    [Fact]
    public void A_top_up_replaces_a_read_only_copy()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target())!);
        File.WriteAllText(Target(), "old");
        File.SetAttributes(Target(), FileAttributes.ReadOnly);
        var data = Bytes(10);
        var result = Make(new FakeSource { [@"C:\old\a.bin"] = data }, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", 10), Target(), default);
        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal(data, File.ReadAllBytes(Target()));
    }

    [Fact]
    public void Paths_longer_than_260_characters_are_read_and_written()
    {
        var deep = Path.Combine(_dir.FullName, string.Join('\\', Enumerable.Repeat(new string('d', 60), 5)));
        var sourcePath = Path.Combine(deep, "source-file-with-a-long-name.txt");
        var targetPath = Path.Combine(_dir.FullName, "backup", string.Join('\\', Enumerable.Repeat(new string('t', 60), 5)), "copy.txt");
        Assert.True(sourcePath.Length > 300 && targetPath.Length > 300);
        Directory.CreateDirectory(LongPath.Prefix(deep));
        File.WriteAllText(LongPath.Prefix(sourcePath), "long path content");

        var result = Make(new NoRecallSource(), new FileSystemWriter()).Copy(Entry(sourcePath, 17), targetPath, default);

        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal("long path content", File.ReadAllText(LongPath.Prefix(targetPath)));
        Assert.Equal(Times.ModifiedUtc, File.GetLastWriteTimeUtc(LongPath.Prefix(targetPath)));
    }

    [Fact]
    public void A_locked_file_is_retried_and_copied_when_it_frees_up()
    {
        var data = Bytes(100);
        var source = new FakeSource { [@"C:\old\a.bin"] = data };
        source.OpenFaults.Enqueue(Win32(32));     // ERROR_SHARING_VIOLATION
        source.OpenFaults.Enqueue(Win32(33));     // ERROR_LOCK_VIOLATION
        var result = Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", 100), Target(), default);
        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(2, _waits.Count);
    }

    [Fact]
    public void After_three_retries_a_locked_file_is_a_failed_row_and_the_run_goes_on()
    {
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry(@"C:\old\a.bin", 100)]);
        var source = new FakeSource { [@"C:\old\a.bin"] = Bytes(100) };
        for (int i = 0; i < 10; i++) source.OpenFaults.Enqueue(Win32(32));

        var result = Make(source, new FileSystemWriter()).CopyAndRecord(store, store.Entries().Single(), Target(), default);
        store.Flush();

        Assert.Equal(CopyOutcome.Failed, result.Outcome);
        Assert.Equal(CopyFailure.SourceLocked, result.Failure);
        Assert.False(result.PausesRun);
        Assert.Equal(1 + Copier.ReadRetries, result.Attempts);
        Assert.Equal(4, source.Opens);
        Assert.Equal(3, _waits.Count);
        var row = store.Entries().Single();
        Assert.Equal(EntryStatus.Failed, row.Status);
        Assert.Contains("open", row.Error);
        Assert.False(File.Exists(Target()));
        Assert.False(File.Exists(Target() + ".partial"));
    }

    [Fact]
    public void A_read_error_halfway_starts_the_file_again()
    {
        var data = Bytes(500_000);
        var source = new FakeSource { [@"C:\old\a.bin"] = data };
        source.FailReadAfter.Enqueue(200_000);       // first attempt: the disk returns an error after 200 KB
        var result = Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", data.Length), Target(), default);
        Assert.Equal(CopyOutcome.Copied, result.Outcome);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(data, File.ReadAllBytes(Target()));
        Assert.Equal(FileHasher.Hash(new MemoryStream(data)), result.HashXx3);
    }

    [Fact]
    public void An_unreadable_file_fails_after_the_retries_with_the_reason()
    {
        var source = new FakeSource { [@"C:\old\a.bin"] = Bytes(500_000) };
        for (int i = 0; i < 4; i++) source.FailReadAfter.Enqueue(1000);
        var result = Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", 500_000), Target(), default);
        Assert.Equal(CopyFailure.SourceUnreadable, result.Failure);
        Assert.Equal(4, result.Attempts);
        Assert.Contains("read", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Target() + ".partial"));
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException), CopyFailure.SourceGone)]
    [InlineData(typeof(DirectoryNotFoundException), CopyFailure.SourceGone)]
    [InlineData(typeof(UnauthorizedAccessException), CopyFailure.AccessDenied)]
    public void A_missing_or_forbidden_file_is_not_retried(Type exception, CopyFailure expected)
    {
        var source = new FakeSource { [@"C:\old\a.bin"] = Bytes(10) };
        source.OpenFaults.Enqueue((Exception)Activator.CreateInstance(exception)!);
        var result = Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", 10), Target(), default);
        Assert.Equal(expected, result.Failure);
        Assert.Equal(1, result.Attempts);
        Assert.Empty(_waits);
    }

    [Theory]
    [InlineData("write", 112, CopyFailure.DiskFull)]       // ERROR_DISK_FULL
    [InlineData("write", 39, CopyFailure.DiskFull)]        // ERROR_HANDLE_DISK_FULL
    [InlineData("flush", 21, CopyFailure.TargetGone)]      // ERROR_NOT_READY
    [InlineData("create", 1167, CopyFailure.TargetGone)]   // ERROR_DEVICE_NOT_CONNECTED
    [InlineData("times", 1167, CopyFailure.TargetGone)]
    [InlineData("rename", 55, CopyFailure.TargetGone)]     // ERROR_DEV_NOT_EXIST (only a top-up renames)
    public void A_full_or_unplugged_drive_pauses_the_run_and_leaves_the_row_planned(string step, int error, CopyFailure expected)
    {
        if (step == "rename") { Directory.CreateDirectory(Path.GetDirectoryName(Target())!); File.WriteAllText(Target(), "old copy"); }
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry(@"C:\old\a.bin", 100_000)]);
        var writer = new FaultyWriter { OnStep = s => s == step ? Win32(error) : null };

        var result = Make(new FakeSource { [@"C:\old\a.bin"] = Bytes(100_000) }, writer).CopyAndRecord(store, store.Entries().Single(), Target(), default);
        store.Flush();

        Assert.Equal(CopyOutcome.Failed, result.Outcome);
        Assert.Equal(expected, result.Failure);
        Assert.True(result.PausesRun);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(EntryStatus.Planned, store.Entries().Single().Status);
        Assert.False(File.Exists(Target() + ".partial"));
    }

    [Fact]
    public void Another_write_error_fails_only_that_file()
    {
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry(@"C:\old\a.bin", 10)]);
        var writer = new FaultyWriter { OnStep = s => s == "create" ? Win32(123) : null };     // ERROR_INVALID_NAME
        var result = Make(new FakeSource { [@"C:\old\a.bin"] = Bytes(10) }, writer).CopyAndRecord(store, store.Entries().Single(), Target(), default);
        store.Flush();
        Assert.Equal(CopyFailure.TargetError, result.Failure);
        Assert.False(result.PausesRun);
        Assert.Equal(EntryStatus.Failed, store.Entries().Single().Status);
    }

    [Theory]
    [InlineData(0x400000)]      // RECALL_ON_DATA_ACCESS
    [InlineData(0x40000)]       // RECALL_ON_OPEN
    [InlineData(0x1000)]        // OFFLINE
    public void Cloud_placeholders_are_never_opened(int attribute)
    {
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry(@"C:\old\a.bin", 10, FileAttributes.Archive | (FileAttributes)attribute)]);
        var source = new FakeSource { [@"C:\old\a.bin"] = Bytes(10) };
        var result = Make(source, new FaultyWriter()).CopyAndRecord(store, store.Entries().Single(), Target(), default);
        store.Flush();
        Assert.Equal(CopyOutcome.Skipped, result.Outcome);
        Assert.Equal(0, source.Opens);
        Assert.Equal(EntryStatus.Skipped, store.Entries().Single().Status);
        Assert.Contains("cloud", store.Entries().Single().Error);
    }

    [Fact]
    public void A_file_that_became_a_placeholder_since_it_was_listed_is_refused_by_the_real_reader()
    {
        var path = Path.Combine(_dir.FullName, "old", "synced.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
        File.SetAttributes(path, FileAttributes.Offline);

        Assert.Throws<CloudOnlyFileException>(() => SourceFiles.OpenReadNoRecall(path));
        var result = Make(new NoRecallSource(), new FileSystemWriter()).Copy(Entry(path, 7), Target(), default);
        Assert.Equal(CopyOutcome.Skipped, result.Outcome);
        Assert.False(File.Exists(Target()));
    }

    [Fact]
    public void The_real_reader_keeps_to_the_confined_drive()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir.FullName, "olddrive")).FullName;
        var inside = Path.Combine(root, "in.txt");
        var outside = Path.Combine(_dir.FullName, "out.txt");
        File.WriteAllText(inside, "in");
        File.WriteAllText(outside, "out");
        using (SourceFiles.Confine(root))
        {
            using (var s = SourceFiles.OpenReadNoRecall(inside)) Assert.Equal(2, s.Length);
            Assert.Throws<UnauthorizedAccessException>(() => SourceFiles.OpenReadNoRecall(outside));
        }
    }

    [Fact]
    public void Cancelling_removes_the_partial_file()
    {
        using var cts = new CancellationTokenSource();
        var source = new FakeSource { [@"C:\old\a.bin"] = Bytes(1_000_000), OnRead = () => cts.Cancel() };
        Assert.Throws<OperationCanceledException>(() => Make(source, new FileSystemWriter()).Copy(Entry(@"C:\old\a.bin", 1_000_000), Target(), cts.Token));
        Assert.False(File.Exists(Target() + ".partial"));
        Assert.False(File.Exists(Target()));
    }

    [Theory]
    [InlineData(@"C:\a", @"\\?\C:\a")]
    [InlineData(@"\\?\C:\a", @"\\?\C:\a")]
    [InlineData(@"\\server\share\a", @"\\?\UNC\server\share\a")]
    [InlineData(@"C:\name with trailing dot.", @"\\?\C:\name with trailing dot.")]
    public void Long_path_prefix(string path, string expected) => Assert.Equal(expected, LongPath.Prefix(path));

    [Fact]
    public void A_relative_path_is_not_prefixed() => Assert.Throws<ArgumentException>(() => LongPath.Prefix(@"a\b"));

    /// <summary>In-memory old-PC files with scripted open and read faults.</summary>
    sealed class FakeSource : ISourceReader, IEnumerable<KeyValuePair<string, byte[]>>
    {
        readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
        public Queue<Exception> OpenFaults { get; } = new();
        public Queue<long> FailReadAfter { get; } = new();
        public Action? OnRead { get; init; }
        public int Opens { get; private set; }
        public byte[] this[string path] { set => _files[path] = value; }

        public Stream OpenRead(string path)
        {
            Opens++;
            if (OpenFaults.TryDequeue(out var fault)) throw fault;
            if (!_files.TryGetValue(path, out var data)) throw new FileNotFoundException(path);
            return new ScriptedStream(data, FailReadAfter.TryDequeue(out var after) ? after : -1, OnRead);
        }

        public IEnumerator<KeyValuePair<string, byte[]>> GetEnumerator() => _files.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    sealed class ScriptedStream(byte[] data, long failAfter, Action? onRead) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            onRead?.Invoke();
            if (failAfter >= 0 && Position >= failAfter) throw new IOException("The request failed due to a fatal device hardware error.", unchecked((int)0x8007048F));
            return base.Read(buffer, offset, count);
        }
    }

    /// <summary>The real writer, logging each step and throwing where the test says (unplug, disk full).</summary>
    sealed class FaultyWriter : IFileWriter
    {
        readonly FileSystemWriter _real = new();
        public List<string> Log { get; } = [];
        public Func<string, Exception?> OnStep { get; set; } = _ => null;

        void Step(string step) { if (OnStep(step) is { } e) throw e; }

        public Stream? CreateNew(string finalPath)
        {
            Step("create");
            if (_real.CreateNew(finalPath) is not { } s) { Log.Add("exists " + finalPath); return null; }
            Log.Add("create " + finalPath);
            return new FaultyStream(s, this);
        }

        public Stream CreatePartial(string partialPath)
        {
            Step("create");
            Log.Add("create " + partialPath);
            return new FaultyStream(_real.CreatePartial(partialPath), this);
        }

        public void FlushToDisk(Stream stream)
        {
            Step("flush");
            Log.Add("flush");
            _real.FlushToDisk(((FaultyStream)stream).Inner);
        }

        public void Replace(string partialPath, string finalPath)
        {
            Step("rename");
            Log.Add("rename " + finalPath);
            _real.Replace(partialPath, finalPath);
        }

        public void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes)
        {
            Step("times");
            Log.Add("times");
            _real.SetTimesAndAttributes(((FaultyStream)stream).Inner, times, attributes);
        }

        public void Delete(string path) => _real.Delete(path);

        sealed class FaultyStream(Stream inner, FaultyWriter owner) : Stream
        {
            public Stream Inner => inner;
            public override void Write(byte[] buffer, int offset, int count) { owner.Step("write"); inner.Write(buffer, offset, count); }
            public override void Flush() => inner.Flush();
            protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
