# Backup speed: plan (2026-11-30)

Milestone F of `2026-11-29-move-reports-polish-roadmap.md`. The owner's backup to a USB drive is "SUPER slow". Each item
gets its own test-first task plan before it starts; everything is committed locally until the owner asks for a push.

## The measurements
`scripts/bench/usb-copy-bench.ps1` was run on the owner's PC with the real backup drive: a Seagate One Touch USB hard
drive, exFAT with 256 KB clusters, Quick removal, Defender on. The test was 1,000 files of 1-64 KB.

| Way of writing | Files/s | vs today |
|---|---|---|
| Today: .partial, flush, rename, 3 time sets and attributes by path | 13.4 | 1x |
| No per-file flush (not crash-safe) | 33.7 | 2.5x |
| One open per file, no flush (not crash-safe) | 151.8 | 11x |
| One open per file, one volume flush per 250 files (crash-safe) | 105.3 | 7.9x |
| The same with 2 / 4 / 8 writers | 117.7 / 141.9 / 125.1 | 8.8x / 10.6x / 9.3x |
| All the files packed into one file | 1,757 | 131x |
| One large file in 4 MB writes | 75.6 MB/s | the drive's raw speed |

The owner's profile holds about 283,000 files (49 GB):
- 257,152 are under 64 KB (0.94 GB in all);
- 17,343 are 64 KB to 1 MB (3.7 GB);
- 8,303 are 1 MB or more (44 GB).

What it means:
- **The time goes into the per-file work, not the data.** The ~274,000 files under 1 MB take about 6 hours today.
  The 44 GB of bigger files take about 10 minutes at the drive's 75 MB/s.
- **exFAT wastes space here.** With 256 KB clusters every file takes at least 256 KB, so the 0.94 GB of tiny files
  take about 63 GB of the drive.
- **Writers:** 4 is best on this drive. The research's "1-2 writers for a hard drive" does not hold, because the
  writers mostly wait on file closes (Defender scans each file when it is closed), not on the disk head.

Expected time to copy the files (before verify):

| After | Time | Backup format |
|---|---|---|
| Today | about 6 h | plain folder |
| F1-F4 | about 45 min | plain folder, restore unchanged |
| F1-F5 | about 15 min | big files plain, files under 1 MB in zip packs |

## Safety rules (unchanged, each keeps its test)
- A file's row is committed as copied only after its data, name, times and folder entry are on the drive.
  - Today that is a flush per file.
  - From F1 it is one volume flush covering the whole batch, which is stronger: it also covers the rename and the
    times, which today's per-file flush does not.
- An unplug or a crash anywhere leaves rows planned that are copied again; nothing half-written counts as done.
  exFAT's "check the last copies again after an unplug" stays.
- The source is read from a VSS snapshot, read-only. Nothing about malware rules, quarantine or secrets routing changes.
- The drive's removal policy (Quick removal) is never changed, and Defender is never excluded.

## Items

### F1 (M) One volume flush per batch instead of one flush per file
- Writers stop calling `FlushToDisk` per file, for copies and sidecars alike.
- The copier collects finished files in a batch. The batch is closed at 250 files, 2 s or 256 MB, whichever comes first.
- Then it calls `FlushFileBuffers` on `\\.\X:`. PCPorter runs elevated, so it can open the volume.
- Only when the flush succeeds are the batch's rows committed to backup.db, in one transaction.
- A failed flush (unplug) commits nothing and pauses as TargetGone. The batch's files stay planned.
- The backup folder must be on a drive with a letter. A folder on a network share, or a folder without a letter, gets
  a per-file flush as today.
- `BackupStore` already commits in batches; its batch boundary becomes the flush boundary.
- Tests:
  - A fake volume flusher records the order: no row is committed before its batch's flush.
  - A failing flush leaves the rows planned and pauses.
  - The existing unplug and full-drive tests still pass.
  - Admin smoke: a VHD detached mid-batch resumes with every committed file byte-exact.

### F2 (M) One open per file
- **One handle:** create, write, set the three times (`SetFileInformationByHandle(FileBasicInfo)`) and the attributes
  on the open handle, then close. Read-only is set last, through the same call.
- **No .partial for new files:** a new file is written under its final name. A half-written file is harmless because
  its row is not committed (F1); the next run writes it again.
  - `.partial` and the rename stay for a file that replaces an older copy (top-up), so the old good copy survives a
    crash.
- **Folder cache:** folders already made in this run are remembered, so `CreateDirectory` and existence checks are
  not repeated for every file.
- **Check on exFAT** that the close does not overwrite the last-write time set on the handle. An exFAT test VHD in
  the smoke run covers this.
- Tests:
  - Times, attributes and read-only round-trip on NTFS and exFAT (the smoke VHDs).
  - A top-up over a read-only copy still works.
  - A crash between write and commit leaves a file that the next run overwrites (fake writer).

### F3 (S) Writers sized from a short measurement
- Default 4 writers (the owner's drive: best at 4).
- During the first 30 s the run tries 2, 4 and 8 writers for 10 s each and keeps the fastest. It does this only when
  enough small files are planned.
- File closes are not moved to a separate pool for now. With 4 writers the closes already overlap; F8 measures
  whether a close pool adds more.
- Tests: the tuning picks the fastest of three fake rates; a run with few files skips the trial.

### F4 (S) Sidecars into backup.db
- A file's ACL (when not inherited) and its alternate streams (Mark of the Web) go into a `meta` table in backup.db
  instead of one small `.json` file each. On a PC with many downloaded files that halves the number of files written.
- The restore reads them from the table. Old backups with `meta\` folders are still read.
- Tests:
  - The round trip of ACL and Zone.Identifier.
  - An old-format backup still restores its sidecars.
  - Verify still reports a missing sidecar (now a missing row).

### F5 (L) Pack files under 1 MB into zip packs
- **Packs:** files under 1 MB are written into `files\packs\pack-<n>.zip`.
  - Each pack is a standard zip with stored (uncompressed) entries, closed at 128 MB.
  - Entry names are the files' stored paths, so Windows Explorer and any unzip tool can open a pack.
  - Bigger files stay plain files as today.
- **Durability:** a pack is written in full, then the volume flush (F1), then its rows are committed with the pack
  name, offset and hash. A pack cut short by a crash or unplug is deleted on resume and its files are planned again.
- **Top-up:** a changed or new small file goes into a new pack, and its row points there. Rows replaced in old packs
  count as dead space. A pack more than half dead is rewritten during a top-up (its live entries copied into a new
  pack, then the old pack deleted once the new one is committed).
- **Restore:** BackupReader reads an entry from its pack by offset and checks its hash. The direct restore, the review,
  MissCheck and the miss list all go through BackupReader, so they need no other change.
- **Manual path:** `restore-manual.ps1` (Constrained Language Mode) gets an `Expand-Archive` step per pack. Check that
  `Expand-Archive` is allowed in Constrained Language Mode; if not, give HOW-TO-RESTORE.txt a "right-click > Extract
  All" step. HOW-TO-RESTORE.txt explains the packs in one line.
- **Malware rules:** quarantine decisions are made before packing, as today. Quarantined files are never packed.
  Defender's scan of the backup before a restore also scans inside zips ("Scan archive files" is on by default).
- **Space estimate:** packed files count their real size, not whole clusters. The estimate and the space check
  change with them.
- Tests:
  - Pack writer and reader round trip.
  - A truncated pack and a pack with a bad entry (hostile input, `Bounded`).
  - A crash at every point while a pack is written: rows never point into a pack that is not on the drive whole.
  - A top-up supersedes an entry; compaction.
  - A restore from packs: file and folder results the same as from plain files.
  - The manual script on a packed backup.
  - Golden files for the reports, which show "N small files in M packs".

### F6 (M) Verify that reads the drive and runs faster
- **Reads the drive, not memory.** Today verify reads each copy through Windows' file cache, so a file written
  minutes earlier can come back from memory instead of the drive.
  - First measure on the owner's drive: re-read a just-written file and see whether it reads at memory speed.
  - If it does, verify opens copies unbuffered (`FILE_FLAG_NO_BUFFERING`, aligned 1 MB reads).
- **Packs:** verify reads each pack sequentially and checks every entry's hash, which is far faster than one open per
  file.
- **Order:** files in the order they lie on the drive (by first cluster, from `FSCTL_GET_RETRIEVAL_POINTERS`, when
  cheap), to avoid seeks on a hard drive.
- **Quick verify stays.** It checks sizes, and for packs also each pack's central directory.
- Tests:
  - A flipped byte is still found in a plain file and inside a pack.
  - Unbuffered reads of files whose size is not a multiple of the sector size.

### F7 (S) An honest time estimate
- The estimate today is driven by bytes. It becomes two rates learned during the run: files/s for small files and
  MB/s for big ones. The first minute's rates are used once the batch tuning (F3) settles.
- The preview shows the split: "274,000 small files (about 30 min) + 44 GB in bigger files (about 10 min)".
- Tests: the estimate model with a fake clock for a mixed run; the preview's text in its golden file.

### F8 (S) Measurement and the release gate
- `usb-copy-bench.ps1` gains a test that writes the way F1-F2 do (and F5 once it exists), so the owner can rerun it
  on the same drive after each step.
- The release checklist runs the bench on a USB drive, and the result goes in `docs/spikes/exfat-throughput.md`.
- The perf test (Category=Perf) gets a small-file scenario on a VHD with the batch flush, checked against a floor
  set from the first green run (no exact speed in a test: hang guards only, as elsewhere).

## Order
1. F1 and F2 together: the crash-safety change and the open count. They are the 8-11x, and the backup keeps its format.
2. F3, F4 and F7: smaller, independent.
3. The owner reruns the bench and a real backup. Measure before starting F5.
4. F5 packs, then F6 verify (it builds on packs), then F8.
Restore-point recovery (milestone E) stays after the real move test. F1-F4 come first because they fix the backup
the owner is waiting on now.

## Decisions for the owner
1. **Packing (F5):** files under 1 MB into zip packs.
   - For: about 3x faster than F1-F4, and about 60 GB less space on this drive.
   - Against: the small files sit inside zip files in Explorer, and the restore and manual path change.
   - Recommended: yes, after F1-F4 are measured.
2. **Pack threshold:** 1 MB (recommended: covers 97% of the files and 9% of the bytes), or 64 KB (fewer packed files,
   less gain).
3. **Verify default:** keep full (reads everything again), or make quick the default and offer full as a choice.
   Recommended: keep full, made fast by F6.
