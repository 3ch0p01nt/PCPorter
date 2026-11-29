<#
.SYNOPSIS
  Move to my new PC: the elevated smoke run (plan 2026-11-28 section 13 "Smoke", task 7.1). Run it BY HAND from an
  administrator PowerShell 7 on the dev PC; it refuses to run without administrator rights.

.DESCRIPTION
  Everything happens on throwaway virtual drives under <OutRoot>\move-drives (removed again at the end) and a planted
  test folder on one of them. It never reads the owner's own files and never restores onto this PC: the only restore
  it starts is `restore --plan-only`, which writes nothing.

  Part A (library, dotnet test, tests/PCPorter.Migration.Tests/Smoke/MoveSmokeTests.cs): a live backup with a real VSS
  snapshot of the planted folder (a file held open by another program is read from the snapshot) to NTFS and exFAT;
  FAT32 refused; a full drive pauses and the next run finishes; the exFAT drive is detached mid-copy and attached again,
  and the run resumes after the dirty-bit check and re-verify; verify finds a flipped byte; a top-up copies only the
  changes; a VHD image of a fake old PC is attached read-only, backed up and left unchanged.
  This part runs the test DLLs from the repo elevated (like the other Category=Admin tests): run it only on your own
  dev PC from a tree you trust.

  Part B (the published EXE, copied first to an administrators-only folder): `backup --offline` of a fake old PC to the
  NTFS, exFAT, FAT32 (refused), full and read-only drives; `verify`; a flipped byte makes verify exit 1; a top-up copies
  only that file again; `restore --plan-only` from each backup prints the review and creates no restore run.
  Needs a published dist folder (scripts\regress.ps1 -Level release publishes one, or dotnet publish ... -o <Dist>).

  Results: <OutRoot>\smoke-move-<time>\result.json and log.txt; each check prints PASS, FAIL or SKIP. Exit code 0 = no
  FAIL, 1 = a check failed, 4 = not elevated.

  -DryRun (no administrator rights needed) only builds the tests, checks they are all found and that the dist folder
  is there, and makes no drives.

.EXAMPLE
  # In an administrator PowerShell 7, from the repo folder:
  pwsh -File scripts\regress\smoke-move.ps1
  pwsh -File scripts\regress\smoke-move.ps1 -DryRun     # not elevated: the parts that need no drives
#>
#Requires -Version 7
param(
    [string] $Dist = 'C:\PCPorter-dist\PCPorter',
    [string] $OutRoot = 'C:\PCPorterCases\regress',
    [switch] $SkipExe,
    [switch] $DryRun
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$started = Get-Date
$out = Join-Path $OutRoot ('smoke-move-' + $started.ToString('yyyyMMdd-HHmmss'))
$checks = [System.Collections.Generic.List[object]]::new()

$me = [Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = ([Security.Principal.WindowsPrincipal] $me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $elevated -and -not $DryRun) {
    Write-Host 'FAIL  smoke-move.ps1 must run as administrator: open PowerShell 7 with "Run as administrator" and start it again (or use -DryRun).' -ForegroundColor Red
    exit 4
}
New-Item -ItemType Directory -Force $out | Out-Null

function Add-Check([string] $Name, [bool] $Ok, [string] $Detail = '', [switch] $Skip) {
    $status = if ($Skip) { 'SKIP' } elseif ($Ok) { 'PASS' } else { 'FAIL' }
    $checks.Add([ordered]@{ name = $Name; status = $status; detail = $Detail })
    $line = "{0,-4}  {1}{2}" -f $status, $Name, $(if ($Detail) { " - $Detail" } else { '' })
    $line | Out-File (Join-Path $out 'log.txt') -Append -Encoding utf8
    Write-Host $line -ForegroundColor @{ PASS = 'Gray'; SKIP = 'Yellow'; FAIL = 'Red' }[$status]
}

function Read-Json([string] $Text) { try { $Text | ConvertFrom-Json } catch { $null } }

# ---- Build and find the smoke tests (also the dry run) ----
$testProject = Join-Path $repo 'tests\PCPorter.Migration.Tests'
dotnet build $testProject -c Debug -nologo -v q 2>&1 | Out-File (Join-Path $out 'build.txt')
Add-Check 'Migration tests build' ($LASTEXITCODE -eq 0) 'see build.txt'
$listed = dotnet test $testProject --no-build --list-tests -nologo 2>&1 | Select-String -Pattern 'MoveSmokeTests\.' | ForEach-Object { $_.Line.Trim() }
Add-Check 'The 7 move smoke tests are found' (@($listed).Count -ge 7) "$(@($listed).Count) found"
$exeInDist = Join-Path $Dist 'PCPorter.exe'
if ($SkipExe) { Add-Check 'Published EXE' $true '-SkipExe' -Skip }
else {
    $haveExe = Test-Path -LiteralPath $exeInDist
    # The version names the commit it was built from: compare it with git log, so a stale dist folder is not smoke-tested.
    Add-Check "Published EXE at $exeInDist" $haveExe $(if ($haveExe) { "version $((Get-Item -LiteralPath $exeInDist).VersionInfo.ProductVersion)" } else { 'publish first: scripts\regress.ps1 -Level release, or -SkipExe' })
}

# ---- Virtual drives (elevated only) ----
$VhdDir = Join-Path $OutRoot 'move-drives'
function Remove-TestDrives {
    foreach ($v in @(Get-ChildItem -LiteralPath $VhdDir -Filter *.vhdx -ErrorAction SilentlyContinue)) {
        try { Dismount-DiskImage -ImagePath $v.FullName -ErrorAction SilentlyContinue | Out-Null } catch { }
        Remove-Item -LiteralPath $v.FullName -Force -ErrorAction SilentlyContinue
    }
}
function New-TestDrive([string] $Name, [string] $FileSystem, [int] $SizeMB) {
    <# A formatted volume with a drive letter. Formatted BEFORE it gets a letter, so Explorer never offers to format it. #>
    New-Item -ItemType Directory -Force $VhdDir | Out-Null
    $vhd = Join-Path $VhdDir "$Name.vhdx"
    "create vdisk file=`"$vhd`" maximum=$SizeMB type=expandable" | diskpart.exe | Out-Null
    if (-not (Test-Path $vhd)) { throw "diskpart did not create $vhd" }
    $disk = Mount-DiskImage -ImagePath $vhd -NoDriveLetter -PassThru | Get-Disk
    Initialize-Disk -Number $disk.Number -PartitionStyle MBR
    $part = New-Partition -DiskNumber $disk.Number -UseMaximumSize
    $label = ('PCPM ' + $Name).Substring(0, [Math]::Min(11, 5 + $Name.Length))
    Format-Volume -Partition $part -FileSystem $FileSystem -NewFileSystemLabel $label -Confirm:$false | Out-Null
    $part | Add-PartitionAccessPath -AssignDriveLetter
    $letter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber).DriveLetter
    if (-not $letter -or $letter -eq [char]0) { throw "no drive letter for $Name" }
    [pscustomobject]@{ Name = $Name; FileSystem = $FileSystem; Root = "${letter}:\"; Vhd = $vhd; DiskNumber = $disk.Number }
}
function Copy-Tree([string] $From, [string] $To) {
    # Plain folders and files (the fixture has no links); robocopy keeps the dates.
    robocopy.exe $From $To /E /COPY:DAT /R:0 /W:0 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $From -> $To failed ($LASTEXITCODE)" }
}

if ($DryRun) {
    foreach ($n in 'Virtual drives', 'Part A: library smoke tests (VSS, unplug, full, verify, top-up, image)', 'Part B: EXE backup, verify, top-up, plan-only restore') {
        Add-Check $n $true 'needs administrator rights (dry run)' -Skip
    }
} else {
    $drives = [ordered]@{}
    Remove-TestDrives
    foreach ($d in @(@('Source', 'NTFS', 640), @('NTFS', 'NTFS', 512), @('exFAT', 'exFAT', 256), @('FAT32', 'FAT32', 256), @('Full', 'NTFS', 16), @('ReadOnly', 'exFAT', 64), @('Image', 'NTFS', 128))) {
        try { $drives[$d[0]] = New-TestDrive $d[0] $d[1] $d[2] }
        catch { $drives[$d[0]] = $null; "$($d[0]): $($_.Exception.Message)" | Out-File (Join-Path $out 'drives.err.txt') -Append }
    }
    Add-Check 'Virtual drives made (source, NTFS, exFAT, FAT32, full, read-only, image)' (@($drives.Values | Where-Object { $_ }).Count -eq 7) (($drives.Keys | ForEach-Object { "$_=$(if ($drives[$_]) { $drives[$_].Root } else { 'none' })" }) -join ' ')
    try {
        # The fake old PC (the GUI check's fixture: bob with settings, secrets and app data), on the source and image drives.
        $fixtureOut = Join-Path ([IO.Path]::GetTempPath()) "pcporter-move-smoke-$PID"
        $env:PCPORTER_MOVE_FIXTURE_OUT = $fixtureOut
        try { dotnet test $testProject --no-build --filter 'FullyQualifiedName~Export_move_fixture_for_the_gui_check' -nologo 2>&1 | Out-File (Join-Path $out 'fixture.txt') }
        finally { Remove-Item Env:PCPORTER_MOVE_FIXTURE_OUT }
        $oldPc = Join-Path $fixtureOut 'oldpc'
        $haveFixture = Test-Path (Join-Path $oldPc 'Windows\System32\config\SOFTWARE')
        Add-Check 'Fake old PC exported' $haveFixture 'see fixture.txt'
        $oldOnSource = $null
        if ($haveFixture -and $drives['Source']) { $oldOnSource = Join-Path $drives['Source'].Root 'oldpc'; Copy-Tree $oldPc $oldOnSource }
        if ($haveFixture -and $drives['Image']) {
            Copy-Tree $oldPc $drives['Image'].Root
            Dismount-DiskImage -ImagePath $drives['Image'].Vhd | Out-Null     # the test attaches it again, read-only
        }

        # The read-only drive: write-protected, then off and on again so the volume reports it (a locked SD card).
        if ($drives['ReadOnly']) {
            $n = $drives['ReadOnly'].DiskNumber
            Set-Disk -Number $n -IsReadOnly $true; Set-Disk -Number $n -IsOffline $true; Set-Disk -Number $n -IsOffline $false
            Start-Sleep -Seconds 2
            $p = Get-Partition -DiskNumber $n | Where-Object Type -ne 'Reserved' | Select-Object -First 1
            if (-not $p.DriveLetter -or $p.DriveLetter -eq [char]0) { $p | Add-PartitionAccessPath -AssignDriveLetter; $p = Get-Partition -DiskNumber $n -PartitionNumber $p.PartitionNumber }
            $drives['ReadOnly'].Root = "$($p.DriveLetter):\"
        }

        # ---- Part A: the library smoke tests ----
        $config = [ordered]@{
            source = if ($drives['Source']) { $drives['Source'].Root } else { $null }
            image = if ($drives['Image']) { $drives['Image'].Vhd } else { $null }
            drives = [ordered]@{}
        }
        foreach ($k in 'NTFS', 'exFAT', 'FAT32', 'Full', 'ReadOnly') { if ($drives[$k]) { $config.drives[$k] = @{ root = $drives[$k].Root; vhd = $drives[$k].Vhd } } }
        $configFile = Join-Path $out 'drives.json'
        $config | ConvertTo-Json -Depth 4 | Out-File $configFile -Encoding utf8
        $trx = Join-Path $out 'trx'
        $env:PCPORTER_MOVE_SMOKE = $configFile
        try { dotnet test $testProject --no-build --filter 'FullyQualifiedName~MoveSmokeTests' --logger 'trx;LogFileName=move-smoke.trx' --results-directory $trx -nologo 2>&1 | Out-File (Join-Path $out 'test.txt') }
        finally { Remove-Item Env:PCPORTER_MOVE_SMOKE }
        $trxFile = Get-ChildItem $trx -Filter *.trx -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($trxFile) {
            [xml] $x = Get-Content -LiteralPath $trxFile.FullName -Raw
            foreach ($r in $x.TestRun.Results.UnitTestResult) {
                $name = ($r.testName -split '\.')[-1] -replace '_', ' '
                $why = if ($r.Output.ErrorInfo.Message) { ($r.Output.ErrorInfo.Message -split "`n")[0].Trim() } else { '' }
                switch ($r.outcome) {
                    'Passed' { Add-Check "A: $name" $true }
                    'NotExecuted' { Add-Check "A: $name" $false "not run: $why" }
                    default { Add-Check "A: $name" $false $why }
                }
            }
        } else { Add-Check 'A: library smoke tests ran' $false 'no test results (see test.txt)' }

        # ---- Part B: the published EXE ----
        if ($SkipExe -or -not (Test-Path -LiteralPath $exeInDist)) { Add-Check 'B: EXE checks' $true 'no published EXE' -Skip }
        elseif (-not $oldOnSource) { Add-Check 'B: EXE checks' $false 'no fake old PC on the source drive' }
        else {
            # Never run elevated from the user-writable dist folder: copy to an administrators-only folder first.
            $run = Join-Path $out 'exe'
            New-Item -ItemType Directory $run | Out-Null
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
                $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
            }
            Set-Acl -LiteralPath $run -AclObject $acl
            Get-ChildItem -LiteralPath $Dist -File | Where-Object Extension -in '.exe', '.dll' | Copy-Item -Destination $run
            $exe = Join-Path $run 'PCPorter.exe'
            "exe SHA-256 $((Get-FileHash $exe).Hash)" | Out-File (Join-Path $out 'log.txt') -Append -Encoding utf8

            function Invoke-Pcp([string] $Name, [string[]] $Arguments) {
                $stdout = Join-Path $out "$Name.out.txt"
                & $exe @Arguments 2> (Join-Path $out "$Name.err.txt") | Out-File $stdout -Encoding utf8
                $code = $LASTEXITCODE
                $j = Read-Json (Get-Content $stdout -Raw -ErrorAction SilentlyContinue)
                # A finished command prints {summary, folderWarnings, exitCode}; a refused one {error, exitCode}; the
                # plan-only review is printed as it is. The checks read the summary's fields.
                $names = if ($j) { @($j.PSObject.Properties.Name) } else { @() }
                if ('summary' -in $names -and 'exitCode' -in $names) { $j = $j.summary }
                [pscustomobject]@{ Code = $code; Json = $j }
            }
            $runsRoot = Join-Path $env:ProgramData 'PCPorter\restore'
            function Get-RunCount { @(Get-ChildItem -LiteralPath $runsRoot -Directory -ErrorAction SilentlyContinue).Count }

            foreach ($fs in 'NTFS', 'exFAT') {
                if (-not $drives[$fs]) { Add-Check "B: $fs drive" $false 'not made'; continue }
                $b = Invoke-Pcp "backup-$fs" 'backup', '--offline', $oldOnSource, '--out', $drives[$fs].Root, '--verify', 'full', '--json', '--quiet'
                $folder = $b.Json.backupFolder
                Add-Check "B: backup of the fake old PC to $fs (exit 0, verify clean, Backup.html)" ($b.Code -eq 0 -and $folder -and $b.Json.verify.problems -eq 0 -and (Test-Path -LiteralPath $b.Json.report)) "exit $($b.Code); copied $($b.Json.copied), failed $($b.Json.failed)"
                if (-not $folder) { continue }

                $v = Invoke-Pcp "verify-$fs" 'verify', '--from', $folder, '--mode', 'full', '--json'
                Add-Check "B: verify on $fs (exit 0)" ($v.Code -eq 0) "exit $($v.Code); checked $($v.Json.checked)"

                $victim = Get-ChildItem (Join-Path $folder 'files') -Recurse -File | Where-Object Length -gt 16 | Select-Object -First 1
                $bytes = [IO.File]::ReadAllBytes($victim.FullName); $bytes[8] = $bytes[8] -bxor 0xFF; [IO.File]::WriteAllBytes($victim.FullName, $bytes)
                $v2 = Invoke-Pcp "verify-flipped-$fs" 'verify', '--from', $folder, '--mode', 'full', '--json'
                Add-Check "B: verify finds the flipped byte on $fs (exit 1, one problem)" ($v2.Code -eq 1 -and @($v2.Json.problems).Count -eq 1) "exit $($v2.Code); $(@($v2.Json.problems) -join '; ')"

                # A top-up names the backup folder itself (--out at the drive starts a new backup beside it).
                $t = Invoke-Pcp "topup-$fs" 'backup', '--offline', $oldOnSource, '--out', $folder, '--verify', 'full', '--json', '--quiet'
                Add-Check "B: top-up on $fs copies only the bad copy again (exit 0, 1 file)" ($t.Code -eq 0 -and $t.Json.backupFolder -eq $folder -and $t.Json.copied -eq 1 -and $t.Json.verify.problems -eq 0) "exit $($t.Code); copied $($t.Json.copied)"

                $runsBefore = Get-RunCount
                $p = Invoke-Pcp "plan-only-$fs" 'restore', '--from', $folder, '--plan-only', '--quiet'
                Add-Check "B: restore --plan-only from the $fs backup (exit 0, a review, no restore run made)" ($p.Code -eq 0 -and $p.Json -and (Get-RunCount) -eq $runsBefore) "exit $($p.Code)"
            }
            if ($drives['FAT32']) {
                # What this run wrote: the drive before and after (Part A and Windows may have left things on it already).
                function Get-Listing([string] $Root) { @(Get-ChildItem -LiteralPath $Root -Recurse -Force -ErrorAction SilentlyContinue | Where-Object FullName -notlike '*\System Volume Information*' | ForEach-Object FullName) }
                $before = Get-Listing $drives['FAT32'].Root
                $f = Invoke-Pcp 'backup-FAT32' 'backup', '--offline', $oldOnSource, '--out', $drives['FAT32'].Root, '--json', '--quiet'
                $written = @(Get-Listing $drives['FAT32'].Root | Where-Object { $_ -notin $before })
                Add-Check 'B: a FAT32 drive is refused (exit 3), nothing written' ($f.Code -eq 3 -and $written.Count -eq 0) "exit $($f.Code): $(@($f.Json.refused) -join '; ')$($f.Json.error)$(if ($written) { '; written: ' + ($written -join ', ') })"
            }
            if ($drives['Full']) {
                $root = $drives['Full'].Root
                $free = (Get-Volume -DriveLetter $root[0]).SizeRemaining
                if ($free -gt 300KB) { fsutil.exe file createnew (Join-Path $root 'filler.bin') ($free - 200KB) | Out-Null }
                $u = Invoke-Pcp 'backup-Full' 'backup', '--offline', $oldOnSource, '--out', $root, '--json', '--quiet'
                $msg = "$(@($u.Json.refused) -join '; ')$($u.Json.paused)$($u.Json.error)"
                Add-Check 'B: a full drive: refused or paused with a plain "space" message (exit 3 or 1)' ($u.Code -in 1, 3 -and $msg -match 'space|full' -and $msg -notmatch '   at |Exception') "exit $($u.Code): $msg"
            }
            if ($drives['ReadOnly']) {
                $r = Invoke-Pcp 'backup-ReadOnly' 'backup', '--offline', $oldOnSource, '--out', $drives['ReadOnly'].Root, '--json', '--quiet'
                $msg = "$(@($r.Json.refused) -join '; ')$($r.Json.error)"
                Add-Check 'B: a read-only drive is refused (exit 3, write-protected)' ($r.Code -eq 3 -and $msg -match 'write-protected') "exit $($r.Code): $msg"
            }
        }
    }
    finally {
        Remove-TestDrives
        if ($fixtureOut -and (Test-Path -LiteralPath $fixtureOut)) { Remove-Item -LiteralPath $fixtureOut -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

$failed = @($checks | Where-Object status -eq 'FAIL').Count
$result = [ordered]@{ started = $started.ToString('o'); seconds = [int]((Get-Date) - $started).TotalSeconds; folder = $out; ok = ($failed -eq 0); failed = $failed; dryRun = [bool]$DryRun; checks = $checks }
$result | ConvertTo-Json -Depth 5 | Out-File (Join-Path $out 'result.json') -Encoding utf8
Write-Host ("{0}: {1} checks, {2} failed, {3} s. Results: {4}" -f $(if ($failed -eq 0) { 'ALL PASSED' } else { 'FAILURES' }), $checks.Count, $failed, $result.seconds, $out) -ForegroundColor $(if ($failed -eq 0) { 'Green' } else { 'Red' })
exit ($(if ($failed -eq 0) { 0 } else { 1 }))
