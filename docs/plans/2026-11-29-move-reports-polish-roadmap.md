# Roadmap: finish the move, the remaining reports, and the polish (2026-11-29)

Covers sections 1 (move to my new PC), 5 (forensic reports) and 6 (polish) of the design
(`2026-11-26-pcporter-design.md`). Each milestone ends in something the owner can use, gets its own detailed
task plan (test-first, bite-sized) before it starts, and is committed locally; nothing is pushed until asked.
Sizes: S = under a day of work, M = a few days, L = a week or more.

## Where things stand
| Area | Built | Missing |
|---|---|---|
| 1. Move | Backup engine (VSS, resume, unplug and full-drive pause, verify, top-up), all backup and restore items, apps through winget, undo, reports and checklists, GUI wizards, CLI, test mode. Fast tests green; 2 of 3 elevated smoke runs done, their findings fixed. | Unplug during the finishing step; a green elevated smoke run; the release run and package; a real move on a VM or the new PC; Smart App Control check. |
| 5. Reports | History.html (all browsers, deleted rows), Thumbnails.html (thumbcache, search index, restore points, date windows), the health and security scan (readiness, persistence, posture, antivirus). | Timeline.html and its sources, compromise verdict, USB / network / screen time / download origin reports, thumbnail extras (EXIF, map, near-duplicates, carving), old vs new comparison, the report clarity list (improvement plan P1). |
| 6. Polish | Fluent app, logging, crash window, CLI, About, single instance, taskbar progress, Narrator milestones. | App clarity list (P1), help file / copy diagnostics, update check, first-run notice, toast, report accessibility, compatibility items, distribution. |

## Milestone A - finish the move (release 0.2)  [section 1]
A1 (S) **Unplug in the finishing step pauses instead of crashing.** BackupRun's finishing (opted-in copies, folder
times, final commit) and verify phases treat "the backup drive is gone" (IOException or SQLite I/O error while the
target is missing) as a TargetGone pause; Continue reopens backup.db and runs the finishing step again (it is safe to
repeat). Test: a fake writer whose drive vanishes during FinishFolders and during verify.
Done when: both tests pass, and the CLI and GUI show "Plug the drive back in" instead of an error.

A2 (S) **Third elevated smoke run green**, then `regress.ps1 -Level release` and `package.ps1` (the tested-build gate
accepts the zip).

A3 (M, owner + me) **Real move on a VM or the new PC** with `docs/testing/move-checklist.md`, including spike 0.7
(Smart App Control). Every finding becomes a test first, then a fix.

A4 **Signing: not pursued** (owner, 2026-11-29). The EXE stays unsigned. If Smart App Control blocks it on the new PC,
the manual path (section 9 of the move plan) covers the restore; A3 confirms that path works.

A5 (M, optional) **Restore assistant**: a small always-on-top checklist window for the manual steps (sign-ins,
default apps, Start pins) that ticks items off as the "Did we miss anything?" check sees them done.

## Milestone B - Timeline.html  [section 5]
B1 (M) **Event model and report.** One row per event: time (UTC), source, artifact, user, action, subject, detail,
how sure ("proves it ran" / "proves it existed"). Duplicates within 2 s merged. The report reuses report-kit.js (the
existing virtual table and filters): a day histogram that filters the table, filters by date, user, category and
"how sure", free-text search, and a **coverage panel** (earliest date per source, gaps where logs rolled over).
Works live, from an old drive, and from a backup.

B2 (M) **First sources, built-in APIs only** (no new packages): event logs through `EventLogReader`, which also reads
.evtx files from an old drive (boot and shutdown, sign-in and lock, installs, crashes, Windows Update, Defender,
USB and Plug and Play, Wi-Fi, Task Scheduler, PowerShell, Remote Desktop); registry through the offline hive reader
already used by the health scan (UserAssist, BAM, RecentDocs, RunMRU, TypedPaths, Shimcache); Recycle Bin; LNK files
and Jump Lists; PSReadLine history.

B3 (M) **Program and usage sources:** Prefetch (Windows 10/11 compressed format), Amcache, SRUM (the ESE reader is
already in Forensics/Ese), ActivitiesCache.db, ShellBags.

B4 **File system history** moved to milestone E (item E4): the same $MFT and $UsnJrnl parsers list deleted files and
feed the timeline.

Every parser: hostile-input tests (truncated, corrupt, huge) with `Bounded`, timestamp converter tests, fixtures made
by us; reads never change the source (hash before and after).

## Milestone C - reports built on the timeline  [section 5]
C1 (M) **"Was my old PC compromised?" verdict**, added to the existing health and security report: cleared logs
(1102, 104), clock changes (4616), new or newly-admin accounts (4720, 4732), bursts of failed sign-ins (4625), new
services (7045), Defender detections, unsigned startup items, suspicious PowerShell. Each finding: what we found,
what to do, why it is here, how sure. (Sigma rules, Hayabusa and YARA stay out: large, and the rules above cover the
common cases.)

C2 (M) **USB devices** (first and last connected, volume name and serial, files opened from it through LNK and Jump
List serials), **networks** (Wi-Fi first and last connected, data per app per network from SRUM, Remote Desktop in
and out), **screen time** (hours per app per day from SRUM, UserAssist and Prefetch). Sections of Timeline.html, not
separate files, so there is one place to look.

C3 (S) **Where each download came from:** Zone.Identifier (HostUrl, ReferrerUrl) joined to the browser download
records, shown in History.html.

C4 (M) **Thumbnail extras:** EXIF (camera, date taken, GPS) through MetadataExtractor; an offline world map (Leaflet
with public-domain Natural Earth outlines, no tile downloads); dHash to match thumbnails to originals and find
near-duplicates; carving JPEG/PNG/BMP from free space inside the cache files.

C5 (M) **Old vs new comparison:** a scan of each PC side by side (apps, settings, health) and the readiness score.

C6 (M) **Report clarity** (improvement plan P1, reports part): health banner "N to fix now / N to check / N unusual",
"Check this" vs "FYI", what we found / what to do / why on every row, folded OK rows, plain top sentence on History and
Thumbnails, one vocabulary, print styles.

Later (not in this roadmap): the workbench (search across everything, tags, saved filters), daily story journal,
activity calendar.

## Milestone E - restore points and deleted files  [sections 1 and 5]
Full plan: `2026-11-29-restore-points-and-deleted-files.md`.
- E0: spikes.
- E1: restore point inventory.
- E2: what changed since each restore point.
- E3: recover from restore points.
- E4: deleted files from the file table (was B4).
- E5: undelete from the disk.
- E6: carving free space.
- E7: dropped (recovery stays on its own page).
- E8: the app page and the CLI.

## Milestone F - backup speed  [section 1]
Full plan: `2026-11-30-backup-speed.md`. Measured on the owner's USB hard drive: 13 small files/s today. Expected
8-11x from F1-F4 and about 130x for small files with packing (F5).
- F1: one volume flush per batch.
- F2: one open per file.
- F3: writers sized from a short measurement.
- F4: sidecars into backup.db.
- F5: small files packed into zip packs.
- F6: verify that reads the drive.
- F7: an honest time estimate.
- F8: measurement and the release gate.

## Milestone D - polish  [section 6]
D1 (M) **App clarity** (P1, app part): "Start here" (which PC is this, what order), one save folder shared by all
pages, rough time on progress, "Next step" after each run, "My old PC won't start" on Home, the pages laid out alike,
keyboard focus and announcements when a job starts and ends.

D2 (S) **Help file and diagnostics:** "Make a help file" on About: version, Windows build, counts and redacted logs
only, into a zip the owner can look at before sending; "Open log folder".

D3 (S) **First-run notice** (everything stays on this PC, no telemetry, what admin rights are for) and a **toast**
when a long job finishes while PCPorter is minimized.

D4 (M) **Report accessibility:** the virtual table as one ARIA grid, "Show as a table" for every chart, High Contrast
styles, 3:1 control borders, reduced motion, focus after navigation.

D5 (M) **Compatibility:** user folders from the registry (OneDrive folder backup, localized names), system drive and
search index location from Windows instead of `C:`, Defender status through Security Center when another antivirus is
in charge, an ARM64 build, a test run on a real Windows 10 PC.

D6 (S) **Distribution:** version in the zip name, plain release notes, a one-page START-HERE guide with
screenshots, and "Check for updates" on About (GitHub Releases; only once releases are public).

Left out on purpose: command palette, in-app report viewer (the reports open in the browser, which already works),
localization.

## Order (decided 2026-11-29)
1. A1 (done), A2 (move smoke green 2026-11-30; release level next), then F1 to F4 (backup speed, the owner is waiting on it).
2. A3 with the owner.
3. E0 to E3: restore-point recovery, while the old PC and its restore points still exist.
4. B1, B2 with E4, then C1: the timeline, the deleted files it shares a parser with, and the compromise verdict.
5. D1, D2, D3 alongside (small, visible).
6. B3, C2, C3, then E5, E6, E8 (the restore-point part of E8 comes with E3), C4, C5, C6, D4, D5, D6.

## Decisions (owner, 2026-11-29)
1. Finish the move first.
2. Timeline sources: built-in Windows APIs only (no new packages to vet).
3. Signing: not pursued (A4).
4. Milestone E: see its plan (read-only old drives, carving opt-in and last, E0 to E3 before the timeline).
