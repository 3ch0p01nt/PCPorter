# Backup and Restore Implementation Plan

> **For Claude:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Make "Move to my new PC" work end to end: back up an old PC (live or dead drive) to a plain folder on an
external drive, and rebuild the new PC from it (or straight from the old drive) without carrying malware over.

**Architecture:** A resumable copier and SQLite `backup.db` journal in `PCPorter.Core/Backup`, item plug-ins
(`IMigrationItem`) in a new `PCPorter.Migration` project, all new-PC writes through `ITargetSystem` so the whole
restore runs against a fake in tests. Design: [2026-11-27-backup-restore-design.md](2026-11-27-backup-restore-design.md).

**Tech Stack:** C# / .NET 10 (`net10.0-windows10.0.19041.0`), WPF-UI, Microsoft.Data.Sqlite 11, System.IO.Hashing 11
(XxHash3), System.CommandLine 3, xUnit 2.9, existing TestKit (`OldPcDrive`, `FakeSystemSource`).

**Ground rules for every task**
- TDD: failing test first, watch it fail, minimal code, watch it pass, commit.
- `TreatWarningsAsErrors` is on; a task is done only when `dotnet build PCPorter.slnx` has 0 warnings.
- Any text with a backslash (C# strings, paths in docs) is written with the Edit/Write tools, never sed/heredoc
  (`tasks/lessons.md`, four incidents). Prefer `Path.Combine` over literal backslashes in code.
- Hard rules from design section 7 are tests, not comments.
- Regression gate at the end of each milestone: `pwsh scripts/regress.ps1 -Level fast` passes.
- Commit messages end with the session's Co-Authored-By line. Do not push.

---

## Milestone M1 - Files (usable on its own)

### Task 1: Create the Migration project and test project

**Files:**
- Create: `src/PCPorter.Migration/PCPorter.Migration.csproj`
- Create: `tests/PCPorter.Migration.Tests/PCPorter.Migration.Tests.csproj`
- Modify: `PCPorter.slnx` (add both under `/src/` and `/tests/`)

**Step 1:** `src/PCPorter.Migration/PCPorter.Migration.csproj`
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Data.Sqlite" Version="11.0.0" />
    <PackageReference Include="System.IO.Hashing" Version="11.0.0" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\PCPorter.Core\PCPorter.Core.csproj" />
    <ProjectReference Include="..\PCPorter.Collectors\PCPorter.Collectors.csproj" />
    <ProjectReference Include="..\PCPorter.Security\PCPorter.Security.csproj" />
  </ItemGroup>
</Project>
```
**Step 2:** Test project: copy `tests/PCPorter.Core.Tests/PCPorter.Core.Tests.csproj`, replace the project reference
with `..\..\src\PCPorter.Migration\PCPorter.Migration.csproj` and `..\PCPorter.TestKit\PCPorter.TestKit.csproj`.
Add one placeholder test `ProjectLoads` asserting `typeof(PCPorter.Migration.MigrationIds).Assembly` is not null and
a `src/PCPorter.Migration/MigrationIds.cs` with `public static class MigrationIds { public const string Files = "files"; }`.

**Step 3:** Run `dotnet restore PCPorter.slnx --force-evaluate` (lock files), then
`dotnet test tests/PCPorter.Migration.Tests` -> 1 passed.

**Step 4:** Commit `build: add PCPorter.Migration project and tests`.

### Task 2: FileHasher (streaming xxHash3)

**Files:** Create `src/PCPorter.Core/Backup/FileHasher.cs`; Test `tests/PCPorter.Core.Tests/Backup/FileHasherTests.cs`.
Add `System.IO.Hashing` 11.0.0 to `PCPorter.Core.csproj`.

**Step 1: failing tests**
```csharp
public class FileHasherTests
{
    [Fact] public void Same_bytes_same_hash_different_bytes_different_hash()
    {
        var a = FileHasher.Hash(new MemoryStream([1, 2, 3]));
        var b = FileHasher.Hash(new MemoryStream([1, 2, 3]));
        var c = FileHasher.Hash(new MemoryStream([1, 2, 4]));
        Assert.Equal(a, b); Assert.NotEqual(a, c);
        Assert.Equal(16, a.Length);           // 64-bit as lowercase hex
    }
    [Fact] public void Copy_and_hash_in_one_pass_writes_identical_bytes()
    {
        var src = new byte[3 * 1024 * 1024 + 17]; Random.Shared.NextBytes(src);
        var dst = new MemoryStream();
        var h = FileHasher.CopyAndHash(new MemoryStream(src), dst, bufferSize: 1 << 20, CancellationToken.None);
        Assert.Equal(src, dst.ToArray());
        Assert.Equal(FileHasher.Hash(new MemoryStream(src)), h);
    }
}
```
**Step 2:** `dotnet test tests/PCPorter.Core.Tests --filter FileHasherTests` -> FAIL (type missing).

**Step 3: implementation**
```csharp
using System.IO.Hashing;
namespace PCPorter.Core.Backup;

public static class FileHasher
{
    public static string Hash(Stream s) { var h = new XxHash3(); h.Append(s); return Convert.ToHexStringLower(h.GetCurrentHash()); }

    public static string CopyAndHash(Stream from, Stream to, int bufferSize, CancellationToken ct)
    {
        var h = new XxHash3(); var buf = new byte[bufferSize]; int n;
        while ((n = from.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); h.Append(buf.AsSpan(0, n)); to.Write(buf, 0, n); }
        return Convert.ToHexStringLower(h.GetCurrentHash());
    }
}
```
**Step 4:** tests pass. **Step 5:** commit `feat(backup): streaming xxHash3 file hasher`.

### Task 3: BackupStore (backup.db schema v1)

**Files:** Create `src/PCPorter.Core/Backup/BackupStore.cs`, `src/PCPorter.Core/Backup/BackupRecords.cs`;
Test `tests/PCPorter.Core.Tests/Backup/BackupStoreTests.cs`.

Follow `CaseDb.Open` exactly (no pooling, WAL, `PRAGMA user_version`, all-or-nothing create, `BackupTooNewException`).
Schema = design section 2.3. Records:
```csharp
public enum EntryKind { File, Dir, Symlink, Junction, HardLink }
public enum EntryStatus { Planned, Copied, Skipped, Failed }
public sealed record BackupEntry(long Id, string ItemId, string RelPath, string SourcePath, EntryKind Kind, long Size,
    DateTime MtimeUtc, FileAttributes Attrs, string? HashXx3, string? LinkTarget, string? HardLinkGroup,
    bool HasSidecar, EntryStatus Status, string? Error);
public sealed record QuarantineRow(string SourcePath, long Size, string Sha256, string Reason,
    string SignatureStatus, string? Signer, bool OptedIn);
```
API: `Open(path)`, `SetMeta/GetMeta`, `UpsertPlanned(IEnumerable<BackupEntry>)` (key: item_id + rel_path),
`MarkCopied(id, hash, size, mtime)`, `MarkFailed(id, error)`, `Entries(itemId?, status?)`,
`IsUnchangedCopied(itemId, relPath, size, mtime)`, `AddQuarantine`, `Quarantine()`, `SetOptIn(path, bool)`,
`SavePayload(itemId, key, json)` / `Payload(itemId, key)`, `RunInTransaction`.

**Tests (write first):** fresh file has `user_version` 1 and all 8 tables; a newer `user_version` throws
`BackupTooNewException`; `UpsertPlanned` twice keeps one row per (item, rel_path) and preserves `Copied` status when
size+mtime unchanged but resets to `Planned` when they changed; quarantine round-trip; dispose releases the file
(`File.Move` succeeds right after).
Run -> fail -> implement -> pass -> commit `feat(backup): backup.db store with resume-aware upserts`.

### Task 4: Target drive check

**Files:** Create `src/PCPorter.Core/Backup/DriveCheck.cs`; Test `tests/PCPorter.Core.Tests/Backup/DriveCheckTests.cs`.
```csharp
public sealed record DriveFacts(string Root, string FileSystem, long FreeBytes, bool IsRemovable, bool OnBattery);
public sealed record DriveVerdict(bool Allowed, IReadOnlyList<string> Warnings, string? Refusal);
public static class DriveCheck
{
    public static DriveVerdict Evaluate(DriveFacts f, long estimateBytes);   // pure: testable
    public static DriveFacts Read(string root);                              // DriveInfo + SystemInformation.PowerStatus-free WMI Win32_Battery
}
```
Rules (one test each): FAT32 refused; exFAT allowed + warning about permissions/ADS; NTFS no FS warning; free <
estimate*1.05 refused with both numbers in GB; on battery warns. `CaseLocation.Check` is applied by the caller.
Commit `feat(backup): target drive checks`.

### Task 5: Quarantine classifier

**Files:** Create `src/PCPorter.Migration/Quarantine/QuarantineRules.cs`;
Test `tests/PCPorter.Migration.Tests/Quarantine/QuarantineRulesTests.cs`.
```csharp
public enum QuarantineReason { None, Extension, MzHeader, Shortcut, Defender }
public static class QuarantineRules
{
    public static readonly FrozenSet<string> Extensions; // design section 4 list, case-insensitive
    public static QuarantineReason Classify(string path, ReadOnlySpan<byte> firstBytes, Func<string, string?>? shortcutTarget = null);
    public static bool CanOptIn(SignatureInfo sig);      // only SignatureStatus valid (embedded or catalog)
}
```
Tests (theory rows): `.EXE`, `.ps1`, `.docm`, `.iso`, `.msix` -> Extension; `photo.jpg` starting `MZ` -> MzHeader;
`photo.jpg` normal JPEG header -> None; `.zip` -> None; `.lnk` to `C:\Tools\x.exe` -> Shortcut; `.lnk` to a `.docx`
-> None; unsigned/invalid signature -> `CanOptIn` false; valid -> true.
Commit `feat(migration): quarantine rules`.

### Task 6: Exclusion rules (smart excludes)

**Files:** Create `src/PCPorter.Migration/Files/ExcludeRules.cs`; Test `.../Files/ExcludeRulesTests.cs`.
`ExcludeRules.Default` + `bool IsExcluded(string relPathInProfile, FileAttributes attrs, out string reason)` and
`IsExcludedOnDataDrive(relPathOnDrive, ...)`. Placeholder detection: `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS (0x400000)`,
`RECALL_ON_OPEN (0x40000)`, `OFFLINE`. Cloud roots by segment name, reusing the same names as
`PCPorter.Core.Case.CaseLocation` (extract its name list to a shared `CloudFolderNames` in Core first; keep
`CaseLocation` tests green). Tests: every folder in design section 3.1 excluded; `Documents\a.txt` kept; placeholder
attribute excluded with reason "cloud placeholder"; `NTUSER.DAT` excluded.
Commit `feat(migration): smart exclude rules`.

### Task 7: Copier (single file, .partial -> rename, timestamps last)

**Files:** Create `src/PCPorter.Core/Backup/Copier.cs`, `src/PCPorter.Core/Backup/IFileWriter.cs`;
Test `tests/PCPorter.Core.Tests/Backup/CopierTests.cs`.
```csharp
public interface IFileWriter      // real one wraps FileStream; tests inject faults (unplug, disk full)
{
    Stream CreatePartial(string finalPath);   // finalPath + ".partial", FileMode.Create, WriteThrough off, Flush(true) on close
    void Commit(string finalPath);            // rename .partial -> final (replace)
    void SetTimesAndAttributes(string path, DateTime mtimeUtc, DateTime ctimeUtc, FileAttributes attrs);
}
public sealed class Copier(IFileWriter writer, int bufferSize = 1 << 20)
{
    public CopyResult CopyOne(Func<Stream> openSource, string finalPath, DateTime mtimeUtc, DateTime ctimeUtc,
                              FileAttributes attrs, CancellationToken ct);  // returns hash + size or a classified failure
}
public enum CopyFailure { None, SourceLocked, TargetGone, DiskFull, Other }
```
Paths go through a `LongPath.Prefix` helper (`\\?\` for absolute paths over 240 chars) - test with a 300-char path.
Tests: content + times equal after copy; no `.partial` left on success; on injected `IOException` with HResult
`0x80070070` -> `DiskFull` and `.partial` removed; on `DirectoryNotFoundException` for the drive root -> `TargetGone`.
Commit `feat(backup): copier with partial files and classified failures`.

### Task 8: Backup pipeline (enumerate, plan, parallel copy, resume)

**Files:** Create `src/PCPorter.Migration/Files/FilesItem.cs` (the first `IMigrationItem`),
`src/PCPorter.Migration/IMigrationItem.cs`, `src/PCPorter.Migration/BackupContext.cs`,
`src/PCPorter.Migration/BackupRunner.cs`; Test `tests/PCPorter.Migration.Tests/Files/FilesBackupTests.cs`.

- `IMigrationItem` exactly as design section 2.1 (Preview/Restore/Undo may throw `NotSupportedException` until Task 12).
- `FilesItem.Inventory`: for each selected user profile (`ISystemSource.Users`) and extra folder, enumerate with
  `SourceFiles.Files/Folders` (inside `SourceFiles.Confine(source.ReadRoot)`), apply `ExcludeRules`, classify with
  `QuarantineRules` (reads first 2 bytes via `SourceFiles.OpenRead`), record links (`ReparsePoint`) as
  Symlink/Junction without following, group hard links by file id (`FileIdentity.Identity`).
  Rel paths: `files/users/<UserName>/...`, `files/drives/<Letter>/...`.
- `BackupRunner.Run(BackupContext, items, ct)`: `UpsertPlanned`; channel of planned rows; N readers
  (`Math.Clamp(Environment.ProcessorCount, 4, 8)`), 1 writer per target volume; skip rows `IsUnchangedCopied`;
  on `TargetGone` pause: raise `Paused` event and poll every 2 s for the same volume serial, then continue;
  on `DiskFull` pause with free/needed numbers; other failures -> `MarkFailed`, continue.
- Live sources map paths through `ISnapshot.Map`; offline sources read directly.

Tests (use `OldPcDrive.Create()` + `FakeSystemSource`/`OfflineSource` over it, writing to a temp backup folder):
1. Backup copies Documents files byte-identical; `backup.db` rows `Copied` with hashes.
2. A planted `.exe` and an MZ `.jpg` appear only in `quarantine`, not under `files\`.
3. Excluded `AppData\Local\Temp` file absent.
4. Second run copies 0 files (all unchanged); touching one file re-copies exactly that one.
5. Fault-injecting writer throws `TargetGone` on file 3, then recovers: run completes, all rows `Copied`, Paused fired once.
6. **Hard rule 2:** `OldPcDrive.Fingerprint()` identical before and after.
7. **Hard rule 1:** a target under a folder named `OneDrive` is refused before any write.
Commit `feat(migration): files backup pipeline with resume and pause`.

### Task 9: Edge-case fixtures on OldPcDrive

**Files:** Modify `tests/PCPorter.TestKit/OldPcDrive.cs` (add an `AddBackupEdgeCases()` method, not in `Create()`,
so existing golden tests stay unchanged); Test `tests/PCPorter.Migration.Tests/Files/EdgeCaseTests.cs`.
Plant: 300-char path, file with `Zone.Identifier` ADS, junction loop (`Documents\loop -> Documents`), two hard links
to one file, file with placeholder attributes, sparse file (`FSCTL_SET_SPARSE`), unicode names (`resume (é).docx`,
emoji-free CJK name). Tests: long path copied; ADS recorded in `meta\` sidecar and `has_sidecar = 1`; junction
recorded, not followed (enumeration terminates); hard links -> one copy + `hardlink_group`; placeholder skipped;
sparse file copied and still sparse on NTFS (skip assert on non-NTFS temp). Commit `test(migration): backup edge cases`.

### Task 10: Metadata sidecars (ACL + ADS)

**Files:** Create `src/PCPorter.Core/Backup/Sidecars.cs`; Test `tests/PCPorter.Core.Tests/Backup/SidecarTests.cs`.
Read ADS with `FindFirstStreamW`/`FindNextStreamW` (P/Invoke via `DllImport`, as elsewhere in the repo), ACL with
`FileSystemAclExtensions.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | Owner)`.
Write `meta/<relpath>.json` `{ "sddl": "...", "streams": [ { "name": "Zone.Identifier", "base64": "..." } ] }`
only when a file has non-inherited ACEs or named streams. Streams larger than 1 MB: recorded name + size only.
Tests: Zone.Identifier round-trips; plain file produces no sidecar. Commit `feat(backup): ACL and ADS sidecars`.

### Task 11: ITargetSystem + FakeTargetSystem

**Files:** Create `src/PCPorter.Migration/Target/ITargetSystem.cs`, `src/PCPorter.Migration/Target/RealTargetSystem.cs`,
`tests/PCPorter.TestKit/FakeTargetSystem.cs`; Test `tests/PCPorter.Migration.Tests/Target/FakeTargetSystemTests.cs`.
```csharp
public interface ITargetSystem
{
    string MapUserPath(string newUserSid, string relInsideProfile);   // fake: <temp>\Users\<name>\...
    bool FileExists(string path); string? FileHash(string path);
    void WriteFile(string path, Stream content, DateTime mtimeUtc, FileAttributes attrs);
    void MoveToUndo(string path, string undoPath); void DeleteFile(string path);
    object? ReadRegistryValue(string key, string name); void SetRegistryValue(string key, string name, object? value, RegistryValueKind kind);
    ProcessResult RunSigned(string exePath, string args, TimeSpan timeout);   // real: signature + owner check first
    int? CreateRestorePoint(string description);
    IReadOnlyList<TargetUser> Users { get; }
}
```
`RealTargetSystem.RunSigned` refuses any path whose folder grants write to Users/Authenticated Users/Everyone/the
current user, or whose signature is not Microsoft-valid (uses `AuthenticodeChecker`). Test that rule with a temp
exe path in `%TEMP%` (refused) - **hard rule 4**. Commit `feat(migration): target system abstraction`.

### Task 12: IBackupReader + files restore with user pairing and conflicts

**Files:** Create `src/PCPorter.Migration/Readers/IBackupReader.cs`, `FolderBackupReader.cs`, `OldDriveReader.cs`,
`src/PCPorter.Migration/Restore/UserPairing.cs`, `src/PCPorter.Migration/Restore/RestoreRunner.cs`,
`src/PCPorter.Migration/RestoreContext.cs`; implement `FilesItem.Preview/Restore/Undo`;
Test `tests/PCPorter.Migration.Tests/Restore/FilesRestoreTests.cs`.

- `UserPairing.Default(oldUsers, newUsers, currentNewSid, oldCurrentSid)`: old current -> new current, others
  unpaired (`mode = folder` default restores to `<new current profile>\From old PC\<olduser>\`).
- Conflict rule: target missing -> write; same hash -> skip; different -> write as `name (old PC).ext`
  (and `name (old PC 2).ext` if that exists).
- `RestoreRunner`: new `restore_runs` row; every action a `restore_actions` row written `pending` before it runs and
  updated after (crash-safe); unfinished run detected on open (`HasUnfinishedRun`).
- `OldDriveReader` reuses `FilesItem.Inventory` + quarantine on an `OfflineSource` instead of reading `backup.db`.
- M1 undo for files = delete files the run created (no overwrites happen in M1 because of keep-both).

Tests: round trip OldPcDrive -> backup -> restore into `FakeTargetSystem` -> every non-quarantined file present with
the right hash under the paired user; conflict cases (3 tests); folder mode for an unpaired user; quarantined file
absent (**hard rule 5**); direct `OldDriveReader` restore gives the same file set as the folder route; a run killed
after 5 actions resumes and finishes without duplicates; undo removes created files only.
Commit `feat(migration): files restore, user pairing, conflicts, resumable runs`.

### Task 13: Defender pre-scan

**Files:** Create `src/PCPorter.Migration/Scan/DefenderScan.cs`; Test `.../Scan/DefenderScanTests.cs`.
`MpCmdRunLocator.Find(Func<string, IEnumerable<string>> listDirs)` picks the newest
`%ProgramData%\Microsoft\Windows Defender\Platform\<version>\MpCmdRun.exe` (version compare, not string), fallback
`%ProgramFiles%\Windows Defender\MpCmdRun.exe`. Runs via `ITargetSystem.RunSigned` with
`-Scan -ScanType 3 -File "<path>" -DisableRemediation`. Parse detections from the output lines
(`Threat ... file:<path>`) and from `MSFT_MpThreatDetection` via `IWmiClient` (more reliable); map back to entries,
add quarantine rows `reason = defender`. Defender not active (existing AV detection) -> result `NotAvailable` with a
message. Tests: locator picks `4.18.25010.11` over `4.18.9.0`; parser on recorded sample output with one detection;
detection blocks that entry in restore. Commit `feat(migration): Defender pre-scan of the backup`.

### Task 14: HOW-TO-RESTORE.txt and restore-manual.ps1

**Files:** Create `src/PCPorter.Migration/Manual/ManualRestoreWriter.cs`, template resources
`src/PCPorter.Migration/Manual/HOW-TO-RESTORE.txt`, `restore-manual.ps1` (EmbeddedResource);
Test `.../Manual/ManualRestoreTests.cs`.
Script: param `-TargetUser` (defaults to `$env:USERNAME`), `robocopy` of `files\users\<old>` to the profile with
`/E /XC /XN /XO` (never overwrites), lists apps from `apps\apps.json` with a `winget install` line per winget id
(printed, run only with `-InstallApps`). No `${x}:` interpolation mistakes; no empty JSON keys (lessons 2026-11-27).
Tests: generated files exist; script parses in Windows PowerShell 5.1:
`powershell.exe -NoProfile -Command "[System.Management.Automation.Language.Parser]::ParseFile(...)"` with 0 errors
(skip if powershell.exe absent). Commit `feat(migration): manual restore instructions and script`.

### Task 15: Migration report model + Migration.html

**Files:** Create `src/PCPorter.Migration/Report/MigrationResult.cs`, `src/PCPorter.Reports/MigrationReport.cs`,
`src/PCPorter.Reports/Templates/Migration.html`; Test `tests/PCPorter.Reports.Tests/MigrationReportTests.cs`.
Follow `HealthReport.cs` conventions (self-contained, data embedded as JSON, `Redactor.Redact` before encoding,
print/dark styles). Sections: summary tiles (restored / skipped / failed / quarantined), failures with reasons,
quarantine table, checklist, "delete the secrets folder" banner. Add the report to the report-wording invariant
tests and a golden file. Read it once in headless Edge (lessons: wording contradictions only show in the browser).
Commit `feat(reports): Migration.html`.

### Task 16: CLI backup / restore

**Files:** Create `src/PCPorter.App/Infrastructure/BackupCommand.cs`, `RestoreCommand.cs`; Modify
`src/PCPorter.Core/Cli/CliApp.cs` (remove the `backup` stub; keep `report`), `src/PCPorter.App/App.xaml.cs`
(register the commands like `ScanCommand`); Test `tests/PCPorter.Core.Tests/Cli/*` (stub removed) and
`tests/PCPorter.Migration.Tests/Cli/CommandTests.cs`.
`pcporter backup --dest E:\ [--offline-root F:\] [--users a,b] [--include D:\Photos] [--quiet]`;
`pcporter restore --from E:\PCPorter\<case> | --old-drive F:\ [--pair old=new] [--dry-run] [--quiet]`.
Exit codes from `ExitCodes`; Ctrl+C -> 6. Tests: bad args -> 3; not elevated -> 4; dry run writes nothing.
Commit `feat(cli): backup and restore commands`.

### Task 17: MovePage wizard (GUI)

**Files:** Create `src/PCPorter.App/Views/MovePage.xaml(.cs)`, `MoveBackupPage`, `MoveRestorePage` (or one page with
states - follow `ScanPage` structure); Modify `src/PCPorter.App/Views/HomePage.xaml.cs` `Move_Click` to navigate to
`MovePage` instead of the MessageBox.
Flow: choose (Back up this PC / Back up a dead PC's drive / Restore onto this PC) -> pick drive (DriveCheck verdict
shown) -> users + folders tree with sizes and quarantine opt-in (signed only) -> progress (MB/s, ETA, Pause/Resume/
Cancel, taskbar progress) -> summary. Restore: source -> Defender scan -> pairing -> review tree -> run -> summary
with Open report. Narrator labels and live progress announcements as on `ScanPage`.
Verify: manual run of the GUI against the fixture drive mounted with `subst` (as in `docs/testing/manual-checklist.md`),
add the new steps to that checklist. Commit `feat(app): Move to my new PC wizard (files)`.

### Task 18: M1 regression gate
- Add the round trip (Task 12) to tier 3 so `regress.ps1 -Level fast` runs it.
- Tier 4: `scripts/regress/smoke.ps1` gains an elevated real-VSS backup of a temp folder to the fake drive, plus a
  Defender pre-scan of it.
- Run `pwsh scripts/regress.ps1 -Level fast`, then `-Level release`. Update `tasks/todo.md`. Commit.

---

## Milestone M2 - Apps

### Task 19: Spike - winget from an elevated process (time-boxed, 1 session)
Throwaway console under `scratch/` (not committed). Measure: (a) resolved `%ProgramFiles%\WindowsApps\
Microsoft.DesktopAppInstaller_*\winget.exe` run elevated: machine-scope package, user-scope-only package, msstore
package; (b) WinGet COM API (`Microsoft.Management.Deployment`) from the elevated process. Record results and the
choice in design section 5.1 and `tasks/lessons.md`. Exit criterion: one approach installs machine and msstore
packages with no user-writable binary started.

### Task 20: WingetLocator (admin-owned path, signature, version)
`src/PCPorter.Migration/Apps/WingetLocator.cs`: newest DesktopAppInstaller folder, ACL check (no write for
non-admin SIDs), Microsoft signature. Tests with a fake directory lister and a fake ACL reader; **hard rule 4** test:
the WindowsApps alias path under LocalAppData is never returned.

### Task 21: AppsItem backup + Preview
Backup stores `apps\apps.json` from the existing `AppInventoryCollector` (no new inventory code). Preview groups:
winget (MatchMethod != None, ReinstallCandidate), Store (PackageFamilyName), manual (HelpLink/UrlInfoAbout), skipped
(Runtime/Driver/hidden). Already-installed check on the new PC via the same collector run live. Tests on fixture apps.

### Task 22: AppsItem Restore (installer)
`winget install --id <id> --exact --source <src> --silent --scope machine --accept-package-agreements
--accept-source-agreements --disable-interactivity`, retry without `--scope` on "no applicable installer",
per-user packages when elevated user != paired user -> checklist. Parse exit codes
(`APPINSTALLER_CLI_ERROR_*` table from winget-cli source, ported, not guessed - lessons "Port, don't approximate").
One install at a time; 30 min timeout each. Undo = optional `winget uninstall --id`. Tests with `FakeTargetSystem`
recorded process results.

### Task 23: Shortcuts for reinstalled apps + review UI apps section
Recreate Desktop / Start shortcuts recorded at backup only when the target exe exists after install. Apps section in
the review tree with agreements text; manual-vendor list in Migration.html. Gate: regress fast + release.

---

## Milestone M3 - Core settings + undo

### Task 24: Restore point + undo store
`CreateRestorePoint` via WMI `root\default:SystemRestore.CreateRestorePoint` (note when System Protection is off);
undo store `%ProgramData%\PCPorter\undo\<run>` through `AppFolders.For("undo")`; `RestoreRunner.Undo(runId)` replays
`restore_actions` in reverse; "Continue or Undo" offer for an unfinished run. Tests with the fake.

### Task 25: Settings item base class
`RegistrySettingItem` (allowlisted values: export at backup from the source hive via `ISystemSource.OpenHive`,
apply with previous value saved to `undo_json`). Each M3 item is a small subclass + data. One test per item on
fixture hives (`OffregHiveBuilder`).

### Tasks 26-33: one task per settings group (each: backup test, preview test, restore + undo test)
26 wallpaper/theme/accent (copies the wallpaper file too); 27 Explorer options + mouse/keyboard; 28 region/language/
keyboards; 29 user fonts (per-user font folder + `HKCU\...\Fonts`); 30 environment variables (merge; PATH appended,
duplicates removed, never overwritten); 31 mapped drives; 32 Wi-Fi (`netsh wlan export profile key=clear` on live
source into `secrets\wifi\`; offline source reads `ProgramData\Microsoft\Wlansvc\Profiles` XML - key stays
DPAPI-encrypted so offline gives names only + checklist; restore `netsh wlan add profile`); 33 hosts (merge),
power plan (`powercfg /export` / `/import`), startup apps (only installed apps), non-Microsoft scheduled tasks
(imported disabled when unsigned).

### Task 34: secrets folder ACL + delete step
`secrets\` created with owner-only ACL (`CaseFolder.CreatePrivate` pattern); final restore step offers deletion;
**hard rule 7** test: no secret bytes written anywhere else (scan backup folder and temp).
Gate: regress fast + release; manual VM round trip of M1-M3 (design section 9).

---

## Milestone M4 - Extras (task level; detail each when M3 is done)
35. Per-app settings rules as JSON data (`src/PCPorter.Migration/Rules/apps.rules.json`): AppData paths + `HKCU\Software\<Vendor>`, applied only after that app's install succeeded.
36. Printers (`printbrm` export/import, fallback `Get-Printer` list to checklist).
37. Outlook PST + signatures (never OST), re-attach instructions.
38. SSH keys and PFX certificates (`secrets\`; `Import-PfxCertificate` equivalent via `X509Store`).
39. Browser bookmarks and the password CSV flow (built-in export pages; temp CSV in the private staging folder, deleted; no ABE bypass - **hard rule 3** test greps the code for `Local State` key use).
40. Steam / Epic libraries and game saves (existing `GameLibraries`).
41. Taskbar / Start / default apps checklist (+ `TaskbarLayoutModification.xml` where allowed).
42. Cloud folders accounts list, licences and deactivation checklist, AV vendor link (existing AV detection).
43. Desktop "photo" screenshots at backup, side by side at restore.
44. "Did we miss anything?" checker (rescan + `CaseDb.Diff`) and "before you wipe the old PC" checklist.
45. USMT add-on (detect installed `loadstate.exe`, offer for uncovered settings only).
46. Final gate: regress release, VM round trip with all 15 edge cases, `tasks/todo.md` review section.
