# Spike 0.8 - Registry target, file owner, restore point frequency

Date: 2026-11-28. Plan sections 8 (target user, file ownership, restore point) and 13 ("Redirected real target").
Machine: dev PC, Windows 11 25H2 (26200), **not elevated**. All experiments ran in a temp folder and were deleted; no
HKLM, HKU or HKCU value was written.

## Questions

1. Can `RealTargetSystem` be tested against a private hive with `RegLoadAppKey` without admin? Flags and limits?
2. Can an elevated process write `HKEY_USERS\<SID>` and `<SID>_Classes` of the signed-in user?
3. Setting a file's owner to another SID: is SeRestorePrivilege needed (error 1307 without it), and how is it enabled
   for one thread only?
4. `SystemRestorePointCreationFrequency`: where, units, default, and how to confirm a new restore point.

## Method

Small C# program (`dotnet run regprobe.cs`, scratch folder): `RegLoadAppKeyW` on a new file, write/read through
`RegistryKey.FromHandle`, extra loads, `RegLoadKeyW` into HKU, owner change on a temp file, `ImpersonateSelf` +
`AdjustTokenPrivileges` on the thread token. Read-only `Get-Acl` on this user's own `HKU\<SID>` roots. Microsoft Learn
for `RegLoadAppKey`, `SRSetRestorePoint`, `SystemRestore.CreateRestorePoint`.

## Findings

### 1. RegLoadAppKey (tested)

```
RegLoadAppKey(new file) rc=0 fileExists=True
RegistryKey.FromHandle works, root name=''
RegCreateKeyEx(REG_OPTION_CREATE_LINK) rc=0
RegCreateKeyEx(REG_OPTION_VOLATILE) rc=0
second RegLoadAppKey same file while open (same process) rc=0
files after close: target.hiv, target.hiv.LOG1, target.hiv.LOG2 hiveSize=8192
reload(REG_PROCESS_APPKEY, KEY_READ) rc=0 WallPaper=C:\Users\x\Pictures\a.jpg Num=42 Multi=a|b
write on KEY_READ handle: allowed
delete hive while loaded: IOException
RegLoadKey(HKU, PCPorterSpike) non-elevated rc=1314
```

- Works without admin. A missing file is created as an empty hive (documented). Values (REG_SZ, DWORD, MULTI_SZ) survive
  close and reload; closing the last handle unloads the hive (documented). The hive leaves `.LOG1`/`.LOG2` files beside
  it: the test root must delete all three.
- `RegistryKey.FromHandle(SafeRegistryHandle)` wraps the root, so production code can use the normal
  `Microsoft.Win32.RegistryKey` API; `root.Name` is empty.
- Limits (Microsoft Learn): the hive is under a hidden root, **not** under HKU or HKLM, and cannot be reached by an
  absolute path - only relative to the returned handle. All keys must share one security descriptor and
  `RegSetKeySecurity` is not allowed. `REG_PROCESS_APPKEY` blocks other loads while loaded. Windows 8+: many app hives
  per process.
- Observed, not documented: link keys (`REG_OPTION_CREATE_LINK`) and volatile keys **can** be created in an app hive.
  So "no symlinks" is not enforced by the hive; PCPorter's own code must never create links (test on the writer).
- Observed: a root handle opened with `KEY_READ` still allowed `CreateSubKey` (relative creates are checked against the
  key's security descriptor, not the handle's access). A read-only handle is **not** a write guard; `--plan-only`
  safety stays with `FakeTargetSystem` asserting zero writes (hard rule 9).
- `RegLoadKey` into HKU needs SeRestore/SeBackup privilege: 1314 without admin, as expected.

Design consequence: `ITargetSystem` registry calls take a root (`IRegistryRoot`: "user", "classes", "machine
allowlist") plus a relative path, never an absolute `HKEY_USERS\...` string. Real target: roots are
`RegOpenKeyEx(HKEY_USERS, "<SID>")` and `"<SID>_Classes"`. Redirected test target: two app hives
(`user.hiv`, `classes.hiv`) in the temp root. The test root is the same code path.

### 2. Writing HKEY_USERS\<SID> from an elevated process (read-only check + docs)

- ACL of this user's `HKU\<SID>` and `HKU\<SID>_Classes` (default profile hive): SYSTEM Full, **BUILTIN\Administrators
  Full**, the user Full, RESTRICTED / ALL APPLICATION PACKAGES Read. So an elevated admin token can write both, also
  when the elevated account differs from the signed-in user.
- `HKU\<SID>\Software\Classes` is a link to the `<SID>_Classes` hive (known Windows behaviour; here the key only
  opened, the link itself was not inspected). Writing per-user class keys to `<SID>_Classes` directly is the clear form.
- The signed-in user's hive is loaded while they are signed in. PCPorter only targets the signed-in SID (plan 8),
  so no `RegLoadKey` of other profiles is needed (matches 7.4 "no loading of another user's hive").
- When elevated and signed-in SIDs are equal, `HKCU` of the elevated process is the same hive, but code must still use
  the SID path (one code path, works when they differ).
- Writes do not notify running programs. Settings that need a broadcast (`WM_SETTINGCHANGE`,
  `SystemParametersInfo(SPIF_SENDCHANGE)`) are ActsAsCaller and already routed by 7.4.
- Some keys are protected beyond the ACL (default-app `UserChoice`, guarded by the UCPD driver): already on the
  checklist (7.5).

### 3. File owner to another SID (tested non-elevated + docs)

```
SetOwner S-1-5-18: InvalidOperationException 0x80131509 The security identifier is not allowed to be the owner of this object.
SetOwner S-1-5-32-544: InvalidOperationException 0x80131509 ...
ImpersonateSelf=True
AdjustTokenPrivileges(thread token, SeRestore) ok=True lastError=1300
RevertToSelf=True
```

- Without SeRestorePrivilege Windows refuses an owner that is not the caller (or a group in the token marked
  SE_GROUP_OWNER) with **ERROR_INVALID_OWNER (1307)**. .NET surfaces it as `InvalidOperationException` with the text
  above, not a `Win32Exception`: the copier must map that exception to "owner not set" explicitly.
- An elevated admin can set the owner to Administrators without the privilege, but not to the paired user: the plan's
  SeRestorePrivilege step is needed.
- Per-thread enabling works: `ImpersonateSelf(SecurityImpersonation)` -> `OpenThreadToken(TOKEN_ADJUST_PRIVILEGES |
  TOKEN_QUERY, openAsSelf: true)` -> `AdjustTokenPrivileges` -> work -> `RevertToSelf`. Note `AdjustTokenPrivileges`
  returns **true** with last error **1300 (ERROR_NOT_ALL_ASSIGNED)** when the privilege is not in the token; the code
  must check the last error, not just the return value. Non-elevated tokens do not hold SeRestorePrivilege at all; the
  elevated admin token holds it disabled.
- Impersonation is per OS thread. The copy writers that need it must be **dedicated threads** (not `Task.Run`/async
  continuations, which can hop threads and leave the privilege on a pool thread). Each writer enables at start and
  reverts in `finally`.
- Side effect to respect: with SeRestorePrivilege enabled, `CreateFile` with `FILE_FLAG_BACKUP_SEMANTICS` ignores the
  DACL. The writers must only open paths under the planned destination roots (path check before open), and set the
  owner with `SetSecurityInfo(OWNER_SECURITY_INFORMATION)` on the handle they just created.

### 4. Restore point frequency (docs + read-only check)

- Key: `HKLM\Software\Microsoft\Windows NT\CurrentVersion\SystemRestore`, DWORD
  `SystemRestorePointCreationFrequency`, unit **minutes**. The value does not exist by default (confirmed: absent on
  this PC). Absent = 24 hours (1440 minutes). 0 = never skip. N = skip if any restore point was made in the last N
  minutes (Learn: `SRSetRestorePoint`, `SystemRestore.CreateRestorePoint`, "Calling SRSetRestorePoint").
- When creation is skipped, `CreateRestorePoint` still returns **S_OK** and `SRSetRestorePoint` returns TRUE with the
  **previous** point's sequence number. A success code proves nothing.
- Confirm a new point: before the call, read the highest `SequenceNumber` from WMI `root\default:SystemRestore`
  (`Get-ComputerRestorePoint`); after, require a point with a higher sequence number, PCPorter's description and
  CreationTime after the call. WMI read needs admin ("Access denied" here, as expected).
- Undo of the frequency value: journal "value absent" and delete it afterwards (do not write 1440 back).
- Learn also documents a newer Windows 11 "Point-in-time restore" feature with its own scheduled restore points kept
  72 hours; it is separate from System Protection and not used by PCPorter.

## Decisions for the plan

1. Test target: `RealTargetSystem` with two app hives via `RegLoadAppKey` (no admin) - keep. Add `IRegistryRoot`
   (relative paths only) and a test that the writer never uses `REG_OPTION_CREATE_LINK`.
2. Real target: `RegOpenKeyEx(HKEY_USERS, SID)` and `SID_Classes` handles; no `RegLoadKey`, no HKCU shortcuts.
3. Copy writers: dedicated threads with per-thread SeRestorePrivilege; check `GetLastError() == 0` after
   `AdjustTokenPrivileges`; map 1307 / `InvalidOperationException` to a clear failed-owner row; path guard before open.
4. Restore point: set frequency 0 (journalled as "was absent"), create, confirm by sequence number, delete the value.

## Corrections to the plan

- Section 8 "Restore point": "and the new point is confirmed in the list" -> "and the new point is confirmed by a
  higher `SequenceNumber` in `root\default:SystemRestore` created after the call (the API returns success even when it
  skips); the frequency value is absent by default and is deleted again afterwards, not reset to 1440".
- Section 8 "File ownership": add "per writer thread (dedicated threads, ImpersonateSelf + AdjustTokenPrivileges,
  checked with GetLastError); 1307 arrives in .NET as InvalidOperationException".
- Section 13 "Redirected real target": "a private registry hive (`RegLoadAppKey`)" -> "two private hives (user and
  classes) via `RegLoadAppKey`, addressed only relative to their root handles".

## To confirm later (smoke VM, elevated)

- [ ] Elevated: write and delete a test value under `HKU\<signed-in SID>` and `<SID>_Classes` when the elevated account
      differs from the signed-in one (over-the-shoulder admin).
- [ ] Elevated: per-thread SeRestorePrivilege, `SetSecurityInfo` owner = paired user SID on a new file -> success;
      without enabling -> 1307.
- [ ] Elevated: frequency 0 -> two restore points within a minute both appear with new sequence numbers; value
      deleted afterwards.
