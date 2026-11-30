# Lessons

## Editing files from scripts
- Python/bash heredocs mangle C# escapes: `\n` became a real newline in a C# string, `\\\\` in a test lost backslashes.
  Rule: use the Edit/Write tools for any C# text that holds backslashes or `\n`; use scripts only for plain text swaps.
- After any scripted edit, build before committing. A "0 errors" build that ran before the edit proves nothing.

## Test fakes
- Tightening a shared fake (exact WMI class match) broke 26 tests that registered query fragments.
  Rule: check how existing tests call a TestKit fake before changing its matching rules; prefer a stricter-but-compatible rule
  (whole-word) over a breaking one.

## Elevated runs
- UAC prompts can sit hidden behind other windows. When an admin step is pending, check for `consent.exe` and tell the user
  to look for the prompt instead of waiting silently.

## Reports from in-memory scan items
- The items in `ScanRunResult` are NOT redacted (only the DB/JSON copies are). Anything rendered from them must go through
  `Redactor.Redact` before HTML encoding.

## Same mistake twice
- A Python edit of a C# regex silently did nothing (the `\(` escapes did not match) right after writing the rule above.
  Rule: for any line containing a backslash, use the Edit tool, full stop, and grep afterwards to confirm the change landed.

## Running the elevated EXE for testing
- A background launcher "completing" does not mean UAC was approved (bash `&` returns at once). Check for `consent.exe`
  and for the run's own output file before saying the run started.
- `cmd start /wait` reports exit code 0 for a GUI-subsystem EXE whatever it returns; use PowerShell (`& exe ... | Out-File`;
  `$LASTEXITCODE`) to read real exit codes. Windows PowerShell's Out-File writes UTF-16, so `grep` on it finds nothing.
- Read the real report in a browser (headless Edge screenshot) after every report change: the wording contradictions
  (banner vs row labels vs heading) were invisible in unit tests.

## Shell and Python strings are scripted edits too
- A bash heredoc turned a C# char literal of two backslashes into one, and a Python edit of todo.md died on a backslash
  path. New files go through Write and edits through Edit whenever a backslash is involved, including docs.

## Fixtures find what unit tests miss
- The tier-3 fake drive found two bugs on its first run that 750 unit tests missed, because it runs the REAL signature
  checker and the REAL case.db together. When a rule depends on two components (signature status x path rules, item
  key x database primary key), test them together at least once.

## Port, don't approximate
- The winget name matcher was "close to winget's rules" and missed real cases (s.r.o., Build 3211, brackets). Porting
  winget's actual regexes and checking them against winget's own 1,137 test cases matched 100% on the first run.
  When a project mirrors another tool's behaviour, fetch that tool's source and test data instead of guessing.
- Python heredocs with Windows paths fail too (\U escapes). Third time: Edit tool for anything with a backslash.

## Backslashes: fourth time
- A sed edit wrote `scripts\regress.ps1` into a normal C# string, where `\r` is a carriage return. It compiled, so only
  review caught it. Rule, before ANY sed/python/heredoc edit: if the old or new text contains a backslash, stop and
  use Edit/Write. In C# strings, prefer forward slashes in user-facing paths to scripts.

## Scripts that run on the target PC: test them in Windows PowerShell 5.1 (2026-11-27)
- The target PC may only have powershell.exe 5.1. baseline.ps1 worked in pwsh 7 but failed in 5.1 twice:
  "$label:" parses as a drive-qualified variable (use ${label}:), and ConvertFrom-Json in 5.1 rejects a JSON object
  with an empty key "" (pwsh 7 accepts it). Rule: run every shipped script with `powershell.exe -NoProfile -File`
  before packaging; never write empty or null dictionary keys to JSON.

## Check the binary, not just the source, before anything goes public (2026-11-27)
- The source was scrubbed before the repo went public, but the published EXE still held the build folder (Windows user
  name, OneDrive tenant) in five embedded PDB paths. Fixed with PathMap in Directory.Build.props. Rule: before
  publishing a release, search the EXE's bytes (ASCII and UTF-16) for the user name, tenant and machine name.

## Timing tests measure from the event, not from the start (2026-11-27)
- A "stops within 2 s of Cancel" test started its stopwatch before the work began, so shell start-up under the full
  parallel test run (2.6 s) failed it. Rule: in latency tests, record the moment the trigger fires (token.Register)
  and assert on the time after it; and never trust a sub-agent's "ALL PASSED": rerun it.

## PowerShell array literals and + (2026-11-27)
- In `@('a' + "b", 'c')` the comma binds before `+`, so string concatenation inside an array literal silently builds
  the wrong list. It mangled three template edits during the gap-closure work. Rule: build strings first (or wrap each
  element in parentheses), and never edit templates through PowerShell string building; use Edit/Write.

## Never hand attacker-controlled side files to SQLite (2026-11-27)
- DbSnapshot copied a browser's `-journal` next to its copy and opened the copy read-write. SQLite rolls back a hot
  journal, and a journal's super-journal name makes SQLite DELETE that file: an infected old drive could delete any
  file with admin rights. Rule: copy only the database and `-wal`; never `-journal`; prefer `immutable=1`/read-only
  opens for untrusted databases. And a security test must fail before the fix: the first version passed because SQLite
  silently deleted the junk journal, so assert on what PCPorter reads (SourceFiles.Observe), not on what is left.

## exFAT/FAT32 drives reject some file queries (2026-11-28)
- `GetFileInformationByHandleEx(FileAttributeTagInfo)` fails on exFAT/FAT32 (most USB backup drives ship exFAT), so the
  save-folder check refused every USB drive: "could not check where this folder really is". Found by the owner on a real PC.
- Rule: every Win32 file query on the SAVE side needs a fallback that works on exFAT/FAT32 (here: plain attributes from
  `GetFileInformationByHandle`, an unknown reparse point still fails closed). "Not verifiable here" items in a plan are
  real risks: ask the owner to try them on real hardware before calling the release done.

## Test harness gotchas (2026-11-28)
- Taking a disk offline/online (to make it read-only) drops its drive letter: re-assign it before using the path.
- Headless Edge can write its output and never exit: every external GUI process in a test needs a timeout and a kill.
- Never name a PowerShell parameter `$Profile` (automatic variable); never edit CRLF scripts with Git Bash `sed -i`
  without checking the line endings afterwards.

## Mutation tests: restoring a file can leave the mutated DLL in place (2026-11-28)
- A mutation was undone with `Copy-Item backup.bak file -Force`, which keeps the backup's older write time. MSBuild saw
  the mutated DLL as newer than every source and did not rebuild, so the full regression ran the mutation and failed.
- Rule: after restoring a mutated file, set its write time to now (or build with `--no-incremental`) and rerun the
  test that caught the mutation before running the full regression.

## Backslashes: fifth time, and the invisible character (2026-11-29)
- A Python heredoc edit turned `Split('\')` into `Split('\')` (a broken C# literal); it only failed because it did
  not compile. A `'﻿'` typed into a written file arrived as the invisible character itself. Rule unchanged and
  absolute: any text with a backslash goes through Edit/Write; write odd characters as `(char)0xFEFF`, never escapes.

## Waiting for a long background run (2026-11-29)
- Monitors on a buffered output file (`Select-Object -Last`) fire nothing until the end and expire every 5 minutes;
  a dozen of them only cost turns. Rule: wait with one foreground PowerShell loop (`Start-Sleep` up to ~9 minutes)
  on the run's own result line, and never edit sources while a regression that builds from the tree is running.

## Python heredocs with backslashes: sixth time (2026-11-29, Phase 6)
- A Python heredoc edit with Windows paths and C# escapes failed again during the wizards' work. Rule unchanged: every
  edit of text that holds a backslash goes through the Edit tool (new files through Write); scripts only for plain swaps.

## Two wizards on one page share x:Names: their UIA automation IDs must not (2026-11-29, Phase 6)
- The backup and restore wizards both have StepTitle, NextButton, Status...; WPF uses x:Name as the AutomationId, so
  the GUI check found the hidden wizard's control. Rule: every control of the restore wizard that the backup wizard
  also has carries an explicit AutomationProperties.AutomationId starting with "R" (RStepTitle, RNextButton, RStatus);
  check new controls of either wizard for a clash before using them in gui-check.ps1.

## The GUI check's live-region recorder misses events while it walks a big subtree (2026-11-29, Phase 6)
- A step title's LiveRegionChanged was "lost" every run: the check walked the selection tree (FindAll on descendants)
  while the event arrived. Drained first, the same event was there. Rule: drain the recorder before any FindAll over a
  large part of the window, and raise announcements for a just-shown element after layout (LiveStatus.SetAfterLayout).

## Phase 5 test harness (2026-11-29)
- The fixture holds a sparse file of over 4 GB: anything that copies the backup with a plain tool (robocopy) writes it
  in full and timed out under the parallel run. Rule: tests that copy the fixture's backup leave files of 1 GB or more
  out (as the fake target does) and keep the big file a smoke step.
- icacls refuses a SID it cannot name ("No mapping between account names and security IDs"); write ACLs that name the
  old PC's accounts with .NET (DirectorySecurity + SecurityIdentifier), then `icacls /reset /T` to make children inherit.
- `__PSLockdownPolicy` as a process variable does not put Windows PowerShell 5.1 in Constrained Language Mode (only the
  machine-wide one does, which we never set): set `$ExecutionContext.SessionState.LanguageMode` in the child session,
  and prove it (a .NET call fails, the script prints its mode).

## System.Text.Json strictness has gaps (2026-11-29, Phase 7)
- `JsonSerializerOptions.Strict` / `RespectNullableAnnotations` does not check generic element types: `"files": [null]`
  reached the rule loader as a null string and crashed it past its RuleFileException catch. Untrusted JSON lists need
  the `UntrustedJson.NoNullElements` converter.
- `RespectRequiredConstructorParameters` also requires nullable constructor fields, which payloads written with
  `WhenWritingNull` leave out: it broke about 60 tests. Use `UntrustedJson.RequireNonNullableParameters` instead.

## Elevated checks stay out of the agent's runs (2026-11-29, Phase 7)
- The release level starts the elevated PCPorterSmoke task when its copy of smoke.ps1 matches. An unelevated agent
  run uses `regress.ps1 -Level release -SkipElevated`; the elevated parts (tier 4, smoke-move.ps1) are the owner's.

## 2026-11-29: never run the published PCPorter.exe from this shell
- The EXE's manifest is requireAdministrator: starting it at all (even `--version`) from the non-elevated shell puts a
  UAC prompt on the owner's screen. Read the version from the file instead:
  `(Get-Item C:\PCPorter-dist\PCPorter\PCPorter.exe).VersionInfo.ProductVersion`.
- The only admin runs are ones the owner asked for (Start-Process -Verb RunAs for the smoke run, after they say yes).
