# PCPorter Backup and Restore - Design (Phases 5 and 6)

Parent design: [2026-11-26-pcporter-design.md](2026-11-26-pcporter-design.md) sections A, C, O and R1.
Implementation plan: [2026-11-27-backup-restore-plan.md](2026-11-27-backup-restore-plan.md).
Status: approved by the user 2026-11-27 (three parts, after Q&A). No product code yet.

Out of scope: the History report (`History.html`, `src/PCPorter.Forensics/BrowserHistory/`) - another session owns it.

## 1. Decisions (from Q&A, 2026-11-27)
| Topic | Decision |
|---|---|
| Scope | All of section A, delivered in four usable milestones: **M1 Files, M2 Apps, M3 Core settings + undo, M4 Extras** |
| Sources | (a) live old PC through a VSS snapshot; (b) dead PC: its drive in a USB enclosure, read offline (existing `OfflineSource`); (c) **direct restore** from the plugged-in old drive, no intermediate backup folder |
| Restore UX | Review screen (dry-run tree, safe defaults ticked), then **one click**; unattended run; pass/fail report plus a checklist |
| Encryption | **None.** Plain mirrored folder, browsable in Explorer |
| Secrets needed for restore | Wi-Fi XML (key=clear), browser password CSVs, PFX, SSH keys stored **plain** in `secrets\` with an owner-only NTFS ACL (NTFS targets), clearly labelled, and a "delete the secrets folder" step at the end of restore |
| File scope | Whole user profiles with smart excludes, plus extra folders the user adds, plus data on other internal drives; all user-selectable |
| Users | Pair each old user with an existing new-PC account (default: old current user -> new current user). Unpaired: restore into a folder, skip, or create a local account through Windows' own Add-user UI (PCPorter never sees or types a password) |
| Engine | `IMigrationItem` plug-ins + `backup.db` SQLite manifest/journal |
| Add-on 1 | `HOW-TO-RESTORE.txt` + `restore-manual.ps1` in every backup: files + winget only, no undo, Windows PowerShell 5.1-safe |
| Add-on 2 | USMT used only if already installed on the new PC, as an extra settings source; never bundled or required |
| Compression | Dropped (parent doc had optional zstd): folder stays plain |
| File conflicts | Identical: skip. Different: keep both, incoming saved as `name (old PC).ext` |

## 2. Architecture

```
src/PCPorter.Core/Backup/        engine: BackupStore (backup.db), Copier, FileHasher (xxHash3), DriveCheck
src/PCPorter.Migration/          NEW project: IMigrationItem plug-ins, RestoreRunner, quarantine, winget installer,
                                 ITargetSystem (real), IBackupReader (folder / old drive), Migration report model
src/PCPorter.Reports/            Migration.html (shares the HealthReport template conventions)
src/PCPorter.App/Views/          MovePage (wizard: Back up this PC / Back up a dead PC's drive / Restore onto this PC)
src/PCPorter.App/Infrastructure/ BackupCommand, RestoreCommand (replace the Core `backup` stub, add `restore`)
tests/PCPorter.Migration.Tests/  NEW; uses TestKit (OldPcDrive, FakeTargetSystem)
```

Project references: Migration -> Core, Collectors, Security. Reports -> Migration (report model only). App -> all.

### 2.1 Plug-in contract
```csharp
public interface IMigrationItem
{
    string Id { get; }                 // "files", "apps", "wifi", "wallpaper", ...
    string Category { get; }           // Files | Apps | Settings | Checklist
    Milestone Milestone { get; }       // M1..M4 (feature gating while building)
    IEnumerable<PlanEntry> Inventory(BackupContext ctx, CancellationToken ct);
    ItemResult Backup(BackupContext ctx, IReadOnlyList<PlanEntry> selected, CancellationToken ct);
    IEnumerable<RestoreAction> Preview(RestoreContext ctx, CancellationToken ct);   // dry run, no writes
    ActionResult Restore(RestoreContext ctx, RestoreAction action, CancellationToken ct); // returns undo record
    void Undo(RestoreContext ctx, UndoRecord undo, CancellationToken ct);
}
```
- `BackupContext` wraps the existing `ISystemSource` (`LiveSource` read through `VssSnapshotProvider.Map`, or
  `OfflineSource` for a dead PC), the `BackupStore`, the backup folder, `ISignatureChecker`, progress and warnings.
- `RestoreContext` wraps `IBackupReader`, `ITargetSystem`, the user pairing, the run's journal and undo store.
- Items never touch the file system or registry of the new PC directly; everything goes through `ITargetSystem`
  (`WriteFile`, `MoveFile`, `SetRegistryValue`, `ReadRegistryValue`, `RunSigned`, `CreateRestorePoint`, ...).
  `RealTargetSystem` acts on Windows; `FakeTargetSystem` (TestKit) acts on a temp folder and an in-memory registry.
- `IBackupReader`: `FolderBackupReader` (reads a backup folder + `backup.db`) and `OldDriveReader` (runs the same
  Inventory + quarantine rules against an `OfflineSource` on the fly, so a direct restore gets identical filtering).

### 2.2 Backup folder (on the external drive)
Created by the existing `CaseFolder.Create` (cloud and junction guards, private ACL, NotContentIndexed). A `case.db`
with the pre-flight scan sits beside `backup.db`.
```
X:\PCPorter\<PC>_<yyyyMMddTHHmmssZ>_<id>\
  backup.db               manifest, copy journal, quarantine list, restore runs and journals
  case.db                 pre-flight inventory scan (existing ScanRunner)
  files\users\<name>\...  profile mirror
  files\drives\<letter>\  data from other internal drives
  meta\                   sidecars: ACL (SDDL) and ADS, only for files that have them
  apps\apps.json          InstalledApp list + winget ids (existing collector)
  settings\<item>\        exported registry values / config files per settings item
  secrets\                plain secrets, owner-only ACL
  screenshots\            desktop "photo" (M4)
  HOW-TO-RESTORE.txt
  restore-manual.ps1
```

### 2.3 backup.db schema (v1)
```
meta(key, value)                         -- format version, source PC, source mode (live/offline), tool version
users(old_sid, name, profile_path, selected)
entries(id, item_id, rel_path, source_path, kind,       -- file | dir | symlink | junction | hardlink
        size, mtime_utc, attrs, hash_xx3, link_target, hardlink_group,
        has_sidecar, status, error)                     -- status: planned | copied | skipped | failed
quarantine(id, source_path, size, sha256, reason,       -- extension | mz-header | defender
           signature_status, signer, opted_in)
item_payloads(item_id, key, json)        -- per-item backup data (apps, wifi names, settings values)
restore_runs(run_id, started_utc, finished_utc, target_pc, status, restore_point_seq)
restore_actions(run_id, seq, item_id, action_json, status, error, undo_json)  -- status: pending|done|failed|skipped|undone
user_pairs(run_id, old_sid, new_sid, mode)               -- mode: pair | folder | skip
```
Schema version in `PRAGMA user_version`, upgrades like `CaseDb.MigrateTo`. WAL journal mode.

## 3. Backup flow
1. **Pre-flight**: existing scan (apps, health) into `case.db`; per-user sizes, largest folders, cloud-synced folders
   found, target free space, file system, battery. FAT32 target refused; exFAT allowed (warning, sidecars only);
   NTFS recommended. Free space must exceed the estimate + 5%, re-checked during the run.
2. **Selection** (backup review): users, folders, other drives, settings items; quarantine list with opt-in boxes.
3. **Snapshot**: live mode takes one VSS snapshot per source volume (existing provider, journalled cleanup).
   Offline mode reads the drive directly (read-only rules of rescue mode apply).
4. **Copy pipeline**: `FindFirstFileEx` large-fetch enumeration; 4-8 parallel readers, 1-2 writers, 1-4 MB buffers.
   Each file: write `name.partial`, flush, rename, then commit its `entries` row (size, mtime, xxHash3).
   Timestamps and attributes set last. `\\?\` long paths. Symlinks/junctions recorded, never followed. Hard links
   copied once (`hardlink_group`). Sparse files kept sparse on NTFS. OneDrive/cloud placeholders skipped (no
   hydration; recall attributes checked). EFS files copied raw with a certificate-export warning.
5. **Resume and top-up**: a re-run to the same folder skips committed rows whose size + mtime are unchanged, so an
   interrupted backup resumes and a second run is the final delta while the old PC is still used.
6. **Unplug**: write failures with a missing drive pause the run and wait for the same volume serial to return.
7. **Items**: each selected item's `Backup` runs after files (apps.json, settings exports, secrets).
8. **Finish**: optional verify pass (quick: sizes; full: re-hash); write HOW-TO-RESTORE.txt and restore-manual.ps1.

### 3.1 Smart excludes (default, user can untick)
Temp and cache folders (`AppData\Local\Temp`, browser caches, `INetCache`, `CrashDumps`, `D3DSCache`, package
caches), `AppData\Local\Packages\*\LocalCache|TempState`, cloud-synced roots (OneDrive*, Dropbox, Google Drive,
iCloudDrive, Box) and any file with cloud-placeholder attributes, `NTUSER.DAT*` and `UsrClass.dat*` (settings come
from items, not hive copies), antivirus program data, DPAPI-bound app data (listed on the checklist instead).
On other drives: skip `Windows`, `Program Files*`, `ProgramData`, `$Recycle.Bin`, `System Volume Information`,
pagefile/hiberfil/swapfile.

## 4. Keeping malware out (section C)
- **Quarantine at backup time** (and on the fly in `OldDriveReader`): files are **listed, not copied** when
  - extension is executable/script/installer: `.exe .dll .sys .scr .com .cpl .ocx .msi .msp .bat .cmd .ps1 .psm1
    .vbs .vbe .js .jse .wsf .wsh .hta .jar .reg .appx .msix .appxbundle .msixbundle`, or
  - Office macro formats `.docm .xlsm .pptm .dotm .xltm`, or disk images `.iso .img .vhd .vhdx`, or
  - the first two bytes are `MZ` whatever the extension, or
  - a `.lnk` / `.url` whose target is an executable outside a reinstalled app (shortcuts for reinstalled apps are
    recreated in M2 instead).
- Each quarantine row: path, size, SHA-256, reason, Authenticode status + signer (existing `AuthenticodeChecker`).
- **Opt back in**: only rows whose signature is valid; unsigned rows cannot be ticked.
- Archives (`.zip .7z .rar`) are copied; Defender scans inside them on the new PC.
- **Defender pre-scan on the new PC** before any restore: `MpCmdRun.exe -Scan -ScanType 3 -File <backup|old drive>`
  from the newest `%ProgramData%\Microsoft\Windows Defender\Platform\<ver>\` (fallback `%ProgramFiles%\Windows
  Defender\`), path owner and Microsoft signature checked before it runs. Detections are matched back to entries and
  blocked (`reason = defender`). If Defender is not the active AV, the user is told and asked to scan with their AV.

## 5. Restore flow (new PC, elevated)
1. **Open source**: backup folder or old drive. Defender pre-scan (section 4).
2. **Pair users** (section 1). Folder mode restores into `C:\Users\<you>\From old PC\<olduser>\`. "Create a local
   account" opens Windows' own Add-user UI (`ms-settings:otherusers`) and re-lists accounts afterwards.
3. **Review (dry run)**: one tree from every item's `Preview`: Apps (winget / Store / manual vendor link), Files per
   user (size, conflicts), Settings, Checklist-only items. Safe defaults ticked. Package and source agreements shown
   here; the Restore click is the user's acceptance.
4. **Run** (unattended, sleep prevented, Pause/Cancel):
   1. System Restore point (WMI `SystemRestore.CreateRestorePoint`; noted if System Protection is off).
   2. Apps (M2), 3. Files, 4. Settings, including per-app JSON rules after that app installed successfully (M3/M4),
   5. Shortcuts for reinstalled apps.
5. **Journal and undo** (M3; M1 journals files without undo beyond "remove what we added"): each action is a
   `restore_actions` row. Before anything is overwritten (registry value, file), the old value/file goes to
   `%ProgramData%\PCPorter\undo\<run>\` (admin-only ACL via `AppFolders`). Undo replays rows in reverse order.
   Uninstalling apps installed by the run is a separate, optional undo step.
6. **Results**: `Migration.html` (pass/skipped/failed per item with reasons; Retry failed), checklist (default apps
   via `ms-settings:defaultapps`, Start pins, sign-ins for DPAPI-bound apps, cloud folders, licences/deactivation,
   AV vendor link from the existing AV detection), "Did we miss anything?" checker (M4), "delete the secrets folder".

### 5.1 Running winget safely while elevated
- Never start `%LocalAppData%\Microsoft\WindowsApps\winget.exe` (user-writable) from the elevated process.
- Resolve `winget.exe` inside `%ProgramFiles%\WindowsApps\Microsoft.DesktopAppInstaller_<ver>_<arch>__8wekyb3d8bbwe\`
  (newest version), check the folder owner is TrustedInstaller/Administrators/SYSTEM and no user-writable ACE, and
  that the file is Microsoft-signed; run through a `RunSigned` path that re-checks just before start.
- `winget install --id <id> --exact --source <src> --silent --scope machine --accept-package-agreements
  --accept-source-agreements --disable-interactivity` (acceptance comes from the review click). Fall back to no
  `--scope` when the package has no machine installer; per-user packages installed elevated land in the admin's
  profile, so when the elevated user differs from the paired user they go to the checklist instead.
- If App Installer is missing or too old: checklist entry with the Store link.
- **M2 starts with a spike** comparing this with the WinGet COM API (`Microsoft.Management.Deployment`) for machine,
  user and msstore packages from an elevated process; the design is updated with the result.

## 6. Settings items (M3, M4)
M3 (core, automatic, with undo): wallpaper/theme/accent, Explorer options, mouse/keyboard, scaling (warn only),
region/language/keyboards, user fonts, environment variables (merge; PATH appended, never overwritten), mapped drives,
Wi-Fi profiles (`netsh wlan export/add profile`), hosts (merge), power plan, startup apps (only if the app is
installed), non-Microsoft scheduled tasks (disabled until reviewed if unsigned).
M4: per-app settings rules (JSON data, like USMT MigApp: AppData paths + `HKCU\Software\<Vendor>`), printers,
Outlook PST + signatures (never OST), SSH keys, PFX certificates, browser bookmarks and password CSV import flow
(temp CSV in the private staging folder, browser import page, CSV deleted), Steam/game libraries and saves,
taskbar/Start/default apps (checklist + generated layout where Windows allows), cloud accounts list, licences and
deactivation checklist, desktop "photo" side by side, post-restore checker, "before you wipe" checklist, USMT add-on.

## 7. Hard rules (each gets a test)
1. Never write backup output into OneDrive/cloud folders (`CaseLocation` guard on every target path).
2. The old PC is read-only: backup of the fixture drive leaves `OldPcDrive.Fingerprint()` unchanged.
3. Never read SAM, SECURITY or Winlogon `DefaultPassword`; no browser App-Bound Encryption bypass.
4. An elevated process never starts a user-writable `winget.exe`; every started program goes through a signed,
   admin-owned path check.
5. Quarantined files never reach the new PC unless opted in and validly signed.
6. Never copy AV program files or expect DPAPI-wrapped data to work; those become checklist entries.
7. Plaintext secrets only in `secrets\` (owner-only ACL) or the per-run private staging folder, never elsewhere.

## 8. Error handling
- Per-entry and per-item status; nothing is silently dropped. CLI exit codes reuse `ExitCodes`: 0 ok, 1 partial,
  2 failed, 3 bad args, 4 not elevated, 6 cancelled.
- Disk full: pause with a message; the user frees space on the same drive and continues. Unplug: pause until the same volume returns. Locked file outside VSS (offline mode):
  failed row with the reason, offered in Retry.
- Crash mid-run: the journal makes both backup and restore resumable; a restore run left `pending` is offered as
  "Continue" or "Undo" next start.

## 9. Testing
- Unit tests per item against `FakeTargetSystem` and the existing `FakeSystemSource`.
- Tier 3: `OldPcDrive` gains planted edge cases: long paths, ADS, junction loop, hard links, placeholder attributes,
  sparse file, unicode names, a `.jpg` with an MZ header, an EICAR-free fake executable, a >4 GB file to a
  simulated exFAT writer, unplug mid-copy (fault-injecting writer).
- Round trip in `scripts/regress.ps1 -Level fast`: backup fixture drive -> restore into a temp "new PC" via
  `FakeTargetSystem` -> compare hashes, quarantine and journal; then undo -> compare with the pre-restore state.
- Tier 4 (elevated smoke): real VSS backup of a test folder; real Defender pre-scan of a tiny backup.
- Manual: the 15 edge cases of the parent doc on two Win11 VMs, added to `docs/testing/manual-checklist.md`.

## 10. Open risks
- Elevated winget and msstore / user-scope packages (spike at the start of M2).
- `MpCmdRun` location changes with platform updates (resolve newest Platform folder; signature check).
- exFAT targets lose ACL/ADS fidelity (sidecars only; NTFS recommended).
- System Protection disabled on the new PC means no restore point; the journal undo still works.
- Offline (dead-PC) backups cannot use VSS; locked files are not an issue there, but dirty/hibernated volumes are
  (existing `VolumeSafety.Check` refuses or warns).
