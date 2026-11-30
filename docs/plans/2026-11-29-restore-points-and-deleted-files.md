# Restore points and deleted files: full plan (2026-11-29)

Milestone E of `2026-11-29-move-reports-polish-roadmap.md` (it absorbs roadmap item B4). Goal: PCPorter shows what
the restore points still hold, lists every deleted file it can find, and gets deleted files back, the most reliable way
first. Each item gets its own test-first task plan before it starts; everything is committed locally until the owner
asks for a push.

## What exists and is reused
- `VssSnapshotProvider.ListExisting(volume)` lists a volume's existing shadow copies (restore points), and `MapPath`
  maps a live path into one. The history and thumbnails reports already read files inside them, read-only.
- The provider's rule stays: PCPorter never deletes or changes a restore point it did not make.
- The backup engine's copier (hashes, long paths, times, Mark of the Web), smart excludes, quarantine rules
  (programs and scripts listed, not copied), private case folders and `Bounded` hostile-input tests.
- The restore already asks to turn System Protection on for the new PC's Windows drive.

## Three ways to get a deleted file back, most reliable first
| Way | Works when | Result |
|---|---|---|
| 1. A restore point still holds it | System Protection was on and a restore point is older than the deletion | The whole file, exactly as it was then |
| 2. Its clusters are still free (NTFS) | The file table still has its record and nothing reused its space; rare on SSDs, which erase freed space within minutes (TRIM) | Usually whole; marked "may be partly overwritten" |
| 3. Carving free space | Some of the content is still on disk, but even its record is gone | Files without names or folders, often partial |

The app says this plainly: on an SSD, restore points are nearly the only way. Use the old PC as little as possible
before recovering, because every write can overwrite deleted data. Best of all is the old drive in a USB enclosure,
attached read-only.

## Hard rules (each one has a test)
1. **Read only.** Sources are opened for reading only: the volume, the restore points, the file table. Tests hash a
   VHD before and after.
2. **Never write recovered files to the drive being searched.** That would overwrite the free space being recovered.
   The output must be on another volume; anything else is refused.
3. **Restore points are never created, deleted or changed** by these features.
4. **Administrator rights** are needed for raw volume reads and for restore points. The app says so instead of failing.
5. **Malware stays out.** Recovered programs, scripts and macro documents are listed, not copied, unless the owner
   picks them, like the backup's quarantine.
6. **Private output.** The recovery folder and its lists live in a private case folder; file names are shown, never
   uploaded.
7. **Bounded parsers.** Every on-disk structure parser (file table records, change journal, bitmap, carving
   signatures) survives truncated, corrupt and huge input (`Bounded`), and never trusts a length or offset it read.

## Items

### E0 (S) Spikes, before any code depends on them
- a. **An old drive's restore points.** When an old Windows drive is attached (USB enclosure or VHD), does Windows
  expose its shadow copies for that volume? Try read-write and read-only attach. Read-only may hide them; if so, decide
  whether a read-only attach without restore points or a read-write attach is the default. Result goes in the plan.
- b. **Raw reads.** Reading `\\.\C:` and a shadow copy device as an administrator: the file table position from the
  boot sector, cluster size, and the same bytes the file system reports. Also a BitLocker drive unlocked by Windows,
  which should read decrypted.
- c. **Free space in a shadow copy.** Check whether a shadow copy keeps the old content of clusters that were free when
  it was made. Expected: it does not, so way 2 reads the live volume (or the read-only attached old drive), never a
  snapshot.

### E1 (S) Restore point inventory
All volumes of this PC, not only C:, plus the old drive's when E0a allows. For each: date, which drive, size. Coverage
notes: "System Protection is off on D: (nothing to search)", "the oldest restore point is from <date>". Shown on a new
page, **Get deleted files back**, and in the health report.

### E2 (M) What changed since each restore point
Walk the restore point's user folders (and any folder the owner picks), compare with today:
- **deleted since** (in the restore point, not on the PC now),
- **changed since** (size or modified time differ: an older version exists),
- unchanged ones are not listed.
By default only the owner's files are listed: documents, pictures, videos, music, Desktop and Downloads in user
folders. Program, Windows and app data files are one click away ("Show all files"). Directory walk only, no hashing
until recovery. Same smart excludes as the backup (temp, caches, browser data handled
by the history report). Results go to the case database: path, size, times, which restore points hold it, and kind
(document, picture, video, music, other). The list: filters by kind, folder, date and restore point; search by name;
totals ("1,240 deleted pictures, 3.1 GB, still in the restore point of 2026-10-02").

### E3 (M) Recover from restore points
Pick files, folders, or a whole group (such as all deleted pictures) and the restore point to take each from (newest
by default). The output defaults to `<backup drive>\PCPorter\Recovered\<date>` (another drive or folder can be picked
each time). Each is copied to `<output>\<restore point date>\<original path>` with its times, a SHA-256
manifest, and Mark of the Web kept. Rule 5 applies. Results go to **Recovered.html**: what came back, from where,
what was left out and why. An older version of a changed file comes back beside the current one, never over it.

### E4 (L, admin) Deleted files from the file table (formerly roadmap B4)
- **$MFT parser:** FILE records with update-sequence fixups, $STANDARD_INFORMATION, $FILE_NAME (both times), $DATA
  (resident and run lists, sparse), $ATTRIBUTE_LIST; full paths rebuilt from parent references (orphans under
  `\<unknown folder>\`).
- **$Bitmap** says whether each deleted file's clusters are free.
- **$UsnJrnl:$J** (change journal): create, rename and delete events for recent weeks, giving the deletion time and
  earlier names.
- Each deleted file gets a status:
  - "Whole in a restore point" (matched with E2),
  - "Kept inside the file table" (small files, resident data),
  - "Space not reused yet" (all clusters free),
  - "Partly overwritten",
  - "Overwritten".
- The events also feed Timeline.html (roadmap B1).
- Sources: the live volume, a read-only attached old drive, or a disk image.

### E5 (L, admin) Undelete from the disk
For "kept inside the file table" and "space not reused yet": copy the data from the record, or read the clusters raw
in run order, into the recovery folder (rule 2). Size from the record; the slack after the end is dropped. A
file-type check (the file's first bytes match its name: JPEG, PNG, PDF, Office, ZIP, MP3, MP4) marks it "looks
right" or "may be damaged". The SHA-256 goes in the manifest. Results appear in Recovered.html with the way used.

### E6 (L, admin) Carving free space
Scan only the free clusters (from $Bitmap) for file signatures: JPEG, PNG, GIF, BMP, PDF, ZIP and Office, MP4/MOV,
MP3. Each format has a size cap and an end marker or length rule. Duplicates of files already recovered (same hash)
are dropped. Output is `Recovered\Carved\<type>\<n>.<ext>` with "no name, may be partial". The carver core is shared
with the thumbnail carving (roadmap C4). Progress, pause and cancel work as in the backup. This can take hours on a
big drive, so the ETA is shown first.

### E7 Dropped (owner, 2026-11-29)
Recovery stays on its own page; the backup wizard gets no option for it. Recovered files are copied to the new PC like
any other files if the owner wants them there.

### E8 (M) App page and CLI
- **App page Get deleted files back:**
  - Source picker: this PC, or an old drive.
  - The list with status and "how sure".
  - A preview for pictures and text.
  - Select, then Recover to a folder or drive (rule 2 checked live).
  - Progress, pause and cancel.
- **CLI:**
  - `pcporter recover --list [--from <drive>] [--kind pictures] [--json]`
  - `pcporter recover --out E:\ [--from <drive>] [--restore-point <date>] [--kind ...] [--path ...] [--include-disk] [--carve]`
  - Exit codes as elsewhere.

## Testing
- **Parsers:** hand-built FILE records (fixups, attribute list, sparse runs, resident data, bad lengths), change
  journal records of every version, bitmap edges; hostile-input tests with `Bounded`.
- **Logic with fakes:** restore points with files deleted and changed since, the output-on-source refusal,
  quarantine, the manifest.
- **Admin smoke** (extends smoke-move.ps1, on its own VHDs only):
  1. Make an NTFS VHD with known files.
  2. Make a shadow copy of that test volume.
  3. Delete some files and change others.
  4. Then check: the restore point lists them and recovers them byte-exact; the file table lists the deleted ones;
     undelete of an unreused one is byte-exact; carving finds a planted JPEG with no record; the VHD hash is unchanged
     where read-only.
- **Old-drive variant:** the same VHD attached as an old drive (after E0a).

## Order
1. E0 spikes.
2. E1, E2, E3: restore points first. They work on SSDs and give whole files.
3. E8 (page and CLI for restore points).
4. E4, then E5.
5. E6 last.

## Decisions (owner, 2026-11-29)
1. **Old drive's restore points:** attach read-only, always. If Windows hides the restore points then, PCPorter explains
   the risk and the owner can choose read-write for that drive. In that case restore-point recovery runs first and
   disk undelete after.
2. **Carving (E6):** included, built last, opt-in (never on by default), with the time estimate shown before it
   starts.
3. **Order:** E0 to E3 right after the real move test (A3), before the timeline. E4 is built with the timeline (B1, B2),
   and E5 and E6 after that.
4. **Output:** `<backup drive>\PCPorter\Recovered\<date>` by default; another place can be picked each time.
5. **List:** the owner's files by default (documents, pictures, videos, music, Desktop, Downloads); everything else
   one click away.
6. **No option in the move (E7 dropped):** recovery has its own page only.
