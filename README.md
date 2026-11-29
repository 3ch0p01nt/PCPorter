# PCPorter

A Windows tool for moving to a new PC: it checks the old PC first, so you know what to bring over and what to leave
behind. One self-contained EXE (C# / .NET 10, WPF). Everything stays on the PC: no telemetry, no cloud.

## What works today
- **Move to my new PC** (backup and restore): back up the old PC (or an old PC's drive, or a disk image of it) to a USB
  drive (NTFS or exFAT; FAT32 is refused), then restore onto the new PC: files with their dates, apps through winget,
  per-app data, Windows settings, Wi-Fi, printers, browsers' bookmarks and guided password import, with a review
  before anything is written, a restore point, undo, a checklist for what cannot move, "Did we miss anything?" and a
  before-you-wipe page. The backup only reads the old PC (a VSS snapshot when it runs); programs, scripts and macro
  files are kept out unless you opt them in; secrets (Wi-Fi keys, certificates, SSH keys, password exports) go only
  to the backup's `secrets` folder, which you delete at the end. `HOW-TO-RESTORE.txt` in every backup explains the
  manual path for a new PC where PCPorter cannot run (Smart App Control).

The checks below are read-only: nothing on the scanned PC is changed.

- **Health and security check** (`HealthReport.html`): antivirus, 21 Windows security settings, programs that start
  automatically (Authenticode-checked, with severity rules), installed apps with where to reinstall them (winget
  matching), disk, battery and crash health.
- **Dead-PC rescue:** scan an old PC's Windows drive connected to another PC, without booting it.
- **Images viewed** (`Thumbnails.html`): Explorer's thumbnail cache (including pictures whose originals were deleted),
  browser caches, screenshots and recently opened images, in an offline gallery.
- **Web history** (`History.html`): visits, searches, downloads, bookmarks, open tabs and form entries from
  Chromium browsers (Chrome, Edge, Brave, Opera, Vivaldi), Firefox and Internet Explorer / legacy Edge, including
  deleted visits recovered from the history files' free space and older visits from existing restore points
  (administrator). Saved passwords, cookies and payment cards are never read. Works on this PC or another PC's drive.
- Command line: `PCPorter.exe scan --out E:\`, `PCPorter.exe thumbs --out E:\`, `PCPorter.exe history --out E:\`
  (`--offline D:\`, `--all-users`, `--json`), `PCPorter.exe selftest`. PCPorter.exe is a windowed program, so
  PowerShell does not wait for it: pipe it to `Out-String` to wait and see its output, then read the exit code, e.g.
  `.\PCPorter.exe scan --out E:\ | Out-String` then `$LASTEXITCODE` (0 ok, 1 partial, 2 failed, 3 bad arguments or a
  refused save folder, 4 not elevated, 5 findings with `--fail-on`, 6 cancelled).
- Move commands: `PCPorter.exe backup --out E:\ [--offline D:\] [--users a,b] [--no-secrets] [--verify quick|full]`,
  `PCPorter.exe restore --from E:\PCPorter\<backup> [--plan-only] [--own-scan]`, `PCPorter.exe verify --from ...
  [--mode quick|full]`, `PCPorter.exe undo --run <id> [--from ...]` (all with `--json`). Start with
  `restore --plan-only`: it prints what the restore would do and writes nothing.

Not built yet: activity timeline and saved-password reports. See
[docs/plans/2026-11-26-pcporter-design.md](docs/plans/2026-11-26-pcporter-design.md) for the full design and
[tasks/todo.md](tasks/todo.md) for progress.

## Build
Needs the .NET 10 SDK on Windows.

```powershell
dotnet build
.\scripts\regress.ps1                 # unit, golden-file and fixture tests (no admin needed)
```

Release (PowerShell 7):

```powershell
.\scripts\regress.ps1 -Level release  # publishes to C:\PCPorter-dist\PCPorter and smoke-tests that EXE (one-time setup:
                                      # scripts\regress\install-smoke-task.ps1 as administrator)
.\scripts\package.ps1                 # zips the dist folder (does not publish)
```

`package.ps1` only zips a build that passed the smoke run: the dist folder must hold exactly the published files,
and `C:\PCPorterCases\regress\smoke-last.json` must say ok, be newer than the EXE and record the same EXE SHA-256.
Otherwise it refuses. `-Publish` publishes first, but that build is untested and is zipped only with
`-AllowUntested`. Builds are stamped `<Version>+<commit date>.<short commit hash>` (for example
`0.2.0+20261129.a2a3a2f`; `.dirty` with uncommitted changes), from `Directory.Build.props`.

`-Level release` also runs the performance re-check (`Category=Perf`: 100,000 small files and 10 GB through the real
copier in `%TEMP%`, about 25 minutes; `-SkipElevated` leaves out only the elevated tier 4). The move's elevated smoke
run is separate and by hand, in an administrator PowerShell 7: `scripts\regress\smoke-move.ps1` (virtual NTFS, exFAT,
FAT32, full and read-only drives; see `docs/testing/smoke-list.md`). The real move is
`docs/testing/move-checklist.md`.

Run `PCPorter.exe` as administrator to scan the PC it runs on. Results are written only to the folder you pick;
cloud-synced folders (OneDrive, Dropbox, Google Drive) are refused because reports contain private data.

## Safety rules the code follows
- Scans only read. They never read the SAM or SECURITY hives or saved Windows logon passwords.
- No bypass of browser password encryption.
- Secrets that show up in command lines are masked in every report and log.
- A backup never writes to the old PC or its drive, and never goes to a cloud folder (nor, for the running PC, onto its own Windows drive).
- A restore writes nothing before the review is confirmed (`--plan-only` writes nothing at all); registry changes go
  only to the signed-in user and a short list of machine keys; everything it changes can be undone.
- Programs, scripts and macro files from the old PC are kept out of a restore unless you opt them in (and they are
  validly signed); secrets stay in the backup's `secrets` folder.

## License
MIT. `tests/PCPorter.Collectors.Tests/Apps/TestData/winget-normalization` comes from
[microsoft/winget-cli](https://github.com/microsoft/winget-cli) (MIT); see the NOTICE file there.
