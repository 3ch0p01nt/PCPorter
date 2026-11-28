# Spike 0.9 - Start pins, desktop icon positions, sign-in task

Date: 2026-11-28. Plan sections 7.4 ("Needs sign-out first"), 7.5 (best effort) and 8 ("Reboots and the sign-in task").
Machine: dev PC, Windows 11 25H2 (26200.9711), **not elevated**. Only read-only checks were run here (file and registry
reads, `Export-StartLayout` to the scratch folder, reading icon positions). No task was created, nothing on the
desktop or Start was changed.

## Questions

1. Win11 Start pins: where is `start2.bin`, does a copy work only on the same build, what are the caveats? Is there a
   documented alternative?
2. Desktop icon positions: where are they stored, and does Explorer overwrite them at sign-out?
3. Does a scheduled task "at logon of <user>, run with highest privileges" start an admin EXE without a UAC prompt,
   while Run/RunOnce does not?
4. Keep or drop the automatic parts of 7.5.

## Findings

### 1. Start pins

- File (read here): `%LocalAppData%\Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState\start2.bin`
  (17,532 bytes on this PC; Windows 11 22H2 and later; 21H2 used `start.bin`). Undocumented binary format.
- Community reports (not Microsoft docs): copying it into the same folder works only while
  `StartMenuExperienceHost.exe` is not running (it rewrites the file from memory), on the same or a close build; pins
  for apps that are not installed are dropped; a newer build may reset or ignore it. Being undocumented, it can break
  with any feature update.
- **Documented alternative (Microsoft Learn, "Customize the Start layout", Policy CSP Start/ConfigureStartPins):**
  - Old PC (live only): `Export-StartLayout -Path <file>.json` works **without admin** (tested: 12 pins exported,
    `pinnedList` of `desktopAppLink` / `packagedAppId` entries).
  - New PC: the JSON goes into the `ConfigureStartPins` policy (user or device scope, Pro/Enterprise/Education, GPO
    registry value `Software\Policies\Microsoft\Windows\Explorer\ConfigureStartPins`). With `"applyOnce": true`
    (Windows 11 24H2 with KB5062660 and later) the list is applied once and the owner can change it afterwards;
    without it the list is re-applied at every sign-in. Pins for apps not yet installed appear once they are installed.
  - Not available on Home, and needs the old PC live (offline backups only have `start2.bin`).

### 2. Desktop icon positions

- Stored in `HKCU\Software\Microsoft\Windows\Shell\Bags\1\Desktop`, binary value **`IconLayouts`** (read here; also
  `IconSize`, `Mode`, `LogicalViewMode`, `FFlags`, `Sort`, `GroupView`, `IconNameVersion`). No `ItemPos*` values on
  this Win11 PC.
- Explorer keeps the layout in memory and writes it back when it exits / at sign-out, so a registry write made while
  Explorer runs is lost (known behaviour, not documented by Microsoft). Writing it while Explorer is stopped is fragile.
- **Documented live API (tested read-only here):** `IShellWindows.FindWindowSW(CSIDL_DESKTOP, SWC_DESKTOP)` ->
  `IServiceProvider.QueryService(SID_STopLevelBrowser)` -> `IShellBrowser.QueryActiveShellView` -> `IFolderView`.
  Read on this PC: 23 items, auto-arrange off, positions returned (`GetItemPosition`). Setting uses
  `IFolderView::SelectAndPositionItems` (`SVSI_POSITIONITEM`). Explorer then saves the positions itself at sign-out.
  This needs the user's running Explorer (ActsAsCaller) and the files already on the desktop.

### 3. Admin EXE from a logon task vs Run/RunOnce (docs)

- Microsoft Learn ("Security Contexts for Tasks", `Principal.RunLevel`): a task registered **from an elevated process**
  with `RunLevel = TASK_RUNLEVEL_HIGHEST` runs its actions with elevated privileges; with UAC on, the task starts
  without a consent prompt (the consent was the elevated registration). From a non-elevated process HIGHEST cannot be
  registered.
- With `LogonType = TASK_LOGON_INTERACTIVE_TOKEN`, `UserId = <SID>` and a `LogonTrigger` for that user, the action runs
  in the user's desktop session, so the WPF window is visible. No password is stored.
- If the paired user is a **standard user**, "highest" is just their normal token: a `requireAdministrator` EXE
  (PCPorter's `app.manifest`) then fails to start (ERROR_ELEVATION_REQUIRED, 740) and no prompt appears. PCPorter must
  only create the task when the paired user is an administrator; otherwise "Finish my move" stays a manual start.
- Task settings to set explicitly (defaults would block a laptop): `DisallowStartIfOnBatteries = false`,
  `StopIfGoingOnBatteries = false`, `ExecutionTimeLimit = PT0S` (or several hours), `MultipleInstancesPolicy =
  IgnoreNew`, a short trigger `Delay` (for example 30 s, so Explorer is up before the desktop layout is applied).
- Run/RunOnce: Windows does not start programs that need elevation from the Run keys at sign-in (known behaviour since
  Vista, not tested here). The plan already rejects them for that and for the replaceable-path reason.

## Decision for 7.5 (keep / drop)

| Part | Decision |
|---|---|
| Start pins via `start2.bin` copy | **Drop as automatic.** Keep the file in the backup (offline source) and show "Start pins from the old PC" as a list with icons. |
| Start pins via `Export-StartLayout` + `ConfigureStartPins` with `applyOnce` | **Keep as automatic** on Pro+ and Windows 11 24H2+KB5062660 or later, live backups only; journalled like the taskbar XML, removed after the first sign-in applied it, and by undo. Else the list. |
| Taskbar pins XML | Unchanged (plan 7.5). |
| Desktop icon layout | **Keep, but via `IFolderView::SelectAndPositionItems`** from the sign-in task (in the user's session, after files are restored), not by writing `IconLayouts`. Skip with a warning when the resolution or scaling differs. |
| Sign-in task | **Keep**, only when the paired user is an administrator; settings above. |

## Corrections to the plan

- 7.5: "Start pins (Win11 `start2.bin`, same build only, per spike 0.9; else a list with icons)."
  -> "Start pins: live backup -> `Export-StartLayout` JSON applied once through `ConfigureStartPins` (`applyOnce`,
  Pro+, Win11 24H2 + KB5062660 or later), journalled and removed after the first sign-in, like the taskbar XML; offline
  backup, Home or older builds -> a list with icons (`start2.bin` is kept in the backup but not copied)."
- 7.4 "Needs sign-out first": "values Explorer rewrites from memory at sign-out (desktop icon positions, taskbar
  state) are applied by the sign-in task" -> "desktop icon positions are set by the sign-in task through
  `IFolderView::SelectAndPositionItems` in the running Explorer (Explorer saves them itself); other values Explorer
  rewrites at sign-out are applied by the sign-in task or reported as best effort".
- 8 "Reboots and the sign-in task": add "the task is created only when the paired user is an administrator (a
  `requireAdministrator` EXE cannot start from a standard user's task); battery conditions off, no time limit,
  ignore new instances, 30 s delay".

## To confirm later

- [ ] Smoke VM (elevated): register the task (HIGHEST, InteractiveToken, logon trigger for the test user), sign out and
      in: PCPorter opens without a UAC prompt; on battery too. Standard-user variant: task fails with 740, as expected.
- [ ] Smoke VM: `ConfigureStartPins` written directly to `HKU\<SID>\Software\Policies\Microsoft\Windows\Explorer`
      (not by GPO/MDM) with `applyOnce: true` is honoured at next sign-in, and removing the value afterwards keeps the
      pins.
- [ ] Smoke VM: `SelectAndPositionItems` from an elevated process into the same user's Explorer (high to medium
      integrity COM call) moves icons and the positions survive sign-out/sign-in.
- [ ] Owner's new PC: Windows edition and build (decides `applyOnce` availability).
