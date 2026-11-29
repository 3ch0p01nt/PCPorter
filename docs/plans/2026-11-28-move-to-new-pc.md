# Move to my new PC: backup and restore - full plan (2026-11-28)

> **For Claude:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (or subagent-driven-development) to implement this
> plan task by task, test-first. Each phase ends with a gate; do not start the next phase with a failing gate.

**Goal:** the owner backs up the old PC (running, or its drive plugged into the new PC) to a USB drive, then rebuilds
the new PC from it: files, apps reinstalled fresh, settings, Wi-Fi, browsers, email data, games, with a review before
anything is written, a journal with undo, and a plain report of what moved, what was skipped and why, and what to do by
hand. Nothing harmful is carried over.

**Builds on:** the approved design [2026-11-27-backup-restore-design.md](2026-11-27-backup-restore-design.md) (architecture,
backup.db schema, quarantine, winget safety, hard rules) and its task list
[2026-11-27-backup-restore-plan.md](2026-11-27-backup-restore-plan.md). This plan supersedes both where they differ
(section 2). Research inputs: [capability research](../research/2026-11-27-capability-research.md) Tier 1 items 1, 3, 5,
6, 11-16; [commercial gap top 20](../research/2026-11-28-commercial-feature-gap.md) items 2, 4, 5, 8, 9, 11, 14, 15; the
[save-drive audit](2026-11-27-improvement-plan.md) (section "Save-drive audit"). An independent review (24 findings) is
folded in; section 17 maps each finding to its fix.

**Tech:** C# / .NET 10, WPF + WPF-UI, SQLite (Microsoft.Data.Sqlite), xUnit, existing Collectors/Forensics/Core code.

---

## 1. Decisions

### 1.1 Kept from the 2026-11-27 design (approved then)
| Topic | Decision |
|---|---|
| Restore mode | Clean rebuild: apps reinstalled fresh from official sources, then files and settings. No disk image, no hive copy |
| Sources | (a) live old PC through a VSS snapshot; (b) dead PC: its drive plugged into the new PC, read offline; (c) direct restore from the plugged-in old drive, no backup folder in between |
| Backup format | Plain mirrored folder + `backup.db` (SQLite manifest/journal). No compression. Browsable in Explorer |
| Restore UX | Review screen (dry-run tree, safe defaults ticked), then one click; unattended run; pass/fail report + checklist |
| Users | Pair each old user with a new-PC account; unpaired: restore into a folder, skip, or (new account) sign in once and "Finish my move" (PCPorter never sees a password) |
| File conflicts | Identical: skip. Different: keep both, incoming saved as `name (old PC).ext` (per-app data overwrites with undo, 7.3) |
| Engine | `IMigrationItem` plug-ins; every write to the new PC goes through `ITargetSystem` |
| Malware | Executables/scripts/macros/disk images listed in quarantine, not copied; opt-in only for validly signed files; Defender scan of the backup on the new PC before restore |

### 1.2 New decisions (2026-11-28)
| Topic | Decision | Consequence in this plan |
|---|---|---|
| Secrets (Wi-Fi keys, browser password CSV, PFX, SSH keys, vaults) | **Plain, not encrypted**, also on exFAT | `secrets\` folder; owner-only ACL on NTFS; on exFAT/FAT a warning before backup, a "Back up secrets" checkbox (on by default), and "delete the secrets folder" after restore |
| Code signing | **Unsigned for now; plan around Smart App Control** | Every important part of a restore can also be done without PCPorter (section 9) |
| Real restore testing | **Simulated only** in automated tests; the owner does the real restore | `ITargetSystem` fakes + a redirected real target (temp folder + private registry hive); a manual checklist (section 13) |
| First release | **Everything at once**: files + apps + settings + extras ship together | Internal phases with gates (section 14); one release at the end |
| Backup drive formats | NTFS best; **exFAT fully supported** (most USB drives); FAT32 refused for backups | Section 5.2 |

---

## 2. What changes against the 2026-11-27 design
1. **exFAT is the normal case.** No ACLs, no alternate streams, no hard links or symlinks, no journal, large clusters
   (128 KB on a 2 TB drive). Sidecars carry ACL/ADS; the estimate uses the target cluster size; links are recorded,
   not created; every save-side Win32 call has an exFAT test (lesson of 2026-11-28).
2. **Secrets plain on exFAT** (decision above), routed by one `SecretPaths` classifier so they never land elsewhere.
3. **Smart App Control path** (section 9): switch off/restore/switch on when the build allows it; otherwise a manual
   path (winget import file, bookmarks HTML, elevated robocopy lines, a Constrained-Language-safe script).
4. **Right user:** settings go to the signed-in user (`HKEY_USERS\<SID>` from `InteractiveUser`), never to the elevated
   process's HKCU. Operations that act as the caller are routed to "Finish my move" when the accounts differ.
5. **Restored files** get the new owner (SeRestorePrivilege) and inherited permissions; Mark of the Web is kept.
6. **AppData rules:** `AppData\Roaming` copied except denylisted app folders (browsers, DPAPI-bound apps); `AppData\Local`
   and `LocalLow` only through per-app allowlist rules. Per-app data overwrites (with undo), apps closed first.
7. **New items from research:** move plan preview with source-disk health (gap #2, #4), cloud-only/OneDrive folder
   backup awareness on both PCs (#5, T1-15), "don't-lose-it" finder (#8), disk image / Windows Backup image as the old PC
   (#9), licence and sign-out checklist (#14, T1-6), read-back verification and post-move report (#15, T1-1), winget
   import file (T1-3), password manager import (T1-5), commonly missed data (T1-11), game saves (T1-12), "apps you no
   longer use" (T1-13), USMT categories (T1-14), Start pins (T1-16).
8. **Prerequisite refactors** from the improvement plan P2 land first (phase 0): `CaseRun`, drive search moved to Core,
   job page helper, one version/elevation source.
9. **Long jobs:** sleep prevention, ETA, pause/resume, unplug pause, resume after reboot through an admin-only sign-in
   task (not RunOnce).
10. **Dead-PC limits stated:** DPAPI-protected data (Wi-Fi keys, private keys, browser passwords) cannot be read from a
    dead drive under hard rule 3; those become checklist entries.

---

## 3. What already exists and is reused
| Need | Existing code | Note |
|---|---|---|
| Read the old PC, live or offline | `ISystemSource`, `LiveSource`, `OfflineSource`, `SourcePaths`, `SourceFiles.Confine` | Read confinement, link refusal, NT path checks |
| Locked files on the live PC | `ISnapshotProvider` / `VssSnapshotProvider` (`Map(livePath)`) | NTFS/ReFS volumes only |
| Dead drive safety | `OfflineVolumeFinder`, `VolumeSafety` (hibernated/dirty), `BitLocker` detection | |
| Save folder safety | `CaseLocation.Check` (cloud, network, links, read-only, scanned drive), `CaseFolder` (private ACL, exFAT warning, work folder on system drive), `FileIdentity` (exFAT fallback) | Backup folder is a case folder |
| Save drives | `WindowsDrives.FindSaveDrives/RankSaveDrives` (USB first, full last) | Lives in `PCPorter.App/Views`: moved to Core in task 0.3 |
| Apps | `AppInventoryCollector`, `AppxInventory`, `PackageManagersInventory`, `PortableAppFinder`, `GameLibraries`, `WingetIndex`/`WingetMatcher` | Elevated: the matcher never starts winget, ids come from the catalog |
| Antivirus | `AvDetector`, `AvVendors` | Checklist entries |
| Signatures | `AuthenticodeChecker` (offline, no revocation), `OfflineCatalogIndex` | Opt-in re-check online on the new PC (section 6) |
| Browsers | `BrowserProfileFinder`, `ChromiumBookmarks`, Firefox reader | Bookmarks HTML export |
| PC facts | `PcProfile` (disks with wear/temperature/health, displays, battery, join state) | Pre-flight |
| Accounts | `InteractiveUser` (signed-in vs elevated, `Differ`, `ProfileOf`) | Settings target, routing |
| Untrusted SQLite | `UntrustedSqlite` | Reading old-PC databases and stranger's backup.db |
| Jobs | `RunningJobs`, `JobErrors` (disk full, write-protected), `CliCancel`, `LiveStatus`, `PageMemory`, `CaseLinks`, `FolderWarnings` | |
| CLI | `CliApp` (`backup` was a "not built yet" stub, replaced in 6.4), `ExitCodes` | |
| Tests | `TestKit.OldPcDrive` (fake old drive), `WingetCatalogs`, smoke VHD drives (NTFS/exFAT/FAT32/full/read-only) | |

---

## 4. The owner's journey
### 4.1 Old PC still works
1. On the old PC: Home > **Move to my new PC** > **Back up this PC**.
2. Pick the USB drive (suggested first; full drives last; FAT32 refused with a plain reason).
3. **Move plan preview** (read-only, about a minute): users and sizes, apps (with "probably" matches marked), what will
   be skipped and why (cloud-only files, caches, quarantine), the old disk's health, time estimate, free space on the USB
   drive (cluster-aware).
4. **Before you back up** checklist: export browser passwords (guided, 7.6), note licence keys, re-enrol passkeys later.
   Each step can be skipped.
5. **Back up**: progress with MB/s and ETA; the PC can be used meanwhile (snapshot); sleep is blocked; unplugging the
   drive pauses the run.
6. **Verify** (default on): every copied file is re-read from the USB drive and its hash compared.
7. Result: "N files backed up, M skipped (why), K need attention" + Backup.html + HOW-TO-RESTORE.txt. A **top-up** run
   later copies only what changed.

### 4.2 Old PC is dead
From the new PC: **Back up a drive from another PC** (old drive in a USB enclosure; BitLocker unlocked by Windows' own
prompt), or **Restore straight from the old drive**. An image file (VHD, VHDX, Windows Backup system image) can be the
old drive too. Live-only items (DPAPI) show as checklist entries.

### 4.3 New PC
1. Plug in the USB drive; start PCPorter (Smart App Control: section 9).
2. **Restore onto this PC** > pick the backup (or the old drive).
3. Defender scans the backup first (or the owner confirms a scan with their own antivirus); findings are blocked.
4. **Pair users** (old "Bob" -> the signed-in account by default; only accounts that have signed in once).
5. **Review**: Apps (winget / Store / vendor link; "not used in a year" unticked; user-only apps for later), Files per
   user (size, conflicts, OneDrive warning), Settings, Checklist-only items. Safe defaults ticked.
6. **Restore** (one click): restore point, apps, per-app data, files, settings. Pause/Cancel; survives a reboot.
7. **Results**: Migration.html (pass/skipped/failed per item), Retry failed, Undo; the manual checklist; "Did we miss
   anything?"; "Delete the secrets folder"; "Before you wipe the old PC". Other users and new accounts: sign in, open
   PCPorter, **Finish my move**.

---

## 5. Backup engine
### 5.1 Pipeline
Enumerate (`FindFirstFileEx` large fetch, links never followed, placeholders recognised by attribute) -> plan rows in
`backup.db` -> copy with N readers and M writers (chosen by spike 0.10; quarantine screened in the copier: by name
before opening, MZ on the first bytes) -> each file `name.partial`, flush, rename,
commit row (size, mtime, xxHash3) -> timestamps and attributes last -> items' `Backup` (apps, settings, secrets) ->
verify -> Backup.html, HOW-TO-RESTORE.txt, winget import file. Resume skips committed rows whose size and mtime are
unchanged; a top-up run is the same mechanism.

### 5.2 Backup drive formats
| | NTFS | exFAT (most USB drives) | FAT32 |
|---|---|---|---|
| Allowed | Yes (recommended) | Yes | **Refused**: 4 GB file limit and about 21,800 long names per folder |
| Case folder | Private ACL | Plain folder + "anyone with the drive can read it" note | - |
| ACL/ADS of files | Sidecars in `meta\` only when non-default (Zone.Identifier kept) | Same | - |
| Hard links / symlinks / junctions | Recorded in backup.db, not created | Same | - |
| Sparse files | Kept sparse | Written full (estimate accounts for it) | - |
| Timestamps | From the file | Stored in backup.db, restored from there | - |
| Size estimate | Target cluster size (`GetDiskFreeSpace`) | Same: 128 KB clusters make 100,000 small files take at least 12.2 GiB (13.1 GB) | - |
| Names differing only in case (WSL) | Renamed `name (2)` with a note | Same | - |
| Names Win32/exFAT cannot hold (trailing dot/space, `CON`, `aux.txt`, `:`) | Reversible name map in backup.db; original name restored on NTFS | Same | - |
| After an unplug | NTFS journal | No journal: dirty bit checked on replug, last 200 rows re-verified | - |
Every row has a test against the real smoke VHDs.

### 5.3 Pre-flight checks (refuse or warn before copying)
- Target: `CaseLocation.Check`, format (5.2), free space > estimate + 5% (re-checked every 1 GB), not the old PC's own
  system drive (live mode).
- Source disk health: `PcProfile` disks (wear, temperature, health) and read-error events; a failing disk shows "copy
  the most important folders first" and orders the copy by the owner's priority (Documents, Desktop, Pictures first).
  Imaging a failing disk (ddrescue-style) is out of scope (top 20 #20).
- Dead drive: `VolumeSafety` (hibernated/dirty -> refuse with the fix); BitLocker locked -> "unlock it in File Explorer
  first" with the recovery-key link.
- Battery: warn on battery below 50%.
- OneDrive folder backup / Windows Backup on the old PC: say what syncs by itself after signing in; cloud-synced
  folders are skipped by default (an exclude category the owner can untick; placeholders are never opened either way).
- VSS not available (not elevated, or the snapshot fails): read live with a note; locked files become failed rows.
- **Snapshots per volume:** VSS only for NTFS/ReFS source volumes; exFAT/FAT internal drives are copied live and locked
  files recorded as failed rows (Retry).
- **Cloud placeholders are never opened:** detected by attribute (RECALL_ON_DATA_ACCESS, RECALL_ON_OPEN, OFFLINE); any
  open uses FILE_FLAG_OPEN_NO_RECALL, so nothing downloads.

### 5.4 Reliability
- **Unplug:** a write failing with the target gone pauses the run ("Plug the drive back in"); the same volume serial
  resumes it after the dirty-bit check and re-verify. Tested by dismounting a smoke VHD mid-copy.
- **Disk full:** pause with "free up space on the drive or pick another drive"; continue on the same drive.
- **Crash or power loss:** the journal resumes; `.partial` files are removed on resume.
- **Read errors on the source:** retry 3 times, then a failed row with the reason; the run goes on (Retry failed).
- **Sleep:** `SetThreadExecutionState` during the run; the display may sleep.
- **Speed:** MB/s and ETA (moving average); journal commits batched (500 rows or 1 s).

### 5.5 Smart excludes (default, the owner can untick)
As 2026-11-27 section 3.1, plus: `AppData\Local` and `LocalLow` excluded except allowlisted per-app rules; browser
profile folders (the browser item handles them); `node_modules`, `.gradle`, `__pycache__` only inside folders that also
hold a project file. Everything excluded is counted in the preview ("Skipped: 14 GB of caches").
One **`SecretPaths` classifier** (`.ssh`, `.gnupg`, `*.kdbx`, wallets, `*.pfx`, password-export CSVs by name pattern) is
used by the excludes, the finder and undo: such files go only to `secrets\`, never `files\`.

### 5.6 What is found to back up (selection tree)
- Each user profile (whole, with excludes), `C:\Users\Public`.
- **Don't-lose-it finder** (gap #8): top-level folders on every internal drive that are not Windows/program folders
  (`C:\Projects`, `D:\Photos`), plus files anywhere on internal drives matching: password vaults (`*.kdbx`, `*.1pif`,
  `*.opvault`), crypto wallets (`wallet.dat`, Electrum/Exodus/Atomic folders, `*.keystore`), Outlook data (`*.pst`),
  virtual disks (flagged large), Quicken/QuickBooks/TurboTax data, OneNote local notebooks (`*.one` outside OneDrive).
  Shown with sizes; vaults and wallets ticked by default, stored under `secrets\`.
- Other internal drives' data folders.

---

## 6. Keeping malware out
As 2026-11-27 section 4 (quarantine list, signed-only opt-in, Defender pre-scan with an admin-owned, Microsoft-signed
`MpCmdRun.exe`), plus:
- Browser extensions: never copied; a list of store links, sideloaded/unknown ones flagged.
- Startup apps and scheduled tasks: only for apps the run installed; unsigned ones disabled until reviewed.
- Per-app data rules never restore files with executable content (`MZ` header), even inside AppData.
- Fonts: only `.ttf/.otf/.ttc` with a valid font header.
- The old PC's Health report findings are linked from the review: "flagged on the old PC, not carried over".
- **Opted-in signed files** are re-checked on the new PC with online revocation (whole chain) and must have a clean
  Defender result; otherwise refused.
- **Mark of the Web kept:** the Zone.Identifier stream (zone 3 or higher) from the sidecar is re-applied on NTFS
  targets, so downloaded documents keep Protected View and SmartScreen.
- **Defender not active** (another antivirus in charge): the pre-scan says so; the owner ticks "I scanned the backup
  with my antivirus" before restore.

---

## 7. What moves, item by item
Legend: **A** = automatic with undo, **G** = guided (PCPorter opens the right page with the data ready), **C** =
checklist only. **Live only** = needs the old PC running (DPAPI); from a dead drive it becomes a checklist entry.
Every item has a manual fallback for when PCPorter cannot run on the new PC (section 9).

### 7.1 Files and data
| Item | Backup | Restore | Kind | Without PCPorter |
|---|---|---|---|---|
| User profile files | Mirror with excludes | Into the paired user's **real** folders (from `HKU\<SID>\...\User Shell Folders`); owner = new user, inherited ACLs; conflicts keep both | A | Elevated `robocopy /E /B /COPY:DAT` line per user (never `/MIR`) |
| Public folder | Mirror | `C:\Users\Public` | A | Same |
| Other drives' data | Mirror | Same drive letter if it exists, else `C:\From old PC\<letter>` | A | Same |
| Don't-lose-it finds | Mirror (secrets to `secrets\`) | Original path if allowed, else `From old PC` | A | Same |
| Quarantined files | Listed (SHA-256, signer); opted-in signed ones copied to `opted-in\<sha256>\`, and an opt-in ends when the file changes | Only opted-in signed files that pass section 6 | A | Not restored |

**Pairing rules:** only accounts with a profile (ProfileList entry) can be paired. A brand-new account must sign in once;
then that user opens PCPorter > **Finish my move**, which restores their files and settings. PCPorter never creates a
profile folder (Windows would make `Bob.<PC>` and ignore it).
**OneDrive folder backup on the new PC:** when the paired user's Documents/Pictures/Desktop are inside OneDrive, the
review shows the size against the free cloud space and offers "restore to a local folder" or "pause OneDrive first";
uploading 300 GB into a 5 GB plan is never the default.

### 7.2 Apps
| Item | Backup | Restore | Kind |
|---|---|---|---|
| Installed apps | apps.json (Uninstall keys, Appx, winget/choco/scoop, portable) + winget ids from `InstalledApp.WingetId` (catalog match; NameMatch rows shown as "probably", unticked by default: the owner opts in) + last used (UserAssist, new parser) | winget install (scope per package, 8.1), Store apps via msstore ids, others: vendor link on the checklist | A / C |
| "Apps you no longer use" | UserAssist last run > 12 months | Unticked in review | - |
| Runtimes/redistributables, drivers, OEM tools | Recognised | Skipped (Windows Update and installers bring them) | - |
| Antivirus | `AvDetector` | Never installed automatically: vendor link + "release the old PC's seat" | C |
| User-only packages (Spotify, Discord, Zoom user installer...) | Known list + manifest scope | Never installed into an admin's profile: "install after signing in as Bob" when the accounts differ | C |
| Package managers' own lists | choco/scoop lists | Same command on the checklist | C |
| winget import file | `apps\winget-import.json` in winget's export format, built from reliable matches only (InstalledByWinget, ProductCode); `winget export` is never run | `winget import -i ... --ignore-versions --ignore-unavailable --accept-package-agreements --accept-source-agreements` | fallback |

### 7.3 Per-app data (rules as data, `rules\apps\*.json`, USMT MigApp style)
First set (research "commonly missed" list): Outlook signatures + PST files (never OST), Thunderbird profile, Sticky
Notes (whole `LocalState`), OneNote local notebooks, Office custom dictionary + Normal.dotm + templates, Notepad++
(config + sessions), VS Code (settings, keybindings, snippets, extension list -> reinstall command), Windows Terminal
settings, PowerToys backup file, `.gitconfig`, `.ssh` (secrets), Steam (library folders re-linked via
`appmanifest_*.acf`), game saves from the Ludusavi manifest (bundled snapshot, no network; data licence CC BY-NC-SA,
personal use, attributed), Epic manifests, VLC/Media player playlists.
Each rule: paths (`%AppData%` etc.), registry keys under `HKCU\Software\<Vendor>`, "restore after the app is installed",
"close the app first" (process names). Rule data **overwrites, with an undo copy**, because installers often start the
app, which writes defaults first. The app's processes are closed before and after writing; a no-launch installer switch
is passed where the manifest allows it. The rule format is documented; the owner can add rules.

### 7.4 Windows settings (automatic, undo, applied to the signed-in user)
Wallpaper, theme, accent, lock screen picture; Explorer options; mouse and keyboard; scaling (warn only); region,
language, keyboards; accessibility (Narrator, magnifier, contrast, text size); user fonts; environment variables (merge;
PATH appended, never replaced; not carried over: what Windows sets itself, the logon script, variables that make programs
load other code, and values that look like a password or key, which are not even stored); mapped network drives (no stored passwords); network printers (local printers on the
checklist); Wi-Fi profiles (**live only** for keys: `netsh wlan export key=clear` -> `add profile`; offline: profiles
without keys + "re-enter the password"); hosts file (merge; entries that redirect well-known sites flagged, not
restored); power plan; startup apps (installed ones only); non-Microsoft scheduled tasks (unsigned disabled until
reviewed); VPN connections (`rasphone.pbk`, no passwords); Quick Access pins; desktop icon layout (warn when the
resolution differs); sound scheme.
- **Acts-as-caller operations** (`Add-Printer`,
  `SystemParametersInfo` with SPIF_UPDATEINIFILE, Start pins, Store installs) affect the account running PCPorter. Each
  `ITargetSystem` operation declares **Registry**, **File** or **ActsAsCaller**; when the signed-in and elevated accounts
  differ (`InteractiveUser.Differ`), ActsAsCaller operations move to "Finish my move" or the checklist. Mapped drives are written to
  `HKEY_USERS\<SID>\Network` and `rasphone.pbk` as a file in the paired user's profile, so both are right whichever
  account runs PCPorter. The time zone is only reported (machine-wide, not allowlisted). Shortcuts that start a program
  are held back and put back after the apps step, only when that program is on the new PC.
- **Other paired users and new accounts:** settings are kept in the backup and applied by **Finish my move** when that
  user signs in (no loading of another user's hive).
- **Needs sign-out first:** desktop icon positions are set by the sign-in task (section 8) through
  `IFolderView::SelectAndPositionItems` in the running Explorer (Explorer saves them itself); other values Explorer
  rewrites at sign-out are applied by the sign-in task or reported as best effort (spike 0.9).

### 7.5 Best effort (automatic where Windows allows, else checklist)
- Start pins: live backup -> `Export-StartLayout` JSON applied once through `ConfigureStartPins` (`applyOnce`, Pro+,
  Win11 24H2 + KB5062660 or later), journalled and removed after the first sign-in, like the taskbar XML; offline
  backup, Home or older builds -> a checklist step with the taskbar pins list (`start2.bin` is undocumented, so it is
  kept in the backup but neither read nor copied back). Export-StartLayout acts as the caller: only for the backed-up
  user PCPorter runs as.
- Taskbar pins (list + generated `TaskbarLayoutModification.xml` on Pro+, checklist on Home). The XML is a lasting
  policy that can replace the owner's own pins later: journalled, removed after the first sign-in applied it, and by undo.
- Default apps (Windows blocks writing them: checklist with `ms-settings:defaultapps` and the old choices).
- Desktop "photo": screenshots of the old desktop (PNG of the whole virtual screen, running old PC only, the user
  PCPorter runs as) beside the new one; icon positions from the registry layout until 4.6 adds the IFolderView reader.

### 7.6 Browsers
| Item | How |
|---|---|
| Bookmarks (Chrome, Edge, Firefox) | `bookmarks-<browser>.html` (Netscape format) from the existing readers; G: PCPorter opens the import page; "sign in to sync" on the checklist |
| Passwords (**live only**) | Old PC: guided export through the browser's own Export (`chrome://password-manager/settings`, `about:logins`); PCPorter moves the CSV from Downloads into `secrets\` and deletes the original without the Recycle Bin. New PC: G import page, then the CSV is deleted. Optional password-manager import (Bitwarden/1Password/KeePassXC steps). Never decrypts browser stores (no App-Bound Encryption bypass). Offline: "export from browser sync or your password manager" |
| Extensions | List with store links (C) |
| Search engine, homepage, startup pages | On the checklist (hijacked values flagged by the Health report are not repeated) |

### 7.7 Accounts, licences, security (checklist)
Microsoft account / OneDrive / Dropbox / Google Drive sign-in ("your Documents sync by themselves" where folder backup was
on); email accounts (new Outlook/Mail need sign-in); Teams/Slack/Discord/WhatsApp/Signal (sign in; chats are not moved);
passkeys and Windows Hello (cannot move: re-enrol before wiping); authenticator apps; Windows activation (OEM key stays
with the old PC); Office/Microsoft 365 (sign in); paid apps in apps.json with a licence-seat table (Adobe, antivirus,
iTunes authorisation, Steam, ...); BitLocker recovery key (`aka.ms/myrecoverykey`); EFS certificate if EFS files exist
(**live only**); certificates with private keys (**live only**; non-exportable keys on the checklist); Credential
Manager entries (names only, re-enter); printers to re-add.

### 7.8 Secrets folder (plain, decision 1.2)
`secrets\`: Wi-Fi XML, browser password CSVs, PFX (+ password file), `.ssh`, `.gnupg`, vaults, wallets, VPN entries.
- NTFS: owner-only ACL. exFAT: warning before backup, "Back up secrets" checkbox, and after restore "Delete the secrets
  folder from the USB drive" (shows what will be deleted). The checkbox is the excludes' "secrets" category, so one
  switch covers the file copy and the secrets item; `rasphone.pbk` is a SecretPaths kind (VPN connections).
- Exports (`netsh`, PFX) are written into the case's private work folder and moved, never left in `%TEMP%`.
- Undo copies of overwritten secrets are marked secret and deleted with the secrets folder.
- Never in logs or reports: the canary test covers `files\`, `secrets\`, the undo store, logs, reports and case.db.
- Manual path: the backup's NTFS ACL names the old PC's accounts, so HOW-TO-RESTORE.txt gives one elevated `copy` line
  per secret to the new user's desktop, then import, then delete.

---

## 8. Restore engine
As 2026-11-27 section 5, plus:
- **Target user:** `InteractiveUser.Current.SignedIn`; registry writes to `HKEY_USERS\<SID>` (and `<SID>_Classes`)
  through `ITargetSystem`; ActsAsCaller routing (7.4).
- **File ownership:** written files get the paired user as owner (SeRestorePrivilege enabled for the copy threads only;
  without it Windows refuses with error 1307, which .NET raises as InvalidOperationException; enabled per dedicated
  writer thread with ImpersonateSelf + AdjustTokenPrivileges, checked with GetLastError, and a path check before every
  backup-semantics open) and inherit the destination's permissions; old ACL sidecars are kept for
  the report, not applied; Zone.Identifier re-applied (section 6).
- **Order:** restore point -> pre-scan results applied -> apps -> per-app data (after each app's install, apps closed)
  -> files -> Windows settings -> shortcuts -> best-effort items -> checklist.
- **Reboots and the sign-in task:** reboot results are noted (winget codes in 8.1); a forced reboot leaves the run
  `pending`, and the next start offers Continue or Undo. Run/RunOnce is not used (an admin EXE does not start from it,
  and the path could be a replaceable file on the USB drive). Instead the verified EXE is copied to admin-only
  `%ProgramData%\PCPorter\bin` (hash checked before every start) and a scheduled task "at logon of <SID>, highest
  privileges" reopens PCPorter on the Results page and applies the sign-out-first settings. Journalled; removed only after the sign-out-first settings are applied (4.6): the run stays pending
  (`waiting=signin`) until a start with `AfterSignIn` applies them.
  The task is made only when the paired user is an administrator (a `requireAdministrator` EXE cannot start from a
  standard user's task: error 740); battery conditions off, no time limit, ignore new instances, 30 s delay.
- **Explorer refresh:** settings that need it are grouped; one "sign out and back in" prompt at the end.
- **Restore point:** System Protection off -> ask "turn on System Protection for C: (uses up to 5%)?"; no -> journal undo
  only. Windows makes at most one restore point per 24 hours by default, so `SystemRestorePointCreationFrequency` is set
  to 0 for the run (allowlisted HKLM value, absent by default, journalled, deleted again afterwards) and the new point is
  confirmed by a higher `SequenceNumber` in `root\default:SystemRestore` (the API returns success even when it skips); if missing,
  the owner is told undo comes from the journal only.
- **Undo:** journal rows in reverse; added files removed; overwritten files/values back from
  `%ProgramData%\PCPorter\undo\<run>\`; apps installed by the run uninstall only on request. An overwritten file
  comes back with its content, not its old owner or permissions (the file writer never overwrites, so this only affects
  settings files).
- **Partial runs:** Retry failed; restore one item again; a later run on the same backup skips what is done. An action
  left half done, or retried, is rolled back first; keys and folders it created stay in the journal in place, so later
  actions' values are kept and undo still removes them. A backup is identified by its folder name (for a direct restore,
  the old drive's root).
- **Direct restore from the old drive:** `OldDriveReader` applies the same excludes and quarantine on the fly.

### 8.1 winget from an elevated process
As 2026-11-27 section 5.1 (admin-owned App Installer path, Microsoft signature, re-checked before start, never the
user-writable alias), plus:
- App Installer found through the package API (`PackageManager.FindPackagesForUser("")`), not by listing
  `Program Files\WindowsApps`.
- A brand-new PC may not have winget registered until the first sign-in and a Store update: detected, with "open the
  Store, update App Installer, then Continue".
- Scope per package: `--scope machine` first; a manifest without a Scope fails that with `0x8A150010`, and only then,
  when the elevated and signed-in user are the same SID, it is retried without `--scope`. User-only packages are never
  installed into an admin's profile. `0x8A150056` (installer refuses elevation) goes to Finish my move / checklist.
- One package per call (`winget import` has no `--scope`/`--silent` and one result for the whole file):
  `"<pkg>\winget.exe" install --id <id> --exact --source <src> --scope machine --no-upgrade --silent
  --disable-interactivity --accept-package-agreements --accept-source-agreements`; the journal row is committed before
  each start. A too-old winget is detected by `winget install --help` lacking `--no-upgrade`/`--disable-interactivity`;
  an unregistered App Installer is fixed with `RegisterPackageByFamilyNameAsync`.
- Every call has a timeout and logged (redacted) output; exit codes come from an `ExitCodeMap` table test built from
  winget's `returnCodes.md`: `0x8A150010` no applicable installer, `0x8A150011` hash mismatch, `0x8A15002D` security
  check failed, already installed (`0x8A150061` with `--no-upgrade`, `0x8A15002B` without it, `0x8A15010D`,
  `0x8A15010E`) = pass, reboot required: `0x8A15010A` (retry after restart); `0x8A150109` is mapped too, but the CLI
  returns 0 for "restart to finish", so after every exit 0 the pending-reboot flags are checked; reboot started
  (`0x8A15010B`: save the journal at once).
- Spike 0.6 ([winget-elevated.md](../spikes/winget-elevated.md)) covers all of the above.

---

## 9. Unsigned EXE and Smart App Control
Smart App Control (SAC) on a new Windows 11 PC blocks unsigned programs, with no "run anyway". Older builds could not
turn SAC back on without resetting Windows; reports say builds since April 2026 can switch it off and on again in
Windows Security (an October 2026 update greyed the switch out until fixed). Spike 0.7 checks the owner's new PC.
1. **HOW-TO-RESTORE.txt starts with SAC:** how to see if it is on (Windows Security > App & browser control > Smart App
   Control) and what each choice means.
2. **If SAC can be switched back on** in this build: "turn SAC off, run the PCPorter restore, turn SAC back on".
3. **If PCPorter runs** (SAC off or in evaluation): full restore.
4. **If it cannot run**, everything important still works by hand, from the plain backup:
   - Files: one elevated `robocopy "<backup>\files\users\<name>" "C:\Users\<you>" /E /B /COPY:DAT` line per user (the
     backup's ACL names the old PC's accounts; `/B` reads them as an administrator; never `/MIR`). The lines use
     `%USERPROFILE%`, so HOW-TO tells the owner to type `cmd` first (Terminal (Admin) opens PowerShell).
   - Apps: `winget import -i apps\winget-import.json --ignore-versions --ignore-unavailable --accept-package-agreements
     --accept-source-agreements` (winget is Microsoft-signed).
   - Wi-Fi: one `netsh wlan add profile filename="..."` line per network.
   - Bookmarks/passwords: elevated `copy` of each file to the desktop, browser import page, then delete.
   - Settings: a short list of what to set by hand, with the old values.
   - Checklist: `CHECKLIST.html` (static, works without script).
5. **Script under SAC:** an unsigned script may run in Constrained Language Mode rather than being blocked, so
   `restore-manual.ps1` uses only plain cmdlets, `robocopy`, `winget` and `netsh` (no `Add-Type`, .NET or COM), and its
   test runs it in Constrained Language Mode. Spike 0.7 confirms on a real SAC PC (Windows Sandbox cannot host SAC: the
   owner's new PC or a clean VM, by hand).
6. Signing removes the problem; the decision stays open.

---

## 10. Reports and checklists
- **Backup.html** (in the backup folder): what was backed up per user and item, skipped and why (caches, cloud-only,
  quarantine with reasons, live-only items on a dead drive), failures, verify result, drive and time facts.
- **Migration.html** (new PC, in the restore run folder, which is admin-only, so the app copies the pages to
  `<profile>\AppData\Local\PCPorter\restore-reports\<run>` for the signed-in user's browser): per item pass/skipped/failed, the reason, what to do;
  Retry/Undo; link to the checklist.
- **CHECKLIST.html** (static): manual steps with tick boxes (kept in the browser), `ms-settings:` deep links.
- **Did we miss anything?** (after restore): re-inventory the new PC (apps, Wi-Fi, fonts, printers, file counts per
  folder) against the backup; green/red list with "Fix" (re-run that item with `RestoreRunOptions.Redo`) or "Open setting". Only apps the backup
  ticked by default are checked ("probably" matches and apps unused for a year are the owner's choice).
- **Before you wipe the old PC:** backup verified, restore checked, passkeys re-enrolled, seats released, BitLocker key
  saved, browser passwords imported, then how to reset (Settings > System > Recovery > Reset this PC > Remove everything,
  clean the drive), with the SSD/HDD note.

---

## 11. App and CLI
- **Home tile "Move to my new PC"** -> Move page with three entries: Back up this PC / Back up a drive from another PC /
  Restore onto this PC; plus **Finish my move** when a run left work for this user. Wizard steps with Back/Next, page
  memory (a half-done run is resumed, never redone), MB/s, ETA, Pause/Resume/Cancel, taskbar progress, Narrator.
- **CLI:** `pcporter backup --out E:\ [--offline D:\] [--users a,b] [--no-secrets] [--verify quick|full] [--json]`,
  `pcporter restore --from E:\PCPorter\<case> [--plan-only] [--own-scan] [--json]` (plan-only = the review as JSON,
  nothing written, no Defender scan so `scan: null`; a full CLI restore takes only a backup folder and refuses while a
  run of that backup is pending), `pcporter verify --from ... [--mode quick|full]`,
  `pcporter undo --run <id> [--from ...]`. Exit codes as `ExitCodes`.
- **Page memory** is the move wizards' own file, `%LocalAppData%\PCPorter\move-wizard.json` (paths, ids, ticks only),
  separate from settings.json.

---

## 12. Hard rules (each has a test)
1-7 from the 2026-11-27 design (no cloud targets; old PC read-only; never SAM/SECURITY/DefaultPassword or ABE bypass;
no user-writable winget; quarantine; no AV/DPAPI copies; secrets only in `secrets\` or private staging), plus:
8. Every save-side file system call works on exFAT (smoke VHD test per call path).
9. Nothing is written to the new PC before the review click; `--plan-only` writes nothing (fake target asserts zero writes).
10. Registry writes only under `HKEY_USERS\<signed-in SID>`, `HKEY_USERS\<SID>_Classes` and allowlisted machine keys
    (SystemRestore frequency, the sign-in task, machine-wide Wi-Fi via netsh, fonts,
    environment, the active power plan through `IPowerPlans`); the Start/taskbar pin policies are written at user scope
    (`HKEY_USERS\<SID>\Software\Policies\Microsoft\Windows\Explorer`); a test asserts the set. No item calls an ActsAsCaller API outside `ITargetSystem` (test).
11. No secret outside `secrets\` and the marked undo copies (canary test over files, logs, reports, case.db).
12. Undo returns a fake target byte-for-byte to its pre-restore state.
13. Nothing elevated starts from a user-writable location (the sign-in task runs only the admin-only, hash-checked copy).

---

## 13. Testing (simulated restore, real backup)
| Level | What |
|---|---|
| Unit | Every class test-first: hasher, store, copier, excludes, quarantine, each item's Backup/Preview/Restore/Undo against `FakeTargetSystem` |
| Fixture | `OldPcDrive` grows: long paths, ADS incl. Zone.Identifier, junction loop, hard links, placeholder attributes, sparse, unicode/case-collision/reserved names, `.jpg` with MZ header, fake executables, >4 GB sparse file, Steam library, game saves, Sticky Notes, Outlook PST + signatures, Wi-Fi XML, bookmarks, KeePass file, a password CSV in Downloads |
| Round trip (fast level) | Back up the fixture drive -> restore into `FakeTargetSystem` -> compare hashes, owners, quarantine, journal; undo -> identical to before. Files over 1 GB are skipped on the fake (the 4 GB fixture file is a smoke step) |
| Redirected real target | `RealTargetSystem` pointed at a temp NTFS root + two private hives (user and classes) via `RegLoadAppKey`, addressed only relative to their root handles (a read-only handle is no write guard; plan-only safety stays with the fake): real file, owner and registry code, nothing touches this PC's settings |
| Manual-path script | `restore-manual.ps1` run in Constrained Language Mode against a temp root; robocopy `/B` lines checked against a backup whose ACL names an unknown SID |
| Smoke (elevated, real) | Live VSS backup of a planted test folder to the NTFS/exFAT/FAT32(refused)/full/read-only VHDs; unplug mid-copy (dismount + remount the VHD) resumes after the dirty-bit check; verify catches a flipped byte; top-up copies only changes; `restore --plan-only` from each backup |
| GUI check | `gui-check.ps1` gains the Move page: entries, review tree, progress, results |
| Manual (owner) | `docs/testing/move-checklist.md`: the real backup and restore, item by item, with what to look at |
Restore never runs for real on the dev PC: the test scripts refuse a real target.

---

## 14. Build phases (one release at the end)
Sizes: S < half a day, M about a day, L 2-3 days. Every task test-first, one commit per task, `regress -Level fast`
green before each commit. Each phase ends with a gate. "Done when" is the test that proves the task.

### Phase 0 - Groundwork and spikes
| # | Task | Done when |
|---|---|---|
| 0.1 | Merge the 2026-11-27 design and plan into main | Linked from here (done) |
| 0.2 | `CaseRun`: one case-folder lifecycle (create, work folder, reopen for top-up/restore, cleanup) for scan, history, gallery (M) | Existing tests green; reopen test |
| 0.3 | Move the drive search (`FindSaveDrives`, `RankSaveDrives`, old-drive finding) from `App/Views/WindowsDrives` to Core; shared picker control for the pages (M) | Pages and CLI use it; GUI check green |
| 0.4 | Job page helper (busy state, progress, cancel, memory, results) (M) | Three pages use it, behaviour unchanged |
| 0.5 | One version/elevation source (S) | Duplicates removed |
| 0.6 | Spike: elevated winget: scopes, App Installer missing/unregistered, found via the package API, agreements, exit codes, import flags (M) | `docs/spikes/winget-elevated.md` answers each case |
| 0.7 | Spike (owner's new PC or a clean VM by hand): SAC switch in this build; unsigned EXE; `restore-manual.ps1` in Constrained Language Mode (S) | `docs/spikes/smart-app-control.md`; section 9 confirmed |
| 0.8 | Spike: `RegLoadAppKey` redirected hive; writes to `HKEY_USERS\<SID>` elevated; SeRestorePrivilege owner setting; restore point frequency (S) | `docs/spikes/registry-target.md` |
| 0.9 | Spike: Win11 `start2.bin` on the same build; desktop icon positions vs sign-out; admin EXE from a logon task (S) | Keep or drop the automatic parts of 7.5; sign-in task confirmed |
| 0.10 | Spike: throughput to exFAT USB (100,000 small files and one 10 GB file; 1-8 readers, 1-2 writers) (S) | Reader/writer counts and batch size chosen for 1.9b |
**Gate 0:** full level green; spikes written; this plan updated with their results.
**Spike results (2026-11-28):** [winget-elevated](../spikes/winget-elevated.md), [registry-target](../spikes/registry-target.md),
[start-pins-signin-task](../spikes/start-pins-signin-task.md), [exfat-throughput](../spikes/exfat-throughput.md)
(measured on NTFS with 20,000 files and 1 GB because VHDs need admin: start with 4 readers, 2 small-file writers + 1
large-file writer, 4 MB buffers, flush per file, journal batch 500 rows or 1 s, in a `CopyTuning` record; 7.3 re-checks
on the exFAT smoke VHD and a real USB drive at 100,000 files / 10 GB). Spike 0.7 waits for the owner's new PC or a VM.
Old-drive finding lives in `PCPorter.Collectors/Offline/OldDrives.cs` (it needs Collectors types); save drives in
`PCPorter.Core/Drives/SaveDrives.cs`.

### Phase 1 - Backup engine
| # | Task | Done when |
|---|---|---|
| 1.1 | `PCPorter.Migration` project + tests project (S) | Builds, empty test passes |
| 1.2 | `FileHasher` (xxHash3 streaming) (S) | Known vectors; large file streamed |
| 1.3 | `BackupStore` (backup.db schema v1, name map, batching; opened as untrusted when not ours) (M) | Round-trip rows; upgrade path |
| 1.4 | `TargetDrive` policy (format table 5.2, cluster-aware estimate, free-space re-check, exFAT dirty bit) (M) | Table tests on the smoke VHDs |
| 1.5 | Quarantine classifier (S) | Extension, MZ header, macro, image cases |
| 1.6 | Rule-file loader + `SecretPaths` classifier (M) | Schema tests; hostile rule files rejected |
| 1.7 | Exclude rules (5.5) + AppData allowlist/denylist from rule files (M) | Fixture tree -> expected plan |
| 1.8 | Copier (`.partial`, rename, timestamps last, `\\?\`, read retries, no-recall open) (M) | Fault-injecting writer tests |
| 1.9a | Enumerator (links recorded, hard-link groups, placeholders by attribute, case and reserved-name map) (M) | Fixture edge cases |
| 1.9b | Parallel copy (counts from spike 0.10) (M) | Same result as serial; speed test |
| 1.9c | Resume and top-up (S) | Interrupted run completes; top-up copies only changes |
| 1.9d | Pause, unplug (same serial, dirty bit, re-verify last rows), disk full (M) | VHD dismount and full-drive tests |
| 1.9e | Sleep block, ETA, progress events (S) | Unit tests on the ETA model |
| 1.10 | Sidecars (ACL SDDL + ADS incl. Zone.Identifier) (S) | NTFS and exFAT targets |
| 1.11 | Sources: VSS per NTFS/ReFS volume, live copy of exFAT/FAT volumes, offline drive, image files (VHD/VHDX/Windows Backup, mounted read-only) (M) | Old drive fingerprint unchanged |
| 1.12 | Verify (quick sizes / full re-hash) (S) | Flipped byte found |
| 1.13 | Fixture edge cases on `OldPcDrive` (section 13) (M) | Fixture builds them |
| 1.14 | Pre-flight checks (5.3: target, source disk health, VolumeSafety, BitLocker, battery, cloud folders) (M) | Each refusal/warning tested |
**Gate 1:** fixture backup to a temp NTFS folder and the smoke VHDs (NTFS, exFAT) passes; unplug/full/resume smoke
checks pass; old drive fingerprint unchanged.

### Phase 2 - Backup items
| # | Task | Done when |
|---|---|---|
| 2.1 | `IMigrationItem` contract + registry; `ITargetSystem` **interface** (operation kinds Registry/File/ActsAsCaller) and `FakeTargetSystem` (M) | Contract tests with a dummy item |
| 2.2 | Files item (users, Public, other drives, finder; secrets routed by `SecretPaths`) (M) | Fixture payload |
| 2.3 | Apps item: apps.json, winget ids from `InstalledApp.WingetId` (reliable vs "probably"), winget-import.json, user-only package list (M) | Golden payload |
| 2.4 | UserAssist last-used parser (S) | ROT13, counts, hostile input |
| 2.5a | Ludusavi manifest parser (`<winAppData>`, `<storeUserId>`, registry entries) + bundled snapshot (M) | Parser tests on manifest samples |
| 2.5b | Per-app rule engine (7.3 first set) (M) | Each rule against the fixture |
| 2.5c | Steam/Epic libraries (S) | `appmanifest_*.acf` round trip |
| 2.6a-h | Windows settings export, one task per group (same groups as 4.4a-h) (8 x S) | Golden JSON per group |
| 2.7 | Browser item: bookmarks HTML, extensions list, guided password export pickup (CSV moved, deleted without Recycle Bin) (M) | Fixture browsers |
| 2.8 | Secrets item (Wi-Fi, PFX, ssh, VPN; live only; private work folder) + exFAT warning (M) | Canary test |
| 2.9 | Checklist data (7.7) incl. live-only entries for dead drives (M) | Golden checklist |
| 2.10 | Desktop "photo" (screenshots + icon layout) (S) | Files written |
| 2.11 | Move plan preview model (needs the items) (M) | Preview of the fixture |
**Gate 2:** fixture backup produces every item's payload; payload golden tests (scrubbed).

### Phase 3 - Restore engine
| # | Task | Done when |
|---|---|---|
| 3.1 | `RealTargetSystem` + redirected test mode (temp root + `RegLoadAppKey` hive, per spike 0.8) (L) | Same tests as the fake pass on the redirected target |
| 3.2 | `IBackupReader`: folder + old drive + image file (M) | Same plan from each |
| 3.3 | Defender pre-scan (admin-owned signed `MpCmdRun`; passive/off handled) + online revocation re-check for opted-in files (M) | Blocked entries; passive path |
| 3.4 | User pairing (ProfileList only; new accounts -> Finish my move; real folders from User Shell Folders; OneDrive target warning) (M) | Pairing cases |
| 3.5 | Review model (dry run from every item's Preview; `--plan-only`) (M) | Zero writes asserted |
| 3.6 | Journal, undo store (secret-marked copies), restore point (frequency value, confirmation) (L) | Undo byte-identical |
| 3.7 | Run orchestration (order of section 8, pause/cancel, retry failed) (M) | Order tests |
| 3.8 | Sign-in task (admin-only EXE copy, hash check, logon task, removal) + reboot resume (M) | Task created and removed in the fake |
| 3.9 | File ownership (SeRestorePrivilege), inherited ACLs, Zone.Identifier re-applied, conflicts (M) | Owner SID on the redirected NTFS target |
**Gate 3:** round trip fixture -> fake target -> undo is byte-identical; plan-only writes nothing.

### Phase 4 - Restore items
| # | Task | Done when |
|---|---|---|
| 4.1 | Files restore (pairing, folder mode, conflicts, other drives) (M) | Fake + redirected |
| 4.2a | winget runner (`ExitCodeMap`, timeouts, scopes, per spike 0.6) (M) | Exit-code table test |
| 4.2b | Apps restore: winget, Store, vendor links, user-only packages to the checklist, shortcuts for installed apps (M) | Fake runner records the calls |
| 4.3 | Per-app data restore (close processes, overwrite with undo, after install) (M) | Each rule restores and undoes |
| 4.4a-h | Windows settings restore + undo, one task per group: appearance; Explorer/Quick Access; input; region/language; accessibility; environment/fonts; power/sound; startup apps + scheduled tasks (8 x S/M) | Per group: restore, undo, ActsAsCaller routing |
| 4.5 | Wi-Fi, network printers, mapped drives, VPN, hosts merge (M) | Fake + routing when the accounts differ |
| 4.6 | Best effort: Start pins (per spike), taskbar XML (journalled, removed), default-apps checklist, desktop photo compare, sign-out-first group (M) | Undo removes the XML |
| 4.7 | Browser imports (guided pages, CSV deletion), password-manager option (M) | CSV gone afterwards |
| 4.8 | Finish my move for other users and new accounts (files + settings) (M) | Second-user scenario |
| 4.9 | Secrets folder deletion step (incl. undo copies) (S) | Nothing secret left |
**Gate 4:** every item restores into the fake and the redirected real target, and undoes cleanly.

### Phase 5 - Reports, checklists, manual fallback
| # | Task | Done when |
|---|---|---|
| 5.1 | Backup.html (M) | Golden |
| 5.2 | Migration.html (shared report kit) (M) | Golden |
| 5.3 | CHECKLIST.html (static) + deep links (S) | Golden |
| 5.4 | HOW-TO-RESTORE.txt (SAC section, elevated robocopy /B lines, secret copy lines, winget import line) + `restore-manual.ps1` for Constrained Language Mode (M) | Script test in CLM restores fixture files to a temp root |
| 5.5 | Did-we-miss-anything checker (M) | Fixture vs fake target |
| 5.6 | Before-you-wipe checklist (S) | Golden |
**Gate 5:** report goldens; the manual fallback restores the fixture's files from a backup whose ACL names unknown SIDs.

### Phase 6 - App and CLI
| # | Task | Done when |
|---|---|---|
| 6.1 | Home tile + Move page (three entries + Finish my move) on the job page helper (M) | GUI check |
| 6.2 | Backup wizard: drive, pre-flight, preview, before-you-back-up, run, verify, result (L) | GUI check |
| 6.3 | Restore wizard: source, scan, pairing, review tree, run, results, undo (L) | GUI check |
| 6.4 | CLI `backup`, `restore`, `verify`, `undo` (replace the stub) (M) | CLI tests |
| 6.5 | Accessibility + page memory for half-done runs (M) | Narrator announcements; resume after app restart |
**Gate 6:** GUI check covers the Move page; CLI tests green.

### Phase 7 - Hardening and release
| # | Task | Done when |
|---|---|---|
| 7.1 | Smoke: live VSS backup to VHDs, unplug, full, verify, top-up, plan-only restore (M) | `scripts/regress/smoke-move.ps1` run by hand as admin is green (the tier-4 task must not run test DLLs from the user-writable repo; live VSS runs as library tests, the CLI covers `--offline`; the 4 GB sparse file moves to the move checklist) |
| 7.2 | Hostile-input tests for every new parser (UserAssist, rule files, bookmarks, Ludusavi manifest, a stranger's backup.db) (M) | No hang/crash |
| 7.3 | Performance re-check at the spike 0.10 sizes; ETA accuracy (S) | Within 20% of the estimate |
| 7.4 | `docs/testing/move-checklist.md` for the owner's real move (S) | Reviewed with the owner |
| 7.5 | README/HOW-TO-RUN updates; release notes (S) | Written |
| 7.6 | Release gate (full + release levels, package through the tested-build gate, no personal strings) (S) | Tested zip built; published only on the owner's go-ahead |
**Gate 7:** release level ALL PASSED; the owner runs the manual move checklist on the real old and new PC.

---

## 15. Risks and how they are handled
| Risk | Handling |
|---|---|
| Smart App Control blocks unsigned PCPorter on the new PC | Off-restore-on path if the build allows; manual path (section 9); spike 0.7; signing decision open |
| winget from an elevated process (scopes, msstore, unregistered App Installer) | Spike 0.6 before 4.2; checklist fallback per app |
| Settings land on the wrong account (UAC with another admin's password) | Operation kinds; ActsAsCaller routed to Finish my move; rule 10 test |
| OneDrive folder backup on the new PC | Real folders from User Shell Folders; size vs cloud space warning |
| Restore is not tested for real by automation | Redirected real target (files, owners, private hive); owner's manual checklist; plan-only on the real backup first |
| Per-user settings for users not signed in | Finish my move at their sign-in; never load another user's hive |
| exFAT surprises (no journal, clusters, names) | Format table tests on real VHDs for every save path |
| Large backups on slow USB drives | Throughput spike, ETA, pause/resume, top-up, verify later |
| Installers forcing reboots | Journal + Continue + admin-only sign-in task |
| Restore point silently not made (24-hour limit) | Frequency value set for the run; new point confirmed |
| Start pins / default apps blocked by Windows | Best effort + checklist; spike 0.9 |
| DPAPI-bound data (browser stores, Teams, WhatsApp; all secrets on a dead drive) | Never copied as if it works; checklist |
| Game save rules data licence (Ludusavi CC BY-NC-SA) | Personal, non-commercial use; attribution in the notices |

## 16. Out of scope (this release)
PC-to-PC over the network; failing-disk imaging (ddrescue-style); moving apps without an installer; ARM64-specific
installer selection beyond what winget does; encrypted backups; signing; WinPE boot media; reading DPAPI data from a dead
drive.

---

## 17. Independent review (2026-11-28): findings and where they are fixed
Six findings rest on remembered Windows behaviour rather than a test: an admin EXE from RunOnce (11), SAC in Windows
Sandbox (22), the 24-hour restore point limit (9), `Bob.<PC>` profile folders (4), listing `Program Files\WindowsApps`
(16), Explorer rewriting icon positions at sign-out (15). The phase-0 spikes confirm them; the design no longer depends
on any of them.

| # | Finding | Fixed in |
|---|---|---|
| 1 | SAC can be switched back on in current builds; unsigned scripts may run in Constrained Language Mode | 9; spike 0.7; task 5.4 |
| 2 | Wrong winget exit codes | 8.1 `ExitCodeMap`; task 4.2a |
| 3 | No `winget export` on the old PC (elevated; the matcher never runs winget) | 7.2; task 2.3 |
| 4 | Files for accounts that never signed in | 7.1 pairing rules; tasks 3.4, 4.8 |
| 5 | OneDrive folder backup on the new PC | 7.1; task 3.4 |
| 6 | The backup's NTFS ACL blocks the manual path | 7.1, 7.8, 9 (robocopy /B, elevated copy lines); task 5.4 |
| 7 | Only registry writes were routed to the right user | 7.4 operation kinds; rule 10; tasks 2.1, 4.4, 4.5 |
| 8 | Mark of the Web dropped | 6; task 3.9 |
| 9 | Restore point may not be created | 8; task 3.6 |
| 10 | Owner change needs SeRestorePrivilege | 8; task 3.9 |
| 11 | RunOnce unreliable and unsafe | 8 sign-in task; rule 13; task 3.8 |
| 12 | Dead-PC (DPAPI) limits not stated | 2, 7 legend, 7.4, 7.6, 7.7; task 2.9 |
| 13 | Secrets leaking into `files\`, Downloads, undo, temp | 5.5 `SecretPaths`; 7.8; tasks 1.6, 2.7, 2.8, 4.9 |
| 14 | "Keep both" breaks per-app data | 7.3 overwrite with undo; task 4.3 |
| 15 | Values Explorer rewrites at sign-out | 7.4 sign-out-first group; task 4.6; spike 0.9 |
| 16 | Elevated winget specifics; import flags; user-only packages | 8.1, 7.2, 9; spike 0.6 |
| 17 | Opt-in signed files without revocation | 6; task 3.3 |
| 18 | VSS on exFAT/FAT volumes; placeholders downloading | 5.3; tasks 1.8, 1.9a, 1.11 |
| 19 | Names exFAT/Win32 cannot hold | 5.2 name map; tasks 1.3, 1.9a |
| 20 | Phase dependency order | 14: loader 1.6 before excludes 1.7; `ITargetSystem` interface in 2.1; preview 2.11 |
| 21 | Tasks too big | 14: 1.9a-e, 2.5a-c, 2.6a-h, 4.2a-b, 4.4a-h |
| 22 | Throughput and SAC test environment too late | Spike 0.10; spike 0.7 on a real PC or VM |
| 23 | exFAT dirty after unplug; Defender passive | 5.2, 5.4, 6; tasks 1.9d, 3.3 |
| 24 | Drive search in the App project; rule 10 keys; taskbar XML undo | Task 0.3; rule 10; 7.5 |
