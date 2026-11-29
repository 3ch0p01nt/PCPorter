# Moving to the new PC: the owner's checklist

The real move, step by step, on the old PC and the new PC (task 7.4). It is also the test of everything the automated
levels cannot do on the dev PC: every restore here is real. Do a dry run on a clean VM first if you can (sections
2 and 5 to 11 work the same there), then the real move.

What you need: the PCPorter zip of this release, a USB backup drive (exFAT or NTFS, FAT32 is refused) with more free
space than the old PC's files, and an hour on the old PC plus a few hours of copying.

Tick each box as you go. Write down anything odd (screenshot, what you clicked, the time) and the restore run id
PCPorter shows; leave out passwords and keys. [smoke-list.md](smoke-list.md) says which spike or task each step
confirms.

## 1. Before you start
- [ ] On the new PC: Settings > System > About. Write down the Windows edition and version/build (for the Start pins,
      spike 0.9).
- [ ] On the old PC: let OneDrive finish syncing (green ticks). Files that are only in OneDrive are not copied: they
      come back when you sign in to OneDrive on the new PC.
- [ ] On the old PC: write down what you would miss if it was gone tomorrow (a few folders, two or three apps, a game
      save, the Wi-Fi). You check exactly these on the new PC in section 11.
- [ ] Unblock the zip (right-click > Properties > Unblock), extract it to the backup drive, for example
      `E:\PCPorter`. Keep the 7 program files together.

## 2. Smart App Control on the new PC (spike 0.7, still open)
Smart App Control (SAC) blocks unsigned programs like PCPorter with no "Run anyway". Check it before you need it.
- [ ] Windows Security > App & browser control > Smart App Control settings. Write down: On, Evaluation or Off, and
      whether the switch can be changed (greyed out or not).
- [ ] Start `PCPorter.exe` from the backup drive (Run as administrator).
      - It starts: SAC is off or in evaluation. Go on with section 3.
      - "Smart App Control blocked an app": if the switch can be turned back on in your build, turn SAC off, do the
        restore, then turn it back on and write down whether that worked. If the switch would be gone for good, do
        NOT turn it off: use the manual path instead (`HOW-TO-RESTORE.txt` in the backup folder; it starts with SAC).
- [ ] Manual path test (a VM with SAC on, once, after section 3 made a backup): follow `HOW-TO-RESTORE.txt` for one
      user's files into a test account, and start `restore-manual.ps1` the way the HOW-TO says. Write down whether
      Windows ran it (in Constrained Language Mode; the script prints its mode) or blocked it.

## 3. Back up the old PC (old PC still starts)
- [ ] Plug the PC into power. Close the apps you use (mail, browsers, games, Office).
- [ ] Start PCPorter as administrator > Move to my new PC > Back up this PC.
- [ ] Pick the backup drive. Read the pre-flight messages (battery, disk health, OneDrive folders, the exFAT note that
      anyone with the drive can read it). None should be a surprise.
- [ ] Read "What to back up" and "Left out, and why": your folders are there; caches, OneDrive-only files and the
      quarantined programs (installers, scripts, macro files) are listed with the reason. Untick nothing you need.
- [ ] Browsers: follow the guided password export if PCPorter offers it; the CSV it picks up is moved into the backup's
      secrets folder and deleted from Downloads (check Downloads and the Recycle Bin afterwards: it is gone from both).
- [ ] Leave "Check every copied file against the old PC's file afterwards" ticked. Start. Watch MB/s and the time left
      for a minute: does the estimate settle? Write down the estimate at 5 minutes and the real time at the end
      (task 7.3: within 20%).
- [ ] Optional (spike 0.10, task 1.9d): pull the USB drive out once mid-copy, plug it back in, press Continue. The run
      goes on; on exFAT it first re-checks the last files it copied.
- [ ] At the end: "Open Backup.html". Read it: users, sizes, what was skipped and why, verify result "every copy
      checked out". A big file (video, VM disk, over 4 GB) is listed as copied.
- [ ] Close PCPorter, start it again: the Move page does not offer a half-done backup (it finished).

### Old PC does not start
- [ ] Take its drive out (or use a USB adapter), connect it to another PC, unlock BitLocker in File Explorer with the
      recovery key (aka.ms/myrecoverykey). Then Move to my new PC > Back up a drive from another PC. Wi-Fi keys,
      certificates and browser passwords cannot be read from a dead PC (they are tied to it): the checklist says so.

## 4. Before you leave the old PC
- [ ] Deactivate licences that count PCs (Adobe, Office if it is a one-PC licence, a password manager's device list,
      iTunes/Apple authorisation, games with activation limits). CHECKLIST.html in the backup folder lists the ones
      PCPorter found; tick them there.
- [ ] Save the BitLocker recovery key of the old PC (aka.ms/myrecoverykey) if you have not yet.
- [ ] Keep the old PC as it is (do not wipe it) until section 14.

## 5. New PC: plan-only first
- [ ] Finish Windows setup with your own account (the same Microsoft account as before if you used one). Run Windows
      Update once.
- [ ] Plug in the backup drive. In an administrator Terminal, `cd E:\PCPorter` and run
      `.\PCPorter.exe restore --from E:\PCPorter\<backup folder> --plan-only | Out-String`. It prints the review as JSON
      and the line "Nothing was written". Check that nothing changed: no new folder under `C:\ProgramData\PCPorter\restore`.
- [ ] Start PCPorter > Move to my new PC > Restore onto this PC > pick the backup. The Defender scan runs (or, if
      another antivirus is in charge, scan the backup with it and tick "I scanned the backup with my own antivirus").
- [ ] Pairing: the old user is paired with your new account. If Documents/Desktop on the new PC are in OneDrive, the
      warning about cloud space appears. Other users of the old PC go to "Finish my move" (section 10).
- [ ] The review tree: walk through it. Apps with a reliable winget match are ticked, "probably" matches and apps not
      used for a year are unticked. Untick anything you do not want back.

## 6. Apps
- [ ] Start the restore from the review. The apps step installs through winget; write down any app that failed and
      the reason PCPorter gives (an exit code like 0x8A150056 goes to Finish my move / the checklist).
- [ ] Afterwards: three of your important apps start and have their settings (the per-app data step closed the app
      and put its data over the fresh install).
- [ ] Store apps and apps without winget are in CHECKLIST.html with links.
- [ ] Brand-new PC only: if PCPorter says App Installer (winget) is missing, open the Microsoft Store once, let it
      update, then press Retry failed.

## 7. Files and settings (the main run)
- [ ] The restore point: PCPorter says it made one (System Protection may ask to be turned on: say yes or skip).
- [ ] Files: your folders are back with their old dates; a downloaded PDF still says "This file came from another
      computer" in Properties (Mark of the Web); Properties > Security of a restored file shows you as the owner.
- [ ] Settings: wallpaper, theme and accent, Explorer options, mouse and keyboard, region and keyboards, accessibility,
      environment variables and fonts, power plan and sound scheme, startup apps. Each one looks like the old PC.
- [ ] Wi-Fi: the new PC joins your home network without typing the key. Printers, mapped drives and VPN are there or
      listed in the checklist.
- [ ] Open Migration.html: every step passed, skipped (with a reason) or failed (with what to do). Retry failed once.
- [ ] Undo test (VM only, or with one small item on the new PC): Undo this restore, then check the wallpaper and a
      restored file are as before the restore; then restore again.

## 8. Sign out and in
- [ ] PCPorter asks you to sign out for the last group (Start and taskbar pins, desktop icon positions). Sign out and
      in. PCPorter opens on its own without a UAC prompt (the sign-in task), finishes, and removes the task.
- [ ] Start and taskbar pins look like the old PC (or the checklist says why not on this Windows build). Desktop icons
      sit where they were (compare with the desktop photo in the backup).
- [ ] Default apps: the checklist's links open Settings > Apps > Default apps; set browser, mail and PDF by hand.
- [ ] Restart the PC once. PCPorter offers nothing half-done afterwards, or continues where it stopped.

## 9. Browsers and passwords
- [ ] Bookmarks are in each browser (imported from the backup's bookmarks file).
- [ ] Passwords: the guided import opens the browser's own import page with a temporary CSV; after the step the CSV is
      gone (check the Desktop and Downloads). Or use your password manager instead.
- [ ] Extensions: the store links in the checklist; add the ones you use.
- [ ] Sign in again to the sites you need; passkeys and authenticator apps are re-enrolled (they never move).

## 10. Finish my move (other users, new accounts)
- [ ] Sign in as each other user of the PC (or create their accounts first). PCPorter shows "Finish my move" for them;
      their files and settings come back for that user only.

## 11. Did we miss anything?
- [ ] Move to my new PC > Did we miss anything?. Green: apps, Wi-Fi, fonts, printers and files per folder match the
      backup. Red: press Fix (re-runs that item) or Open setting.
- [ ] Go through your own list from section 1: every folder, app, game save and network is there.

## 12. Delete the secrets
- [ ] When everything works: Delete the secrets. The backup's secrets folder (Wi-Fi keys, certificates, SSH keys,
      password exports) and the marked undo copies are deleted. Check `<backup>\secrets` is gone. Keep the rest of the
      backup until section 14.

## 13. Accounts, licences, security (CHECKLIST.html)
- [ ] Activate the licences you deactivated in section 4. Windows is activated (Settings > System > Activation).
- [ ] BitLocker is on for the new PC and its key is saved to your Microsoft account.
- [ ] Two-factor apps, passkeys and backup codes work on the new PC.

## 14. Before you wipe the old PC
- [ ] Open BEFORE-YOU-WIPE.html (in the restore's report folder, or from the results page). Every line is ticked:
      backup verified, restore checked (section 11), passkeys re-enrolled, seats released, BitLocker key saved,
      browser passwords imported.
- [ ] Only then: on the old PC, Settings > System > Recovery > Reset this PC > Remove everything, with "Clean the
      drive" (an SSD is wiped well by this; for an HDD it takes hours).
- [ ] Keep the backup drive for a few weeks; then format it if you do not want the copy.

## Results
| Section | OK? | Notes (no passwords, keys or personal file names) |
|---|---|---|
| 1-2 | | Windows edition/build; SAC state |
| 3 | | estimate at 5 min vs real time; Backup.html verify |
| 5-7 | | restore run id; failed steps |
| 8-11 | | |
| 12-14 | | |
