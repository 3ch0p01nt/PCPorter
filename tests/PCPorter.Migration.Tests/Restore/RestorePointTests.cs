using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>Task 3.6: the restore point step (spike 0.8): frequency value 0 for the call, put back, point confirmed by sequence number.</summary>
public sealed class RestorePointTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-restorepoint");
    readonly RestoreJournal _journal;
    readonly UndoStore _store;

    public RestorePointTests()
    {
        _journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run"));
        _store = new UndoStore(Path.Combine(_dir.FullName, "undo"));
    }

    public void Dispose()
    {
        _journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Windows as the spike found it: a point is made only when the frequency allows it, and Create always "succeeds".</summary>
    sealed class FakePoints(ITargetSystem target, bool on = true) : IRestorePoints
    {
        public bool On = on;
        public bool TurnedOn;
        public List<long> Points { get; } = [41];
        public List<uint?> FrequencyAtCreate { get; } = [];
        public bool SkipAnyway;

        public bool ProtectionOn() => On;
        public void TurnOnProtection() { TurnedOn = true; On = true; }
        public long? LatestSequence() => Points.Count == 0 ? null : Points.Max();
        public void Create(string description)
        {
            var v = target.GetValue(RegistryRoot.Machine, RestorePointStep.Key, RestorePointStep.Value);
            uint? minutes = v is null ? null : BitConverter.ToUInt32(v.Data);
            FrequencyAtCreate.Add(minutes);
            if (!SkipAnyway && minutes == 0) Points.Add(Points.Max() + 1);       // absent = 24 hours: a point was made today
        }
    }

    TargetValue? Frequency(ITargetSystem t) => t.GetValue(RegistryRoot.Machine, RestorePointStep.Key, RestorePointStep.Value);

    [Fact]
    public void The_frequency_is_zero_for_the_call_and_deleted_afterwards_and_the_point_is_confirmed()
    {
        var fake = new FakeTargetSystem();
        var before = fake.Snapshot();
        var points = new FakePoints(fake);
        var r = RestorePointStep.Run(points, new JournalledTarget(fake, _journal, _store), () => throw new InvalidOperationException("not asked"));

        Assert.Equal((true, (long?)42), (r.Made, r.Sequence));
        Assert.Equal([(uint?)0], points.FrequencyAtCreate);
        Assert.Null(Frequency(fake));                                               // absent again, not 1440
        var rows = _journal.Rows();
        Assert.Equal(2, rows.Count);                                                // set, then delete: both journalled
        Assert.All(rows, row => Assert.Equal(RowState.Done, row.State));
        Assert.True(RestoreUndo.Apply(_journal, _store, fake, new UndoServices()).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void A_frequency_the_owner_had_set_is_put_back()
    {
        var fake = new FakeTargetSystem().PlantValue(RegistryRoot.Machine, RestorePointStep.Key, RestorePointStep.Value, TargetValue.DWord(60));
        RestorePointStep.Run(new FakePoints(fake), new JournalledTarget(fake, _journal, _store), () => false);
        Assert.Equal(TargetValue.DWord(60), Frequency(fake));
    }

    [Fact]
    public void A_point_Windows_skipped_is_reported_and_undo_comes_from_the_journal()
    {
        var fake = new FakeTargetSystem();
        var r = RestorePointStep.Run(new FakePoints(fake) { SkipAnyway = true }, new JournalledTarget(fake, _journal, _store), () => false);
        Assert.False(r.Made);
        Assert.Contains("journal only", r.Message, StringComparison.Ordinal);
        Assert.Null(Frequency(fake));
    }

    [Fact]
    public void System_Protection_off_asks_and_a_no_changes_nothing()
    {
        var fake = new FakeTargetSystem();
        bool asked = false;
        var points = new FakePoints(fake, on: false);
        var r = RestorePointStep.Run(points, new JournalledTarget(fake, _journal, _store), () => { asked = true; return false; });
        Assert.True(asked);
        Assert.False(r.Made);
        Assert.Contains("System Protection is off", r.Message, StringComparison.Ordinal);
        Assert.Contains("journal only", r.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Writes);
        Assert.Empty(_journal.Rows());
        Assert.False(points.TurnedOn);
    }

    [Fact]
    public void System_Protection_off_and_a_yes_turns_it_on_and_makes_the_point()
    {
        var fake = new FakeTargetSystem();
        var points = new FakePoints(fake, on: false);
        var r = RestorePointStep.Run(points, new JournalledTarget(fake, _journal, _store), () => true);
        Assert.True(points.TurnedOn);
        Assert.True(r.Made);
    }

    [Fact]
    public void Real_restore_points_and_real_folders_are_refused_inside_a_test_run()
    {
        Assert.Throws<InvalidOperationException>(() => new WindowsRestorePoints());
        Assert.Throws<InvalidOperationException>(() => RestorePaths.ForThisPc());
    }

    [Fact]
    public void Continued_after_a_crash_that_left_the_value_at_zero_it_still_ends_absent()
    {
        var fake = new FakeTargetSystem();
        var t = new JournalledTarget(fake, _journal, _store);
        t.SetValue(RegistryRoot.Machine, RestorePointStep.Key, RestorePointStep.Value, TargetValue.DWord(0));    // then the PC went down
        Assert.Equal(TargetValue.DWord(0), Frequency(fake));

        var r = RestorePointStep.Run(new FakePoints(fake), t, () => false);

        Assert.True(r.Made);
        Assert.Null(Frequency(fake));
    }
}
