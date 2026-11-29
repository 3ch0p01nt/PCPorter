# Move to my new PC: every check the automated levels leave out

Collected for task 7.1 from the move plan ([2026-11-28-move-to-new-pc.md](../plans/2026-11-28-move-to-new-pc.md),
sections 5, 12, 13 and the phase gates), the spike notes' "to confirm later" lists ([spikes](../spikes/)) and the
commit messages of Phases 0-6. Each item says where it is checked:

- **smoke script**: `scripts\regress\smoke-move.ps1`, run by hand in an administrator PowerShell 7 on the dev PC
  (throwaway virtual drives and a planted test folder only). The check names it prints are given in brackets.
- **move checklist (VM/new PC)**: [move-checklist.md](move-checklist.md), on a clean VM or the owner's new PC. Anything
  that restores for real, signs in or out, installs apps or changes Windows settings lives here: the dev PC never
  gets a real restore.
- **by eye**: looked at by a person (a page, a window, a message).

How to run the smoke script:

```powershell
# administrator PowerShell 7, in the repo folder; publish first so part B tests the current build
dotnet publish src\PCPorter.App -p:PublishProfile=win-x64 -o C:\PCPorter-dist\PCPorter
pwsh -File scripts\regress\smoke-move.ps1
```

It prints PASS/FAIL/SKIP per check and writes `C:\PCPorterCases\regress\smoke-move-<time>\result.json`. Without
administrator rights it refuses (exit 4); `-DryRun` runs only the parts that need no drives.

## Phase 0 - groundwork and spikes
| Item | Where |
|---|---|
| 0.7 Smart App Control: is the switch there on this build, can it be turned back on, does the unsigned EXE start, does `restore-manual.ps1` run in Constrained Language Mode | move checklist (VM/new PC), section 2 |
| 0.10 Throughput on exFAT: the reader/writer matrix on the exFAT smoke VHD and a real USB 3 stick; per-file flush cost with Quick removal vs Better performance (read the policy only); `backup.db` commit rate on exFAT | by eye (owner, with a USB stick); the NTFS numbers are in `PerfRecheckTests` (release level) |
| 0.10 Re-run on a PC without third-party endpoint security (the small-file ceiling) | by eye (owner's new PC, optional) |
| 0.6 winget from an elevated process: `winget --info` and one real install by full path, the same install again (`0x8A150061`, `0x8A15002B`), a package without a Scope (`0x8A150010`), an MSI that returns 3010 | move checklist (VM/new PC), section 6 |
| 0.6 Clean VM straight after OOBE: App Installer registered or not before the first Store update | move checklist (VM/new PC), section 6 |
| 0.6 Arm64 package selection | not covered (no Arm64 PC; plan 16 leaves it to winget) |
| 0.8 Elevated write and delete of a test value under `HKU\<signed-in SID>` and `<SID>_Classes`, also when the elevated account is another admin | move checklist (VM/new PC), section 7 (a settings restore and its undo) |
| 0.8 Per-thread SeRestorePrivilege: owner = paired user on a new file | move checklist (VM/new PC), section 7 (file owners after the restore) |
| 0.8 Restore point frequency 0: a new point is made and confirmed, the value is removed afterwards | move checklist (VM/new PC), section 7 |
| 0.9 Sign-in task: no UAC prompt at the next sign-in (on battery too); a standard user gets no task | move checklist (VM/new PC), section 8 |
| 0.9 `ConfigureStartPins` at user scope honoured at the next sign-in, pins kept after the value is removed | move checklist (VM/new PC), section 8 |
| 0.9 Desktop icon positions from the elevated process survive sign-out and sign-in | move checklist (VM/new PC), section 8 |
| 0.9 The new PC's Windows edition and build (decides `applyOnce`) | move checklist (VM/new PC), section 1 |

## Phase 1 - backup engine
| Item | Where |
|---|---|
| 1.4 Format table on real volumes: NTFS and exFAT allowed, FAT32 refused | smoke script [A: A FAT32 drive is refused...; B: a FAT32 drive is refused] |
| 1.4 / 5.3 A full drive: refused up front or paused, with a plain message; the next run finishes once there is room | smoke script [A: A drive that fills up pauses the run...; B: a full drive...] |
| 1.4 / 5.3 A write-protected drive is refused with a plain message | smoke script [A: A read-only drive is refused...; B: a read-only drive is refused] |
| 1.9d Unplug mid-copy (VHD detached and attached again): same serial, dirty bit read, last copies re-verified on exFAT, the run resumes | smoke script [A: An exFAT drive unplugged mid copy resumes...] |
| 1.9d A real USB drive pulled out mid-copy (not a VHD) | move checklist (VM/new PC), section 3 (optional) |
| 1.9c Top-up copies only what changed | smoke script [A: Verify finds a flipped byte and a top-up...; B: top-up on NTFS/exFAT] |
| 1.11 Live backup with a real VSS snapshot; a file held open by another program is read from the snapshot | smoke script [A: A live backup reads an open file from the snapshot...] |
| 1.11 Live backup of the whole PC (all profiles, the real excludes, hours of copying) | move checklist (VM/new PC), section 3 (the owner's real backup) |
| 1.11 A VHD image of an old PC attached read-only (the real `AttachVirtualDisk`), backed up, image unchanged | smoke script [A: A VHD image of an old PC is attached read only...] |
| 1.11 A Windows Backup system-image folder as the old PC | by eye (only if the owner has one) |
| 1.12 Verify finds a flipped byte (library and CLI) | smoke script [A: Verify finds a flipped byte...; B: verify finds the flipped byte] |
| 1.13 The fixture's sparse file over 4 GB on a real writer (the fast level skips files over 1 GB) | move checklist (VM/new PC), section 3 (a big video or VM file in the real backup); not in the smoke script: it does not fit the test drives |
| 1.14 Pre-flight on real hardware: disk health/wear warnings, battery under 50%, BitLocker-locked old drive, OneDrive folders | move checklist (VM/new PC), section 3; by eye for the messages |
| Hard rule 8: every save-side file system call works on exFAT | smoke script (part A and B on the exFAT drive) |

## Phase 2 - backup items
| Item | Where |
|---|---|
| 2.8 Secrets from the running PC (Wi-Fi keys, certificates, SSH, VPN) on a real PC; the exFAT warning | move checklist (VM/new PC), sections 3 and 9 |
| 2.10 Desktop photo (screenshots and icon layout) from the running old PC | move checklist (VM/new PC), section 3; by eye (the screenshots look right) |
| 2.6 Settings export on the real old PC (wallpaper, theme, keyboard, region...) | move checklist (VM/new PC), sections 3 and 7 |
| 2.7 Guided password export pickup: the CSV is moved and deleted without the Recycle Bin | move checklist (VM/new PC), section 3 |

## Phase 3 - restore engine
| Item | Where |
|---|---|
| 3.3 Defender pre-scan with the real `MpCmdRun`; passive Defender path ("I scanned it myself") | move checklist (VM/new PC), section 5 |
| 3.4 User pairing on a real new PC, including a OneDrive-backed Documents folder (the warning) | move checklist (VM/new PC), section 5 |
| 3.5 `restore --plan-only` from each backup writes nothing | smoke script [B: restore --plan-only from the NTFS/exFAT backup]; move checklist section 5 (on the real backup, first) |
| 3.6 Restore point made and confirmed; undo of a real run | move checklist (VM/new PC), section 7 |
| 3.8 Sign-in task created, starts the admin-only hash-checked copy, removed afterwards; reboot resume | move checklist (VM/new PC), section 8 |
| 3.9 File owners, inherited permissions and Mark of the Web on the real new PC; large files through the real writer | move checklist (VM/new PC), section 7 |

## Phase 4 - restore items
| Item | Where |
|---|---|
| 4.2 Real winget installs from the review (machine scope, the user-scope retry, a Store app, checklist lines for the rest) | move checklist (VM/new PC), section 6 |
| 4.3 Per-app data over a fresh install (the app closed first), and its undo | move checklist (VM/new PC), section 6 |
| 4.4a-h Each settings group restored into the signed-in user and undone | move checklist (VM/new PC), section 7 |
| 4.5 Wi-Fi joins without typing the key; printers, mapped drives, VPN, hosts | move checklist (VM/new PC), section 7 |
| 4.6 Start and taskbar pins, default-apps checklist, desktop photo compare, the sign-out-first group | move checklist (VM/new PC), section 8; by eye |
| 4.7 Browser imports with the temporary password CSV (gone afterwards) | move checklist (VM/new PC), section 9 |
| 4.8 Finish my move for a second account and a new account | move checklist (VM/new PC), section 10 |
| 4.9 Deleting the secrets folder (and the marked undo copies) | move checklist (VM/new PC), section 12 |

## Phase 5 - reports and the manual path
| Item | Where |
|---|---|
| 5.1-5.3, 5.6 Backup.html, Migration.html, CHECKLIST.html (tick boxes kept, `ms-settings:` links open), BEFORE-YOU-WIPE.html read well in a browser | by eye (the GUI check renders them; read them once on the real backup) |
| 5.4 HOW-TO-RESTORE.txt and `restore-manual.ps1` on a PC where PCPorter cannot run (SAC on) | move checklist (VM/new PC), section 2 |
| 5.5 Did we miss anything? on the real new PC; Fix and Open setting | move checklist (VM/new PC), section 11 |

## Phase 6 - app and CLI
| Item | Where |
|---|---|
| 6.1-6.3 The Move page and both wizards on the packaged EXE (light and dark theme, window sizes, Back/Next, MB/s, ETA, Pause/Resume/Cancel, taskbar progress) | by eye (`docs/testing/manual-checklist.md`; `gui-check.ps1 -Only Move` covers the debug build) |
| 6.5 Narrator reads the step titles and progress | by eye |
| 6.5 A half-done backup or restore reopens after closing PCPorter (and after a reboot) | move checklist (VM/new PC), sections 3 and 8 |
| 6.4 CLI `backup`/`verify`/`restore --plan-only` from the published EXE | smoke script [part B]; `restore` and `undo` for real: move checklist (VM/new PC), section 7 |
| 6.4 Ctrl+C on a running CLI backup (exit 6, resumable) | by eye (an elevated child cannot be sent Ctrl+C by the script) |
