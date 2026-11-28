# Spike 0.10 - Copy throughput (readers, writers, journal batch)

Date: 2026-11-28. Plan sections 5.1 (N readers, M writers), 5.4 ("journal commits batched (500 rows or 1 s)"),
tasks 1.9b and 7.3.
Machine: dev PC (work laptop), Windows 11 25H2, internal NVMe SSD, NTFS, **not elevated**, company endpoint security
active. VHDs need admin, so **no exFAT or USB volume was measured**. These are relative numbers only; task 7.3 re-checks
on the real exFAT smoke VHD and a real USB drive.

## Questions

1. How many parallel readers and writers give the best throughput for many small files and for one large file?
2. What does `FlushFileBuffers` per file (the `name.partial` -> flush -> rename step) cost?
3. Is "500 rows or 1 s" a good journal commit batch?
4. What does exFAT on USB change (cluster size, write caching, flush)?

## Method

`dotnet run bench.cs` in `%TEMP%\pcporter-spike010-<id>` (deleted at the end; confirmed gone):
- Source: 20,000 files in folders of 500 (70% 1-16 KB, 25% 16-128 KB, 5% 128-256 KB; 651 MB) and one 1 GB file.
- Copier like plan 5.1: R reader tasks read whole files into pooled buffers -> bounded channel (64) -> W writers write
  `name.partial`, optional `Flush(true)` (= FlushFileBuffers), rename. One warm-up run first, so all runs read from the
  same cached state (source reads are mostly from RAM; the numbers measure the write side).
- Large file: 1 reader + 1 writer, double-buffered, 1 MB and 4 MB chunks, flush at the end.
- Journal: SQLite (Microsoft.Data.Sqlite 11.0.0, WAL, `synchronous=FULL`) inserting rows shaped like `backup.db`, commit
  every 1 / 50 / 500 / 2000 rows.
- Spec sizes in the Phase 0 table (100,000 files, 10 GB) were scaled down to keep the work PC usable; 7.3 uses the full sizes.

## Results

Small files (20,000 files, 651 MB):

| Readers | Writers | Flush per file | Seconds | Files/s |
|---|---|---|---|---|
| 1 | 1 | yes | 305 | 65 |
| 2 | 1 | yes | 160 | 125 |
| 4 | 1 | yes | 165 | 121 |
| 8 | 1 | yes | 139 | 144 |
| 1 | 2 | yes | 306 | 65 |
| 2 | 2 | yes | 96 | 208 |
| 4 | 2 | yes | 62 | 324 |
| 8 | 2 | yes | 61 | 329 |
| 1 | 1 | no | 50 | 400 |
| 2 | 1 | no | 124 | 162 |
| 4 | 1 | no | 82 | 243 |
| 8 | 1 | no | 52 | 383 |
| 1 | 2 | no | 37 | 548 |
| 2 | 2 | no | 126 | 159 |
| 4 | 2 | no | 32 | 619 |
| 8 | 2 | no | 31 | 641 |

Large file (1 GB, flush at end): 1 MB chunks 120 MB/s, 4 MB chunks 138 MB/s.

Journal (rows/s): batch 1 = 385; batch 50 = 16,474; batch 500 = 103,805; batch 2000 = 178,914.

A small pilot (500 files) gave the same shape: two writers about 1.8x one writer, flush about 2x slower.

## Reading the numbers

- Small files are bound by **per-file cost** (create, security scan by the endpoint agent, flush, rename), not bytes:
  2-21 MB/s on an NVMe drive that does 138 MB/s on one large file. The non-flush runs are noisy (2 readers slower than
  1), which points at the scanner, not the copier. A home PC with only Defender will be faster, but the shape holds.
- **Two writers** are the biggest win (with flush: 121 -> 324 files/s at 4 readers). More than 4 readers adds almost
  nothing once the writers are the bottleneck.
- **Flush per file** costs about half the small-file speed here. On a USB stick with the default "Quick removal" policy
  Windows already does not cache writes, so the extra cost of the flush is expected to be smaller there, but the
  device's own cache flush can be slow on cheap sticks (to measure in 7.3).
- Large files: one reader, one writer, 4 MB chunks; parallel writers do not help one sequential stream.
- **Journal:** committing every row (385 rows/s) would be slower than the copier itself. 500 rows per commit is
  about 270 times faster and keeps at most 500 rows (or 1 s of work) to redo after a crash; batch 2000 gains little more.

## exFAT on USB (documented guidance)

- Default exFAT cluster size (Microsoft KB 140365): 7 MB-256 MB: 4 KB; 256 MB-32 GB: 32 KB; **32 GB-256 TB: 128 KB**.
  Every file takes at least one cluster: the 20,000 test files (651 MB) would need about 2.6 GB on a 128 KB volume, and
  100,000 small files need at least 12.2 GiB (13.1 GB). The estimate in 5.2 must use the real cluster size from
  `GetDiskFreeSpace` (already planned).
- Removal policy (Microsoft Learn, "Manage default media removal policy"): since Windows 10 1809 the default for
  external drives is **Quick removal**: Windows does not cache writes, so the device can be pulled at any time, at a
  cost in speed. "Better performance" enables caching but requires Safely Remove. PCPorter should not change the policy
  (a device setting); it can show it in the drive facts.
- exFAT has no journal: the name.partial -> flush -> rename -> commit order is what makes resume safe after an unplug.
  The flush per file stays.
- Each small file on exFAT also updates the directory, allocation bitmap and FAT; on a USB stick these metadata writes
  dominate. Expect tens to a few hundred small files per second on typical USB drives (to measure in 7.3).

## Decisions for the plan (task 1.9b)

| Setting | Value |
|---|---|
| Readers | 4 (2 when the source disk is a rotational HDD, from `PcProfile`); never more than 8 |
| Writers | 2 for files under 8 MB; files of 8 MB and more go through one dedicated large-file writer (one at a time) |
| Large-file buffer | 4 MB chunks, double-buffered |
| Flush | `FlushFileBuffers` on every file before rename (keep) |
| Journal batch | commit every **500 rows or 1 s**, whichever comes first (keep); also commit before pause, unplug handling and end |
| Channel | bounded (64 buffers or 256 MB, whichever is smaller) so readers cannot fill memory |

These are starting values in a `CopyTuning` record so task 7.3 can change them without code changes.

## Corrections to the plan

- Phase 0 table row 0.10 (done when): "Reader/writer counts and batch size chosen for 1.9b" -> add "(measured on NTFS
  with 20,000 files and 1 GB because VHDs need admin; 7.3 re-checks on the exFAT smoke VHD and a real USB drive at
  100,000 files / 10 GB)".
- 5.2 table: "128 KB clusters make 100,000 small files take 12.5 GB" -> "at least 12.2 GiB (13.1 GB)".
- 7.3: "Performance re-check at the spike 0.10 sizes" -> "Performance re-check at 100,000 small files and one 10 GB file
  on the exFAT smoke VHD and one real USB drive (Quick removal), including per-file flush cost; adjust `CopyTuning`".

## To confirm later (task 7.3)

- [ ] exFAT smoke VHD (elevated) and a real USB 3 stick: same matrix (1/2/4/8 readers x 1/2 writers, flush on).
- [ ] Per-file flush cost on USB with Quick removal vs Better performance (read-only check of the policy; do not change it on the owner's PC).
- [ ] Journal commit latency with `backup.db` on the exFAT USB drive (batch 500 should stay under 1 commit/s).
- [ ] Re-run on a PC without third-party endpoint security to see the small-file ceiling.
