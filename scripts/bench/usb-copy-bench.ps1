<#
.SYNOPSIS
  Measures how fast files can be written to a backup drive, the way PCPorter writes them today and the faster ways
  under consideration, so the copy engine can be tuned with real numbers from a real USB drive.

.DESCRIPTION
  Writes only into a new folder "PCPorter-bench-<time>" on the drive you name, and deletes it at the end (also after
  Ctrl+C). Reads nothing of yours, except with -ScanProfile, which counts your profile's files by size (no names).
  Nothing is uploaded: the results are printed and saved as usb-bench-<time>.json in the current folder; paste that
  file's content (or the printed table) back to Claude.

  Tests, each on the same set of small files (random sizes 1-64 KB) unless noted:
    1 today       PCPorter 0.2.0: .partial file, forced write (flush) per file, rename, 3 time sets and attributes by path.
    2 no-flush    Same, without the per-file forced write (shows what the flush costs).
    3 one-handle  Final name directly, times set on the open file, one open and close per file.
    4 batch       As 3, plus one forced write of the whole drive every 250 files (needs administrator).
    5 parallel    As 4 with 2, 4 and 8 writer threads.
    6 pack        All the small files written into one big file, one forced write at the end.
    7 large       One big file (default 512 MB) in 4 MB writes, then a forced write: the drive's raw speed.

  Run it in PowerShell 7 ("pwsh"), as administrator for tests 4 and 5 (they are skipped otherwise). It takes about
  5-15 minutes on a USB hard drive with the defaults; use -Files 500 for a quicker run.

.EXAMPLE
  pwsh -File .\usb-copy-bench.ps1 -Drive E
.EXAMPLE
  pwsh -File .\usb-copy-bench.ps1 -Drive E -Files 500 -LargeMB 256 -ScanProfile
#>
#Requires -Version 7
param(
    # The backup drive's letter, e.g. E. (Or -Target with a folder, for a test on any folder.)
    [string] $Drive,
    [string] $Target,
    [ValidateRange(100, 100000)] [int] $Files = 1000,
    [ValidateRange(0, 16384)] [int] $LargeMB = 512,
    [switch] $ScanProfile
)
$ErrorActionPreference = 'Stop'

if (-not $Target) {
    if (-not $Drive) { throw 'Name the backup drive: -Drive E (the drive letter of the USB drive to test).' }
    $letter = $Drive.TrimEnd(':', '\').ToUpperInvariant()
    if ($letter.Length -ne 1) { throw "-Drive takes a drive letter such as E (got '$Drive')." }
    $Target = "${letter}:\"
}
$Target = [IO.Path]::GetFullPath($Target)
if (-not (Test-Path -LiteralPath $Target)) { throw "$Target does not exist." }
$root = [IO.Path]::GetPathRoot($Target)
$letter = $root.Substring(0, 1)
if ($root.TrimEnd('\') -eq $env:SystemDrive) { Write-Host "Note: $root is the Windows drive, not a USB drive. The numbers will not describe a backup drive." -ForegroundColor Yellow }

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class BenchVolume {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FlushFileBuffers(SafeFileHandle h);
    // Forces every file written on the volume (data and metadata) and the device's cache onto the drive. Needs admin.
    public static void Flush(char letter) {
        using (var h = CreateFileW(@"\\.\" + letter + ":", 0x40000000 /*GENERIC_WRITE*/, 3 /*read|write share*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero)) {
            if (h.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (!FlushFileBuffers(h)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
'@

# ---- Facts about the drive (read-only) ----
$facts = [ordered]@{ target = $Target; admin = $admin; files = $Files; started = (Get-Date).ToString('s') }
try {
    $vol = Get-Volume -DriveLetter $letter
    $facts.fileSystem = $vol.FileSystem; $facts.sizeGB = [math]::Round($vol.Size / 1GB, 1); $facts.freeGB = [math]::Round($vol.SizeRemaining / 1GB, 1)
    $disk = Get-Partition -DriveLetter $letter | Get-Disk
    $facts.busType = "$($disk.BusType)"; $facts.model = $disk.FriendlyName
    $pd = Get-PhysicalDisk | Where-Object DeviceId -eq "$($disk.Number)" | Select-Object -First 1
    if ($pd) { $facts.mediaType = "$($pd.MediaType)"; try { $adv = $pd | Get-StorageAdvancedProperty -WarningAction SilentlyContinue; $facts.deviceCacheEnabled = $adv.IsDeviceCacheEnabled } catch { } }
} catch { $facts.factsError = $_.Exception.Message }
try { $facts.clusterBytes = (Get-CimInstance Win32_Volume -Filter "DriveLetter='${letter}:'").BlockSize } catch { }
try { $facts.uaspControllerPresent = [bool](Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.Service -eq 'UASPStor' }) } catch { }
try { $mp = Get-MpComputerStatus; $facts.defenderRealTime = $mp.RealTimeProtectionEnabled } catch { $facts.defenderRealTime = 'unknown' }
$facts.windows = [Environment]::OSVersion.VersionString

Write-Host "Drive $root : $($facts.model) ($($facts.busType), $($facts.mediaType)), $($facts.fileSystem), cluster $($facts.clusterBytes) bytes, $($facts.freeGB) GB free" -ForegroundColor Cyan
if (-not $admin) { Write-Host 'Not administrator: tests 4 and 5 (one forced write per batch) are skipped. Run PowerShell 7 as administrator for them.' -ForegroundColor Yellow }

# ---- The same small files for every test ----
$rng = [Random]::new(7)
$sizes = 1..$Files | ForEach-Object { $rng.Next(1KB, 64KB + 1) }
$data = [byte[]]::new(64KB); $rng.NextBytes($data)
$totalBytes = ($sizes | Measure-Object -Sum).Sum
$needMB = [math]::Ceiling(($totalBytes * 2 + $LargeMB * 1MB) / 1MB) + 64
if ($facts.freeGB -and $facts.freeGB * 1024 -lt $needMB) { throw "Needs about $needMB MB free on $root; it has $($facts.freeGB) GB." }

$work = Join-Path $Target ('PCPorter-bench-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $work | Out-Null
$results = [System.Collections.Generic.List[object]]::new()
$when = [DateTime]::new(2020, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)

function Add-Result([string] $Name, [Diagnostics.Stopwatch] $Watch, [long] $Bytes, [int] $Count, [string] $Note = '') {
    $s = $Watch.Elapsed.TotalSeconds
    $r = [pscustomobject]@{ test = $Name; seconds = [math]::Round($s, 2); filesPerSecond = if ($Count) { [math]::Round($Count / $s, 1) } else { $null }; MBps = [math]::Round($Bytes / 1MB / $s, 1); note = $Note }
    $results.Add($r)
    Write-Host ("{0,-22} {1,8} files/s {2,8} MB/s  {3,7} s  {4}" -f $Name, $r.filesPerSecond, $r.MBps, $r.seconds, $Note)
}
function New-TestFolder([string] $Name) { $d = Join-Path $work $Name; New-Item -ItemType Directory -Path $d | Out-Null; foreach ($i in 0..19) { New-Item -ItemType Directory -Path (Join-Path $d "d$i") | Out-Null }; $d }
function Remove-TestFolder([string] $Path) { Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue }

try {
    # 1 today: partial, flush per file, rename, times and attributes by path (about six opens per file)
    $d = New-TestFolder 'today'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $Files; $i++) {
        $final = Join-Path $d "d$($i % 20)\f$i.bin"; $partial = "$final.partial"
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($final)) | Out-Null
        $fs = [IO.FileStream]::new($partial, 'Create', 'Write', 'None', 1)
        $fs.Write($data, 0, $sizes[$i]); $fs.Flush($true); $fs.Dispose()
        if ([IO.File]::Exists($final)) { [IO.File]::GetAttributes($final) | Out-Null }
        [IO.File]::Move($partial, $final, $true)
        [IO.File]::SetCreationTimeUtc($final, $when); [IO.File]::SetLastWriteTimeUtc($final, $when); [IO.File]::SetLastAccessTimeUtc($final, $when)
        [IO.File]::SetAttributes($final, [IO.FileAttributes]::Normal)
    }
    $sw.Stop(); Add-Result '1 today' $sw $totalBytes $Files 'flush + rename + times per file'
    Remove-TestFolder $d

    # 2 no-flush: the same without the per-file forced write
    $d = New-TestFolder 'noflush'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $Files; $i++) {
        $final = Join-Path $d "d$($i % 20)\f$i.bin"; $partial = "$final.partial"
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($final)) | Out-Null
        $fs = [IO.FileStream]::new($partial, 'Create', 'Write', 'None', 1)
        $fs.Write($data, 0, $sizes[$i]); $fs.Dispose()
        if ([IO.File]::Exists($final)) { [IO.File]::GetAttributes($final) | Out-Null }
        [IO.File]::Move($partial, $final, $true)
        [IO.File]::SetCreationTimeUtc($final, $when); [IO.File]::SetLastWriteTimeUtc($final, $when); [IO.File]::SetLastAccessTimeUtc($final, $when)
        [IO.File]::SetAttributes($final, [IO.FileAttributes]::Normal)
    }
    $sw.Stop(); Add-Result '2 no-flush' $sw $totalBytes $Files 'not crash-safe: comparison only'
    Remove-TestFolder $d

    # 3 one-handle: final name, times on the open handle, one open and close per file
    $d = New-TestFolder 'onehandle'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $Files; $i++) {
        $fs = [IO.FileStream]::new((Join-Path $d "d$($i % 20)\f$i.bin"), 'Create', 'Write', 'None', 1)
        $fs.Write($data, 0, $sizes[$i])
        [IO.File]::SetCreationTimeUtc($fs.SafeFileHandle, $when); [IO.File]::SetLastWriteTimeUtc($fs.SafeFileHandle, $when); [IO.File]::SetLastAccessTimeUtc($fs.SafeFileHandle, $when)
        $fs.Dispose()
    }
    $sw.Stop(); Add-Result '3 one-handle' $sw $totalBytes $Files 'no forced write at all: comparison only'
    Remove-TestFolder $d

    # 4 batch: as 3, one forced write of the whole drive every 250 files (admin)
    if ($admin -and -not $Target.StartsWith('\\')) {
        $d = New-TestFolder 'batch'
        $sw = [Diagnostics.Stopwatch]::StartNew()
        for ($i = 0; $i -lt $Files; $i++) {
            $fs = [IO.FileStream]::new((Join-Path $d "d$($i % 20)\f$i.bin"), 'Create', 'Write', 'None', 1)
            $fs.Write($data, 0, $sizes[$i])
            [IO.File]::SetCreationTimeUtc($fs.SafeFileHandle, $when); [IO.File]::SetLastWriteTimeUtc($fs.SafeFileHandle, $when); [IO.File]::SetLastAccessTimeUtc($fs.SafeFileHandle, $when)
            $fs.Dispose()
            if (($i + 1) % 250 -eq 0) { [BenchVolume]::Flush($letter) }
        }
        [BenchVolume]::Flush($letter)
        $sw.Stop(); Add-Result '4 batch' $sw $totalBytes $Files 'one forced write per 250 files (crash-safe)'
        Remove-TestFolder $d

        # 5 parallel: as 4 with 2, 4 and 8 writers
        foreach ($threads in 2, 4, 8) {
            $d = New-TestFolder "parallel$threads"
            $sw = [Diagnostics.Stopwatch]::StartNew()
            for ($start = 0; $start -lt $Files; $start += 250) {
                $end = [math]::Min($Files, $start + 250) - 1
                $start..$end | ForEach-Object -ThrottleLimit $threads -Parallel {
                    $i = $_
                    $fs = [IO.FileStream]::new((Join-Path $using:d "d$($i % 20)\f$i.bin"), 'Create', 'Write', 'None', 1)
                    $fs.Write($using:data, 0, ($using:sizes)[$i])
                    $t = $using:when
                    [IO.File]::SetCreationTimeUtc($fs.SafeFileHandle, $t); [IO.File]::SetLastWriteTimeUtc($fs.SafeFileHandle, $t); [IO.File]::SetLastAccessTimeUtc($fs.SafeFileHandle, $t)
                    $fs.Dispose()
                }
                [BenchVolume]::Flush($letter)
            }
            $sw.Stop(); Add-Result "5 parallel x$threads" $sw $totalBytes $Files 'as 4, crash-safe'
            Remove-TestFolder $d
        }
    } else {
        $results.Add([pscustomobject]@{ test = '4 batch / 5 parallel'; seconds = $null; filesPerSecond = $null; MBps = $null; note = 'skipped: not administrator' })
    }

    # 6 pack: all the small files into one file, one forced write
    $pack = Join-Path $work 'pack.bin'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $fs = [IO.FileStream]::new($pack, 'Create', 'Write', 'None', 1MB)
    for ($i = 0; $i -lt $Files; $i++) { $fs.Write($data, 0, $sizes[$i]) }
    $fs.Flush($true); $fs.Dispose()
    $sw.Stop(); Add-Result '6 pack' $sw $totalBytes $Files 'same bytes in one file'
    Remove-Item -LiteralPath $pack -Force

    # 7 large: the drive's raw write speed
    if ($LargeMB -gt 0) {
        $big = Join-Path $work 'large.bin'
        $buf = [byte[]]::new(4MB); $rng.NextBytes($buf)
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $fs = [IO.FileStream]::new($big, 'Create', 'Write', 'None', 1)
        $fs.SetLength([long]$LargeMB * 1MB)
        for ($w = 0; $w -lt $LargeMB / 4; $w++) { $fs.Write($buf, 0, $buf.Length) }
        $fs.Flush($true); $fs.Dispose()
        $sw.Stop(); Add-Result '7 large' $sw ([long]$LargeMB * 1MB) 0 "$LargeMB MB in 4 MB writes"
        Remove-Item -LiteralPath $big -Force
    }
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $work) { Write-Host "Could not remove $work; delete it by hand." -ForegroundColor Yellow }
}

# ---- Optional: what your profile holds, by size (counts only, no names) ----
$profileStats = $null
if ($ScanProfile) {
    Write-Host 'Counting the files in your profile by size (names are not recorded)...' -ForegroundColor Cyan
    $buckets = [ordered]@{ 'under 64 KB' = 0; '64 KB - 1 MB' = 0; '1 - 8 MB' = 0; '8 - 100 MB' = 0; 'over 100 MB' = 0 }
    $bytes = [ordered]@{}; foreach ($k in @($buckets.Keys)) { $bytes[$k] = [long]0 }
    $opts = [IO.EnumerationOptions]@{ RecurseSubdirectories = $true; IgnoreInaccessible = $true; AttributesToSkip = [IO.FileAttributes]::ReparsePoint }
    foreach ($f in [IO.DirectoryInfo]::new($env:USERPROFILE).EnumerateFiles('*', $opts)) {
        $len = $f.Length
        $k = if ($len -lt 64KB) { 'under 64 KB' } elseif ($len -lt 1MB) { '64 KB - 1 MB' } elseif ($len -lt 8MB) { '1 - 8 MB' } elseif ($len -lt 100MB) { '8 - 100 MB' } else { 'over 100 MB' }
        $buckets[$k]++; $bytes[$k] += $len
    }
    $profileStats = foreach ($k in $buckets.Keys) { [pscustomobject]@{ size = $k; files = $buckets[$k]; GB = [math]::Round($bytes[$k] / 1GB, 2) } }
    $profileStats | Format-Table -AutoSize | Out-String | Write-Host
}

$out = Join-Path (Get-Location) ('usb-bench-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
[ordered]@{ facts = $facts; results = $results; profile = $profileStats } | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $out -Encoding utf8
Write-Host "Saved: $out  (paste its content back to Claude)" -ForegroundColor Green
