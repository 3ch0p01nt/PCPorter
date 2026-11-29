<#
.SYNOPSIS
  Restores a PCPorter backup by hand, for when PCPorter itself cannot run on the new PC (for example when Smart App
  Control blocks it). Read HOW-TO-RESTORE.txt in the backup folder first.

.DESCRIPTION
  Uses only plain commands, robocopy, winget and netsh, so it also works where Windows allows scripts only in
  Constrained Language Mode. It never deletes anything: files are copied with robocopy /E /COPY:DAT (never /MIR).

  -User and -To   copy one old user's files (files\users\<name> in the backup) into a folder on this PC.
  -Apps           install the apps of the backup again with winget (apps\winget-import.json).
  -Wifi           add the Wi-Fi networks of the backup (secrets\wifi\*.xml) with netsh.
  -ShowOnly       print the commands instead of running them.

  Run it as administrator when the backup drive is NTFS: the copies' permissions name the old PC's accounts, and
  robocopy /B (used only as administrator) reads them anyway. On an exFAT drive (most USB drives) no administrator
  is needed.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File restore-manual.ps1 -User bob -To C:\Users\you
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File restore-manual.ps1 -Apps -Wifi -ShowOnly
#>
param(
    [string] $Backup = $PSScriptRoot,
    [string] $User = '',
    [string] $To = '',
    [switch] $Apps,
    [switch] $Wifi,
    [switch] $ShowOnly
)
$ErrorActionPreference = 'Stop'
Write-Output ('PCPorter manual restore. Language mode: ' + $ExecutionContext.SessionState.LanguageMode)

if (-not (Test-Path -LiteralPath (Join-Path $Backup 'backup.db'))) {
    Write-Output "There is no PCPorter backup in $Backup (backup.db is missing). Run this script from the backup folder, or give -Backup."
    exit 2
}
$usersFolder = Join-Path $Backup 'files\users'
$whoami = Join-Path $env:SystemRoot 'System32\whoami.exe'
$elevated = [bool]((& $whoami /groups) -match 'S-1-16-12288')
if ($elevated) { Write-Output 'Running as administrator: robocopy reads the backup with /B.' }

function Show-OldUsers {
    $names = @(Get-ChildItem -LiteralPath $usersFolder -Directory -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    if ($names.Count -eq 0) { Write-Output 'This backup holds no user folders.' }
    else { Write-Output ('Old users in this backup: ' + ($names -join ', ')) }
}

$did = $false
if ($User -ne '' -or $To -ne '') {
    $did = $true
    if ($User -eq '' -or $To -eq '') {
        Write-Output 'Give both -User (the old user) and -To (their folder on this PC), for example: -User bob -To C:\Users\you'
        Show-OldUsers
        exit 2
    }
    $from = Join-Path $usersFolder $User
    if (-not (Test-Path -LiteralPath $from -PathType Container)) {
        Write-Output "There is no user '$User' in this backup."
        Show-OldUsers
        exit 2
    }
    $copy = @($from, $To, '/E', '/COPY:DAT', '/DCOPY:T', '/XJ', '/R:1', '/W:1', '/NP')
    if ($elevated) { $copy += '/B' }
    else { Write-Output 'Not running as administrator: robocopy /B is not used. If files are refused (an NTFS backup drive), run this again as administrator.' }
    if ($ShowOnly) { Write-Output ('robocopy "' + ($copy -join '" "') + '"') }
    else {
        & robocopy @copy
        $code = $LASTEXITCODE
        if ($code -ge 8) { Write-Output "robocopy could not copy everything (exit code $code). See its messages above."; exit 1 }
        Write-Output "The files of $User are copied to $To (robocopy exit code $code)."
    }
}

if ($Apps) {
    $did = $true
    $import = Join-Path $Backup 'apps\winget-import.json'
    if (-not (Test-Path -LiteralPath $import)) { Write-Output 'This backup has no winget import file (apps\winget-import.json).' }
    else {
        $install = @('import', '-i', $import, '--ignore-versions', '--ignore-unavailable', '--accept-package-agreements', '--accept-source-agreements')
        if ($ShowOnly) { Write-Output ('winget "' + ($install -join '" "') + '"') }
        else { & winget @install; Write-Output "winget finished (exit code $LASTEXITCODE). Apps it could not find are listed above: install those from their makers." }
    }
}

if ($Wifi) {
    $did = $true
    $scope = 'user=current'
    if ($elevated) { $scope = 'user=all' }
    $profiles = @(Get-ChildItem -LiteralPath (Join-Path $Backup 'secrets\wifi') -Filter '*.xml' -File -ErrorAction SilentlyContinue)
    if ($profiles.Count -eq 0) { Write-Output 'This backup has no Wi-Fi profiles (secrets\wifi), or the secrets folder was deleted.' }
    foreach ($p in $profiles) {
        $add = @('wlan', 'add', 'profile', ('filename=' + $p.FullName), $scope)
        if ($ShowOnly) { Write-Output ('netsh "' + ($add -join '" "') + '"') }
        else { & netsh @add }
    }
}

if (-not $did) {
    Write-Output 'Nothing to do yet. Examples:'
    Write-Output '  restore-manual.ps1 -User bob -To C:\Users\you    (copy bob''s files into your folder)'
    Write-Output '  restore-manual.ps1 -Apps                          (install the apps again with winget)'
    Write-Output '  restore-manual.ps1 -Wifi                          (add the Wi-Fi networks)'
    Write-Output '  Add -ShowOnly to see the commands first.'
    Show-OldUsers
}
exit 0
