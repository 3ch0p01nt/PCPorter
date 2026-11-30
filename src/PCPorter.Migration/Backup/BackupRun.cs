using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Backup;

/// <summary>What a backup run needs. Everything with a default is a seam for tests.</summary>
public sealed record BackupRunOptions
{
    /// <summary>The backup folder (the case folder on the backup drive); backup.db lives in it.</summary>
    public required string BackupFolder { get; init; }
    public required IReadOnlyList<BackupRoot> Roots { get; init; }
    /// <summary>Reads the old PC's files (the real one: <see cref="NoRecallSource"/>).</summary>
    public required ISourceReader Source { get; init; }
    public IFileTree Tree { get; init; } = Win32FileTree.Instance;
    public IFileWriter Writer { get; init; } = new FileSystemWriter();
    /// <summary>
    /// The backup drive's flusher for the backup folder (backup speed F1), or null when there is none: then each file is
    /// flushed on its own. With one, files are not flushed one by one and the drive is flushed before each commit.
    /// </summary>
    public Func<string, IVolumeFlusher?> Flusher { get; init; } = VolumeFlusher.TryFor;
    public ExcludeRules Excludes { get; init; } = new(RuleSet.BuiltIn());
    public CopyTuning Tuning { get; init; } = CopyTuning.Default;
    /// <summary>The backup drive's facts (serial, format, free space, dirty bit).</summary>
    public IVolumeProbe Probe { get; init; } = WindowsVolumeProbe.Instance;
    public IBackupControl Control { get; init; } = StopOnPause.Instance;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>The wait between read retries (tests: none).</summary>
    public Action<TimeSpan, CancellationToken>? RetryWait { get; init; }
    /// <summary>Progress, at most every <see cref="BackupRun.ProgressEvery"/> (phase changes at once). Called from copy threads.</summary>
    public IProgress<BackupProgress>? Progress { get; init; }
    /// <summary>Test seam for SetThreadExecutionState (the sleep block).</summary>
    public Func<uint, uint>? ExecutionState { get; init; }
    /// <summary>Reads ACLs and alternate streams for the sidecars; null: no sidecars.</summary>
    public IMetadataReader? Metadata { get; init; } = Win32MetadataReader.Instance;
    /// <summary>Read every copy back at the end (plan 4.1: on by default).</summary>
    public VerifyMode Verify { get; init; } = VerifyMode.Full;
    /// <summary>Programs, scripts, macro documents, disk images and MZ-headed files are listed, not copied (hard rule 5).</summary>
    public bool Quarantine { get; init; } = true;
    /// <summary>A failing old disk (pre-flight): each user's Documents, Desktop and Pictures are copied before everything else.</summary>
    public bool ImportantFirst { get; init; }
    /// <summary>Signature check for quarantined files (opt-in needs a valid signature). The app passes the offline Authenticode checker.</summary>
    public Collectors.ISignatureChecker Signatures { get; init; } = new Collectors.NoSignatureChecker();
}

/// <summary>What a run did. <see cref="Pause"/>: it stopped for a reason the owner has to fix; the next run (or Continue) goes on.</summary>
public sealed record BackupRunResult(int Planned, int Copied, int Skipped, int Failed, long Bytes, int PartialsRemoved, int Gone, BackupPause? Pause, bool Cancelled)
{
    /// <summary>Rows copied before an unplug whose copy did not match when checked again (copied again).</summary>
    public int Reverified { get; init; }
    public int ReverifyMismatches { get; init; }
    /// <summary>Quarantined programs the owner opted in that this run copied to <see cref="BackupLayout.OptedInFolder"/>.</summary>
    public int OptedIn { get; init; }
    /// <summary>The read-back check at the end; null when the run did not get that far (paused, cancelled).</summary>
    public VerifyResult? Verify { get; init; }
    /// <summary>The small-file writers the run copied with (backup speed F3: the trial's pick, or the default).</summary>
    public int Writers { get; init; }
}

/// <summary>
/// One backup run (plan 2026-11-28 sections 5.1 and 5.4): remove what an interrupted run left, walk the roots into
/// plan rows, copy every planned file, then create the folders and set their times. Running it again resumes: rows
/// already copied and unchanged are kept, so a top-up copies only what changed; rows the walk no longer finds are
/// marked as gone. A full drive, an unplugged drive or the owner's Pause pauses the run (<see cref="IBackupControl"/>);
/// it continues only on the drive it started on (same volume serial), and after an unplug of a drive without a journal
/// (exFAT) the last <see cref="TargetDrive.ReverifyRowsAfterUnplug"/> copies are checked again first.
/// </summary>
public sealed class BackupRun(BackupRunOptions options)
{
    public const string GoneReason = "No longer on the old PC (deleted or moved since the last backup).";
    public const string ReverifyReason = "The copy did not match when it was checked again after the drive was unplugged.";

    public static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(250);

    readonly Lock _gate = new();
    readonly LinkedList<BackupEntry> _recent = new();        // last copies, oldest first (re-verify after an unplug)
    EtaModel? _eta;
    int _filesTotal;
    long _bytesTotal;
    DateTimeOffset _lastReport = DateTimeOffset.MinValue;
    IVolumeFlusher? _flusher;
    IFileWriter _writer = options.Writer;           // with a drive flush: files are not flushed one by one

    /// <summary>Opens backup.db; with a drive flush, every commit waits for it (backup speed F1).</summary>
    BackupStore OpenStore()
    {
        var store = BackupStore.Open(BackupLayout.Db(options.BackupFolder), options.Time);
        if (_flusher is { } f) store.BeforeCommit = f.Flush;
        return store;
    }

    /// <summary>Runs the backup on this thread (the sleep block belongs to it).</summary>
    public BackupRunResult Run(CancellationToken ct = default)
    {
        using var awake = new SleepBlock(options.ExecutionState);
        var result = RunAwake(ct);
        Report(BackupPhase.Done, force: true, result.Pause?.Message);
        return result;
    }

    void Report(BackupPhase phase, bool force = false, string? message = null)
    {
        if (options.Progress is null) return;
        BackupProgress p;
        lock (_gate)
        {
            var now = options.Time.GetUtcNow();
            if (!force && now - _lastReport < ProgressEvery) return;
            _lastReport = now;
            p = new BackupProgress(phase, _eta?.FilesDone ?? 0, _filesTotal, _eta?.BytesDone ?? 0, _bytesTotal,
                phase == BackupPhase.Copying ? _eta?.BytesPerSecond : null, phase == BackupPhase.Copying ? _eta?.Remaining : null, message);
        }
        options.Progress.Report(p);
    }

    BackupRunResult RunAwake(CancellationToken ct)
    {
        Report(BackupPhase.Planning, force: true);
        Directory.CreateDirectory(options.BackupFolder);
        if (options.Excludes.Keeps("secrets")) BackupLayout.CreateSecretsFolder(options.BackupFolder);
        var target = options.Probe.Read(options.BackupFolder);
        _flusher = options.Flusher(options.BackupFolder);
        _writer = _flusher is null ? options.Writer : new DeferredFlushWriter(options.Writer);
        BackupStore? store = OpenStore();
        try
        {
            int partials = BackupLayout.RemovePartials(options.BackupFolder);
            var seen = BackupPlan.Write(store, new FileEnumerator(options.Tree, options.Excludes), options.Roots, ct);
            int gone = MarkGone(store, seen);

            int planned = 0, copied = 0, skipped = 0, failed = 0, reverified = 0, mismatches = 0, optedIn = 0;
            long bytes = 0;
            BackupPause? pause = null;
            VerifyResult? verify = null;
            bool cancelled = false;
            while (true)
            {
                var jobs = Jobs(store!);
                if (_eta is null)
                {
                    planned = jobs.Count;
                    lock (_gate)
                    {
                        (_filesTotal, _bytesTotal) = (jobs.Count, jobs.Sum(j => j.Entry.Size));
                        var large = options.Tuning.LargeFileBytes;
                        _eta = new EtaModel(options.Time, _bytesTotal, _filesTotal, new EtaSplit(
                            jobs.Count(j => j.Entry.Size < large), jobs.Where(j => j.Entry.Size >= large).Sum(j => j.Entry.Size)));
                    }
                }
                lock (_gate) _eta!.Restart();          // a pause does not count as slow copying
                Report(BackupPhase.Copying, force: true);
                var watch = target is null ? null : new FreeSpaceWatch(options.Probe, target.Root, Estimate(target, jobs));
                var pass = CopyPass(store!, jobs, watch, ct);
                (copied, skipped, failed, bytes) = (copied + pass.Copied, skipped + pass.Skipped, failed + pass.Failed, bytes + pass.Bytes);
                cancelled = pass.Cancelled;
                pause = pass.Pause;
                if (cancelled) break;
                if (pause is null)
                {
                    if (Finish(store!, target, ct, out optedIn, out verify, out cancelled)) break;
                    pause = new BackupPause(PauseKind.TargetGone, "The backup drive was unplugged while the backup was being finished.");
                }

                if (pause.Kind == PauseKind.TargetGone) Close(ref store);       // backup.db is on that drive
                Report(BackupPhase.Paused, force: true, pause.Message);
                if (!WaitToResume(ref pause, target, ct, ref store, out var check)) break;
                (reverified, mismatches) = (reverified + check.Checked, mismatches + check.Mismatches);
                pause = null;
            }
            return new BackupRunResult(planned, copied, skipped, failed, bytes, partials, gone, pause, cancelled)
                { Reverified = reverified, ReverifyMismatches = mismatches, Verify = verify, OptedIn = optedIn, Writers = _writers ?? options.Tuning.SmallWriters };
        }
        finally { Close(ref store); }
    }

    int? _writers;          // small-file writers, once chosen (backup speed F3)

    /// <summary>
    /// Copies <paramref name="jobs"/>. While the writer count is not chosen yet and enough small files are planned, the
    /// first <see cref="CopyTuning.TrialFiles"/> small files go with each of <see cref="WriterTrial.Candidates"/> writers
    /// and the fastest count copies the rest. A pause during the trial leaves it unchosen: the next pass tries again.
    /// </summary>
    CopyPassResult CopyPass(BackupStore store, List<CopyJob> jobs, FreeSpaceWatch? watch, CancellationToken ct)
    {
        var tuning = options.Tuning;
        CopyPassResult Pass(int writers, IReadOnlyList<CopyJob> part) =>
            new ParallelCopier(options.Source, _writer, tuning with { SmallWriters = writers }, options.RetryWait,
                (job, r) => AfterEach(store, job, r, watch), options.Quarantine).Run(store, part, ct, () => options.Control.PauseRequested);

        if (_writers is { } chosen) return Pass(chosen, jobs);
        var small = jobs.Where(j => j.Entry.Size < tuning.LargeFileBytes).ToList();
        if (tuning.TrialFiles <= 0 || small.Count < tuning.TrialMinFiles) { _writers = tuning.SmallWriters; return Pass(tuning.SmallWriters, jobs); }

        var done = CopyPassResult.None;
        var measured = new List<(int Writers, double FilesPerSecond)>();
        var tried = new HashSet<CopyJob>(ReferenceEqualityComparer.Instance);
        foreach (var writers in WriterTrial.Candidates)
        {
            var part = small.Skip(tried.Count).Take(tuning.TrialFiles).ToList();
            tried.UnionWith(part);
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var pass = Pass(writers, part);
            var seconds = Math.Max(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds, 1e-3);
            done = done.Then(pass);
            if (pass.Pause is not null || pass.Cancelled) return done;
            measured.Add((writers, (pass.Copied + pass.Skipped + pass.Failed) / seconds));
        }
        _writers = WriterTrial.Pick(measured, tuning.SmallWriters);
        return done.Then(Pass(_writers.Value, jobs.Where(j => !tried.Contains(j)).ToList()));
    }

    /// <summary>
    /// After every copy: opted-in copies, folders and their times, the last commit, then verify. It counts only if the
    /// backup drive is still there at its end: false when it went (an error on the way, or found missing afterwards, as
    /// a read of a drive that is gone can look like a bad copy); the run then pauses and this step runs again, which is
    /// safe (copies already held are kept, folders are made again, verify reads everything again). An error while the
    /// drive is still there is a real one and is not caught.
    /// </summary>
    bool Finish(BackupStore store, VolumeFacts? target, CancellationToken ct, out int optedIn, out VerifyResult? verify, out bool cancelled)
    {
        (optedIn, verify, cancelled) = (0, null, false);
        try
        {
            Report(BackupPhase.Finishing, force: true);
            optedIn = CopyOptedIn(store, ct);
            FinishFolders(store);
            Report(BackupPhase.Verifying, force: true);
            try { verify = BackupVerifier.Verify(store, options.BackupFolder, options.Verify, ct); }
            catch (OperationCanceledException) { cancelled = true; return true; }
        }
        catch (Exception e) when ((e is IOException or UnauthorizedAccessException || ParallelCopier.IsJournalFailure(e)) && TargetGone(target)) { }
        if (!TargetGone(target)) return true;
        (optedIn, verify) = (0, null);
        return false;
    }

    /// <summary>The drive the backup started on is not there now (unplugged, or another drive in its place). Unknown without a first reading.</summary>
    bool TargetGone(VolumeFacts? started) =>
        started is not null && options.Probe.Read(options.BackupFolder) is var now && (now is null || now.Serial != started.Serial);

    List<CopyJob> Jobs(BackupStore store)
    {
        var files = store.Entries(status: EntryStatus.Planned).Where(e => e.Kind == EntryKind.File);
        if (options.ImportantFirst) files = files.OrderBy(Rank);          // stable: walk order inside each rank
        return files.Select(e => new CopyJob(e, BackupLayout.PathOf(options.BackupFolder, e))).ToList();
    }

    /// <summary>users\&lt;name&gt;\Documents first, then Desktop, then Pictures, then the rest.</summary>
    int Rank(BackupEntry e)
    {
        foreach (var root in options.Roots.Where(r => r.Kind == RootKind.Profile))
        {
            var prefix = root.RelPrefix.Trim('\\') + "\\";
            if (!e.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var top = e.RelPath[prefix.Length..].Split('\\')[0];
            int i = Array.FindIndex(Preflight.ImportantFolders, f => f.Equals(top, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? Preflight.ImportantFolders.Length : i;
        }
        return Preflight.ImportantFolders.Length;
    }

    static long Estimate(VolumeFacts target, List<CopyJob> jobs)
    {
        var estimate = new SpaceEstimate(TargetDrive.FormatOf(target.FileSystem), target.ClusterBytes);
        foreach (var j in jobs) estimate.Add(j.Entry.Size);
        return estimate.Bytes;
    }

    BackupPause? AfterEach(BackupStore store, CopyJob job, CopyResult r, FreeSpaceWatch? watch)
    {
        BackupPause? pause = null;
        if (r.Outcome == CopyOutcome.Copied) SaveSidecar(store, job.Entry);
        if (r.Outcome == CopyOutcome.Quarantined) RecordQuarantine(store, job.Entry, r.Quarantine);
        lock (_gate)
        {
            _eta?.FileDone(job.Entry.Size, large: job.Entry.Size >= options.Tuning.LargeFileBytes);
            if (r.Outcome == CopyOutcome.Copied)
            {
                _recent.AddLast(job.Entry with { HashXx3 = r.HashXx3, Size = r.Size, Status = EntryStatus.Copied });
                if (_recent.Count > TargetDrive.ReverifyRowsAfterUnplug) _recent.RemoveFirst();
                if (watch?.Written(r.Size) is { } full) pause ??= new BackupPause(PauseKind.DiskFull, full);
            }
        }
        Report(BackupPhase.Copying);
        return pause;
    }

    /// <summary>A quarantine row: where it was, its SHA-256 (read from the old PC) and its signature, for the review on the new PC.</summary>
    void RecordQuarantine(BackupStore store, BackupEntry e, Quarantine.QuarantineReason reason)
    {
        string sha = "unreadable";
        try
        {
            using var s = options.Source.OpenRead(e.SourcePath);
            sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        var signature = options.Signatures.Check(e.SourcePath);
        store.AddQuarantine(new QuarantineRow(e.SourcePath, e.Size, sha, Quarantine.QuarantineRules.Code(reason),
            signature.Status.ToString().ToLowerInvariant(), signature.Signer, false) { OriginalPath = BackupRoot.OriginalOf(options.Roots, e.RelPath) });
    }

    /// <summary>
    /// Copies the quarantined programs the owner opted back in (plan 7.1, hard rule 5) to opted-in\: only a row that is
    /// opted in, was validly signed when listed and still is now, and whose copy has the SHA-256 the owner opted in to
    /// (an opt-in ends when the program changes: <see cref="BackupStore.AddQuarantine"/>). One already held is not copied
    /// again. A failed copy is left out; the restore then says the backup does not hold it.
    /// </summary>
    int CopyOptedIn(BackupStore store, CancellationToken ct)
    {
        var rows = store.Quarantine().Where(q => q.OptedIn && q.SignatureStatus == "valid").ToList();
        if (rows.Count == 0) return 0;
        var entries = store.Entries().Where(e => e.Kind == EntryKind.File).ToLookup(e => e.SourcePath, StringComparer.OrdinalIgnoreCase);
        var copier = new Copier(options.Source, _writer, wait: options.RetryWait);
        int copied = 0;
        foreach (var q in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (BackupLayout.OptedInPath(options.BackupFolder, q) is not { } path || File.Exists(Core.IO.LongPath.Prefix(path))) continue;
            if (entries[q.SourcePath].FirstOrDefault() is not { } entry) continue;
            if (options.Signatures.Check(q.SourcePath).Status != Collectors.SignatureStatus.Valid) continue;
            if (copier.Copy(entry, path, ct).Outcome != CopyOutcome.Copied) continue;
            using (var s = File.OpenRead(Core.IO.LongPath.Prefix(path)))
                if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s)) == q.Sha256) { copied++; continue; }
            _writer.Delete(path);
        }
        return copied;
    }

    /// <summary>
    /// Keeps the copied file's ACL (when not just inherited) and alternate streams with its row in backup.db (plan 5.2;
    /// backup speed F4: not one meta\ file each). Best effort for what cannot be read on the old PC. A backup.db that
    /// cannot be written (the drive is gone or full) pauses the run in the copier, as for the copy's own row.
    /// </summary>
    void SaveSidecar(BackupStore store, BackupEntry e)
    {
        if (options.Metadata?.Read(e.SourcePath, options.Source) is not { IsEmpty: false } meta) return;
        store.SaveSidecar(e.Id, Sidecars.ToJson(meta));
    }

    /// <summary>
    /// Asks the owner until the cause is gone: the same drive is back (and, after an unplug of a drive without a journal,
    /// the last copies are checked again), or there is room again. False: the owner stopped the run (<paramref name="pause"/>
    /// is the last reason).
    /// </summary>
    bool WaitToResume(ref BackupPause pause, VolumeFacts? started, CancellationToken ct, ref BackupStore? store, out (int Checked, int Mismatches) check)
    {
        bool unplugged = pause.Kind == PauseKind.TargetGone;
        check = (0, 0);
        while (true)
        {
            if (!options.Control.WaitToContinue(pause, ct)) return false;
            var now = options.Probe.Read(options.BackupFolder);
            if (now is null)
            {
                pause = new BackupPause(PauseKind.TargetGone, "The backup drive is still not there. Plug it back in, then press Continue.");
                continue;
            }
            if (started is not null && now.Serial != started.Serial)
            {
                pause = new BackupPause(PauseKind.TargetGone, "That is a different drive. Plug in the drive this backup started on, then press Continue.");
                continue;
            }
            if (store is null)
            {
                try { store = OpenStore(); }
                catch (Exception e) when (ParallelCopier.IsJournalFailure(e))
                {
                    pause = new BackupPause(PauseKind.TargetGone, $"The backup drive cannot be read yet: {e.Message}");
                    continue;
                }
            }
            if (pause.Kind == PauseKind.DiskFull && TargetDrive.SpaceRefusal(now.Root, now.FreeBytes, Estimate(now, Jobs(store))) is { } stillFull)
            {
                pause = new BackupPause(PauseKind.DiskFull, stillFull);
                continue;
            }
            BackupLayout.RemovePartials(options.BackupFolder);
            // No journal (exFAT): an unplug can leave the last files written wrong. A dirty bit Windows will not report counts as set.
            if (unplugged && now.Dirty != false && !TargetDrive.FormatOf(now.FileSystem).HasJournal) check = Reverify(store);
            return true;
        }
    }

    (int Checked, int Mismatches) Reverify(BackupStore store)
    {
        List<BackupEntry> recent;
        lock (_gate) recent = [.. _recent];
        var byId = store.Entries(status: EntryStatus.Copied).ToDictionary(e => e.Id);
        int mismatches = 0;
        foreach (var e in recent)
        {
            if (!byId.TryGetValue(e.Id, out var row)) continue;          // not committed before the unplug: still planned
            if (BackupVerifier.Check(BackupLayout.PathOf(options.BackupFolder, row), row, full: true) is null) continue;
            store.MarkPlanned(row.Id, ReverifyReason);
            mismatches++;
        }
        store.Flush();
        lock (_gate) _recent.Clear();
        return (recent.Count, mismatches);
    }

    static void Close(ref BackupStore? store)
    {
        try { store?.Dispose(); }
        catch (Exception e) when (ParallelCopier.IsJournalFailure(e) || e is InvalidOperationException) { }
        store = null;
    }

    /// <summary>Rows of an earlier run that this walk did not find (only for the roots walked now).</summary>
    int MarkGone(BackupStore store, HashSet<(string ItemId, string RelPath)> seen)
    {
        var prefixes = options.Roots.Select(r => r.RelPrefix.Trim('\\') + "\\").ToArray();
        int gone = 0;
        foreach (var e in store.Entries())
        {
            if (e.Status == EntryStatus.Skipped && e.Error == GoneReason) continue;
            if (seen.Contains((e.ItemId, e.RelPath)) || !prefixes.Any(p => e.RelPath.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            store.MarkSkipped(e.Id, GoneReason);
            gone++;
        }
        store.Flush();
        return gone;
    }

    /// <summary>Folders last: created (empty ones too) and their times set after their content was written.</summary>
    void FinishFolders(BackupStore store)
    {
        var dirs = store.Entries(status: EntryStatus.Planned).Where(e => e.Kind == EntryKind.Dir).OrderByDescending(e => e.StoredRelPath.Length).ToList();
        foreach (var d in dirs)
        {
            var path = Core.IO.LongPath.Prefix(Path.GetFullPath(BackupLayout.PathOf(options.BackupFolder, d)));
            try
            {
                Directory.CreateDirectory(path);
                Directory.SetCreationTimeUtc(path, d.Times.CreatedUtc);
                Directory.SetLastWriteTimeUtc(path, d.Times.ModifiedUtc);
                Directory.SetLastAccessTimeUtc(path, d.Times.AccessedUtc);
                store.MarkCopied(d.Id, "", 0, d.Times);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { store.MarkFailed(d.Id, $"The folder could not be made on the backup drive: {e.Message}"); }
        }
        store.Flush();
    }
}
