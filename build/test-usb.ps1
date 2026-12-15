# T-U17: the bootable USB job on a real (virtual) disk. Needs administrator rights and the TEST build (build\DiskDuplicator.test.exe).
# Works only on VHD files it creates itself in -Dir (an empty folder). Writes a stick with the real Windows code (UsbJob, through the
# test command "usb-run"), checks it through Windows and through raw reads, and, with -Boot, boots it in QEMU (Docker Desktop).
#   build\test-usb.ps1 -Dir <empty folder> -Release <folder with head.bin, p1.img.gz, usb-manifest.json, usb-manifest.json.sha256> [-Boot] [-Keep] [-Exe <test exe>]
# The test build accepts the bus "VHD" next to "USB" only when DDUP_TEST_USB_ALLOW_VHD=1, which this script sets for the job; the pin
# (tag, manifest hash) and the program version come from DDUP_TEST_USB_PIN_TAG / _PIN_SHA256 / _APPVERSION. Nothing here touches a physical disk:
# every disk number goes through Assert-Ours first.
param([string]$Dir, [string]$Release, [string]$Exe, [switch]$Boot, [switch]$Keep)
$ErrorActionPreference = 'Stop'
$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Write-Host 'Needs administrator rights.'; exit 2 }
if (-not $Exe) { $Exe = Join-Path $PSScriptRoot 'DiskDuplicator.test.exe' }
if (-not $Dir -or -not $Release -or -not (Test-Path -LiteralPath $Dir -PathType Container) -or -not (Test-Path -LiteralPath $Release -PathType Container) -or -not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
    Write-Host 'Usage: test-usb.ps1 -Dir <empty folder> -Release <release folder> [-Boot] [-Keep] [-Exe <DiskDuplicator.test.exe>]'; exit 2
}
$Dir = (Resolve-Path -LiteralPath $Dir).Path.TrimEnd('\')
$Release = (Resolve-Path -LiteralPath $Release).Path.TrimEnd('\')
$Exe = (Resolve-Path -LiteralPath $Exe).Path
if (@(Get-ChildItem -LiteralPath $Dir -Force).Count -gt 0) { Write-Host "The folder $Dir is not empty: use an empty folder (the script deletes its own VHD files there)."; exit 2 }
foreach ($f in 'head.bin', 'p1.img.gz', 'usb-manifest.json', 'usb-manifest.json.sha256') {
    if (-not (Test-Path -LiteralPath (Join-Path $Release $f) -PathType Leaf)) { Write-Host "Missing release file: $Release\$f"; exit 2 }
}
$exeBytes = [IO.File]::ReadAllBytes($Exe)
if (-not [Text.Encoding]::Unicode.GetString($exeBytes).Contains('DDUP_TEST_USB_ALLOW_VHD') -and -not [Text.Encoding]::Unicode.GetString($exeBytes, 1, $exeBytes.Length - 1 - (($exeBytes.Length - 1) % 2)).Contains('DDUP_TEST_USB_ALLOW_VHD')) {
    Write-Host "$Exe is not the test build with the usb hooks (build.ps1 -Test)."; exit 2
}
# No test switch left over from an earlier session may reach this run; no statistics are sent.
Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
$env:DISKDUPLICATOR_NO_STATS = '1'

$log = Join-Path $Dir 'usb-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
function Say($s) { Write-Host $s; Log $s }
$script:fail = 0
$script:created = New-Object System.Collections.ArrayList     # every VHD this script made: the only disks it may ever name
function Check($name, $cond) { if ($cond) { Say "PASS  $name" } else { Say "FAIL  $name"; $script:fail++ } }

$GiB = 1GB
$headBytes = [IO.File]::ReadAllBytes((Join-Path $Release 'head.bin'))
$manifestPath = Join-Path $Release 'usb-manifest.json'
$manifestSha = (Get-FileHash $manifestPath -Algorithm SHA256).Hash.ToLower()
$shaFile = ((Get-Content (Join-Path $Release 'usb-manifest.json.sha256') -Raw).Trim() -split '\s+')[0].ToLower()
if ($manifestSha -ne $shaFile) { Write-Host "usb-manifest.json does not match usb-manifest.json.sha256 in $Release"; exit 2 }
$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$pinTag = $manifest.base
$p1File = @($manifest.files | Where-Object { $_.role -eq 'p1' })[0]
$rawSha = $p1File.rawSha256.ToLower()
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) 'DiskDuplicator'

# ---------------------------------------------------------------------------------------------------------------- safety
# Throws unless disk number $n is, right now, the attached disk of a VHD file this script created (and not a system or boot disk).
function Assert-Ours($n, $size = 0) {
    foreach ($p in $script:created) {
        $di = Get-DiskImage -ImagePath $p -ErrorAction SilentlyContinue
        if ($null -eq $di -or -not $di.Attached) { continue }
        $d = $di | Get-Disk
        if ($d.Number -eq [int]$n -and $d.BusType -eq 'File Backed Virtual' -and -not $d.IsSystem -and -not $d.IsBoot -and ($size -eq 0 -or $d.Size -eq $size)) { return }
    }
    throw "Disk $n is not a VHD created by this script: refusing to go on"
}
function New-Vhd($p, [long]$bytes) {
    if ([IO.Path]::GetDirectoryName($p) -ne $Dir) { throw "VHD outside the test folder: $p" }
    if (Test-Path $p) { throw "VHD exists already: $p" }
    $mb = [int]($bytes / 1MB)
    "create vdisk file=`"$p`" maximum=$mb type=expandable" | diskpart | Out-Null
    if (-not (Test-Path $p)) { throw "VHD not created: $p" }
    [void]$script:created.Add($p)
}
# Attaches a VHD and returns its disk number, after making sure it really is our virtual disk of the given size.
function Attach($p, [long]$size) {
    if ($script:created -notcontains $p) { throw "Not a VHD of this script: $p" }
    Mount-DiskImage -ImagePath $p | Out-Null
    Start-Sleep -Seconds 2
    $d = Get-DiskImage -ImagePath $p | Get-Disk
    if ($d.BusType -ne 'File Backed Virtual' -or $d.Size -ne $size -or $d.IsSystem -or $d.IsBoot) { throw "Disk $($d.Number) is not the test VHD" }
    if ($d.IsOffline) { Set-Disk -Number $d.Number -IsOffline $false }
    if ($d.IsReadOnly) { Set-Disk -Number $d.Number -IsReadOnly $false }
    $d.Number
}
function Detach($p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Start-Sleep -Seconds 1 }

Add-Type -TypeDefinition @'
using System; using System.IO; using System.Runtime.InteropServices; using System.Security.Cryptography; using Microsoft.Win32.SafeHandles;
public static class DdRaw {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle h, byte[] buf, int count, out int got, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte[] buf, int count, out int put, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FlushFileBuffers(SafeFileHandle h);
    // Callers (the PowerShell wrappers Raw-Read, Raw-Sha, Raw-Write) pass only numbers that Assert-Ours confirmed.
    static SafeFileHandle Open(int disk, bool write) {
        SafeFileHandle h = CreateFileW(@"\\.\PhysicalDrive" + disk, write ? 0xC0000000u : 0x80000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException("cannot open disk " + disk + ": error " + Marshal.GetLastWin32Error());
        return h;
    }
    static void Seek(SafeFileHandle h, long at) {
        long np;
        if (!SetFilePointerEx(h, at, out np, 0)) throw new IOException("seek failed: error " + Marshal.GetLastWin32Error());
    }
    static int ReadFull(SafeFileHandle h, byte[] b, int length) {
        int n = 0;
        while (n < length) {
            byte[] part = b; int got;
            if (n > 0) { part = new byte[length - n]; }
            if (!ReadFile(h, part, length - n, out got, IntPtr.Zero)) throw new IOException("read failed: error " + Marshal.GetLastWin32Error());
            if (got <= 0) break;
            if (n > 0) Buffer.BlockCopy(part, 0, b, n, got);
            n += got;
        }
        return n;
    }
    public static byte[] Read(int disk, long offset, int length) {
        using (SafeFileHandle h = Open(disk, false)) {
            Seek(h, offset);
            byte[] b = new byte[length];
            if (ReadFull(h, b, length) != length) throw new IOException("short read at " + offset);
            return b;
        }
    }
    // SHA-256 (lower-case hex) of length bytes at offset, read in 1 MiB pieces.
    public static string Sha(int disk, long offset, long length) {
        using (SafeFileHandle h = Open(disk, false))
        using (SHA256 s = SHA256.Create()) {
            Seek(h, offset);
            byte[] b = new byte[1 << 20];
            long left = length;
            while (left > 0) {
                int n = (int)Math.Min(left, b.Length);
                if (ReadFull(h, b, n) != n) throw new IOException("short read in the hash at " + (offset + length - left));
                s.TransformBlock(b, 0, n, null, 0);
                left -= n;
            }
            s.TransformFinalBlock(b, 0, 0);
            return BitConverter.ToString(s.Hash).Replace("-", "").ToLowerInvariant();
        }
    }
    public static void Write(int disk, long offset, byte[] data) {
        using (SafeFileHandle h = Open(disk, true)) {
            Seek(h, offset);
            int put;
            if (!WriteFile(h, data, data.Length, out put, IntPtr.Zero) || put != data.Length) throw new IOException("write failed: error " + Marshal.GetLastWin32Error());
            FlushFileBuffers(h);
        }
    }
}
'@
function Raw-Read($n, [long]$off, [int]$len) { Assert-Ours $n; , [DdRaw]::Read([int]$n, $off, $len) }
function Raw-Sha($n, [long]$off, [long]$len) { Assert-Ours $n; [DdRaw]::Sha([int]$n, $off, $len) }
function Raw-Write($n, [long]$off, [byte[]]$data) { Assert-Ours $n; [DdRaw]::Write([int]$n, $off, $data) }
function Same-Bytes([byte[]]$a, [byte[]]$b) {
    if ($a.Length -ne $b.Length) { return $false }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($a)) -eq [BitConverter]::ToString($sha.ComputeHash($b)) } finally { $sha.Dispose() }
}
function Slice([byte[]]$a, [int]$from, [int]$len) { $r = New-Object byte[] $len; [Array]::Copy($a, $from, $r, 0, $len); , $r }
function Hash-Of($path) { if (Test-Path -LiteralPath $path -PathType Leaf) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash } else { 'missing' } }

# ---------------------------------------------------------------------------------------------------------------- the job
$script:runNo = 0
# Runs "usb-run <mode> <disk> <release> [extra]" with the test hooks; returns Exit, Outcome, Code, Left, State, Error and the whole text.
function Usb([string]$mode, $n, [string]$tag, [string]$app = '2.6.0', [string[]]$extra = @(), [switch]$NoVhd, [string]$Lang = 'ru') {
    Assert-Ours $n
    $script:runNo++
    $lf = Join-Path $Dir ("run{0:00}-{1}.log" -f $script:runNo, $tag)
    $env:DDUP_TEST_USB_PIN_TAG = $pinTag
    $env:DDUP_TEST_USB_PIN_SHA256 = $manifestSha
    $env:DDUP_TEST_USB_APPVERSION = $app
    if ($NoVhd) { Remove-Item Env:\DDUP_TEST_USB_ALLOW_VHD -ErrorAction SilentlyContinue } else { $env:DDUP_TEST_USB_ALLOW_VHD = '1' }
    try {
        $a = @('usb-run', $mode, "$n", "`"$Release`"") + $extra + @('--lang', $Lang, '--log', "`"$lf`"")
        $t0 = Get-Date
        $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden
        $secs = [int]((Get-Date) - $t0).TotalSeconds
    } finally { Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" } }
    $text = if (Test-Path $lf) { Get-Content $lf -Raw -Encoding UTF8 } else { '' }
    Log "----- usb-run $mode $tag (disk $n, exit $($p.ExitCode), $secs s) -----"
    Log $text
    $r = New-Object PSObject -Property @{ Exit = $p.ExitCode; Text = $text; Outcome = ''; Code = ''; Left = ''; State = ''; Error = ''; Secs = $secs }
    if ($text -match 'RESULT Outcome=(\w+) Code=(\S+) Left=(\w+)') { $r.Outcome = $Matches[1]; $r.Code = $Matches[2]; $r.Left = $Matches[3] }
    if ($text -match 'INSPECT State=(\w+)') { $r.State = $Matches[1] }
    if ($text -match 'ERROR ([^\r\n]*)') { $r.Error = $Matches[1] }
    Say "      usb-run $mode ($tag): exit $($p.ExitCode), $($r.Outcome) $($r.Code) left=$($r.Left)$(if ($r.State) { ' state=' + $r.State }) in $secs s"
    $r
}
function State-Of($n, $tag) { (Usb 'inspect' $n $tag).State }

# Runs docker with the arguments, its output (both streams) in $outFile; returns the exit code. (Start-Process: Windows PowerShell 5.1 turns
# the stderr of a native command into errors, and docker writes progress there.)
function Invoke-Docker([string[]]$a, $outFile) {
    $q = $a | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_.Replace('"', '\"') + '"' } else { $_ } }
    $p = Start-Process docker -ArgumentList $q -Wait -PassThru -NoNewWindow -RedirectStandardOutput "$outFile.out" -RedirectStandardError "$outFile.err"
    $t = @(); foreach ($f in "$outFile.out", "$outFile.err") { if (Test-Path $f) { $t += Get-Content $f } }
    Set-Content $outFile $t -Encoding utf8
    Remove-Item "$outFile.out", "$outFile.err" -Force -ErrorAction SilentlyContinue
    $p.ExitCode
}

# ---------------------------------------------------------------------------------------------------------------- reading the stick through Windows
function Wait-Volumes($n) {
    for ($i = 0; $i -lt 20; $i++) {
        Update-Disk -Number $n -ErrorAction SilentlyContinue
        $ok = $true
        foreach ($k in 1, 2) {
            $p = Get-Partition -DiskNumber $n -PartitionNumber $k -ErrorAction SilentlyContinue
            $v = if ($p) { $p | Get-Volume -ErrorAction SilentlyContinue } else { $null }
            if ($null -eq $v -or -not $v.FileSystem) { $ok = $false }
        }
        if ($ok) { return }
        Start-Sleep -Seconds 2
    }
}
# The root of p2 with a drive letter (assigned when Windows gave none), or $null.
function P2-Root($n) {
    Assert-Ours $n
    for ($i = 0; $i -lt 15; $i++) {
        $p = Get-Partition -DiskNumber $n -PartitionNumber 2 -ErrorAction SilentlyContinue
        if ($p -and ([string]$p.DriveLetter) -match '^[A-Z]$') { return "$($p.DriveLetter):\" }
        if ($p) { try { $p | Add-PartitionAccessPath -AssignDriveLetter -ErrorAction Stop } catch { } }
        Start-Sleep -Seconds 2
    }
    $null
}
function Chs([long]$lba) {
    $c = [long][math]::Floor($lba / 16065)
    if ($c -gt 1023) { return [byte[]](0xFE, 0xFF, 0xFF) }
    $h = [long][math]::Floor($lba / 63) % 255
    $s = ($lba % 63) + 1
    [byte[]]($h, ((($c -shr 2) -band 0xC0) -bor $s), ($c -band 0xFF))
}
function Entry([bool]$active, [byte]$type, [long]$lba, [long]$count) {
    $e = New-Object byte[] 16
    if ($active) { $e[0] = 0x80 }
    [Array]::Copy((Chs $lba), 0, $e, 1, 3)
    $e[4] = $type
    [Array]::Copy((Chs ($lba + $count - 1)), 0, $e, 5, 3)
    [Array]::Copy([BitConverter]::GetBytes([uint32]$lba), 0, $e, 8, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]$count), 0, $e, 12, 4)
    , $e
}
$p1Lba = 2048; $p1Sectors = 4194304; $p2Lba = 4196352

# After a job that leaves a complete stick: the table, the volumes, the bytes of the system, the program files, the marker, the state.
# $created '' = any (a new stick); otherwise the value stick.json must keep. Returns the stick.json object.
function Check-Stick($n, $name, [long]$diskBytes, [string]$app, [string]$created) {
    Assert-Ours $n $diskBytes
    Wait-Volumes $n
    $total = $diskBytes / 512
    $p2Sectors = [long][math]::Floor($total / 2048) * 2048 - $p2Lba
    # partitions as Windows sees them
    $parts = @(Get-Partition -DiskNumber $n | Sort-Object PartitionNumber)
    Check "$name`: two partitions" ($parts.Count -eq 2)
    if ($parts.Count -eq 2) {
        Check "$name`: p1 at 1 MiB, 2 GiB, type 0x0C, active" ($parts[0].Offset -eq 1048576 -and $parts[0].Size -eq 2147483648 -and $parts[0].MbrType -eq 12 -and $parts[0].IsActive)
        Check "$name`: p2 at 4196352 sectors, $p2Sectors sectors, type 0x07" ($parts[1].Offset -eq ($p2Lba * 512) -and $parts[1].Size -eq ($p2Sectors * 512) -and $parts[1].MbrType -eq 7)
    }
    $d = Get-Disk -Number $n
    Check "$name`: MBR partition style" ($d.PartitionStyle -eq 'MBR')
    $v1 = Get-Partition -DiskNumber $n -PartitionNumber 1 -ErrorAction SilentlyContinue | Get-Volume -ErrorAction SilentlyContinue
    $v2 = Get-Partition -DiskNumber $n -PartitionNumber 2 -ErrorAction SilentlyContinue | Get-Volume -ErrorAction SilentlyContinue
    Check "$name`: p1 is FAT32, label DDBOOT" ($v1 -and $v1.FileSystem -eq 'FAT32' -and $v1.FileSystemLabel -eq 'DDBOOT')
    Check "$name`: p2 is exFAT, label DDDATA" ($v2 -and $v2.FileSystem -eq 'exFAT' -and $v2.FileSystemLabel -eq 'DDDATA')
    # raw: sector 0 as UsbPlan builds it, the gap, p1
    $s0 = Raw-Read $n 0 512
    $sig = [BitConverter]::ToUInt32($s0, 440)
    $want = New-Object byte[] 512
    [Array]::Copy($headBytes, 0, $want, 0, 440)
    [Array]::Copy([BitConverter]::GetBytes([uint32]$sig), 0, $want, 440, 4)
    [Array]::Copy((Entry $true 0x0C $p1Lba $p1Sectors), 0, $want, 446, 16)
    [Array]::Copy((Entry $false 0x07 $p2Lba $p2Sectors), 0, $want, 462, 16)
    $want[510] = 0x55; $want[511] = 0xAA
    Check "$name`: sector 0 is exactly head[0..439] + signature + the two entries + 55AA" ($sig -ne 0 -and (Same-Bytes $s0 $want))
    Check "$name`: disk signature as Windows reports it" ([uint32]$d.Signature -eq $sig)
    $gap = Raw-Read $n 512 (1048576 - 512)
    Check "$name`: LBA 1..2047 equal head.bin[512..]" (Same-Bytes $gap (Slice $headBytes 512 (1048576 - 512)))
    Check "$name`: p1 SHA-256 (read raw) equals rawSha256 of the manifest" ((Raw-Sha $n 1048576 2147483648) -eq $rawSha)
    # p2 files
    $root = P2-Root $n
    Check "$name`: p2 has a drive letter to look at" ($null -ne $root)
    $sj = $null
    if ($root) {
        $dd = Join-Path $root 'DiskDuplicator'
        Check "$name`: DiskDuplicator\DiskDuplicator.exe equals the test exe" ((Hash-Of (Join-Path $dd 'DiskDuplicator.exe')) -eq (Hash-Of $Exe))
        Check "$name`: drivers\firmware, logs and drivers\README.txt exist" ((Test-Path (Join-Path $dd 'drivers\firmware') -PathType Container) -and (Test-Path (Join-Path $dd 'logs') -PathType Container) -and (Test-Path (Join-Path $dd 'drivers\README.txt') -PathType Leaf))
        Check "$name`: no unfinished.txt" (-not (Test-Path (Join-Path $dd 'unfinished.txt')))
        $sjPath = Join-Path $dd 'stick.json'
        if (Test-Path $sjPath) { try { $sj = Get-Content $sjPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $sj = $null } }
        Check "$name`: stick.json has exactly the keys format, lang, base, app, created" ($sj -and (($sj.PSObject.Properties.Name | Sort-Object) -join ',') -eq 'app,base,created,format,lang')
        if ($sj) {
            Check "$name`: stick.json values (format 1, lang ru, base $pinTag, app $app)" ($sj.format -eq 1 -and $sj.lang -eq 'ru' -and $sj.base -eq $pinTag -and $sj.app -eq $app)
            Check "$name`: stick.json created is an ISO 8601 UTC time" ([string]$sj.created -match '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$')
            if ($created) { Check "$name`: stick.json created kept" ([string]$sj.created -eq $created) }
        }
    }
    $st = State-Of $n "inspect-$($name -replace '[^A-Za-z0-9]', '')"
    Check "$name`: inspect says Ours" ($st -eq 'Ours')
    $sj
}

# ---------------------------------------------------------------------------------------------------------------- state
function Tree-Hashes($root) {
    $h = @{}
    Get-ChildItem -LiteralPath $root -Recurse -File -Force -ErrorAction SilentlyContinue | ForEach-Object { $h[$_.FullName.Substring($root.Length)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    $h
}
function Same-Hashes($x, $y) {
    if ($x.Count -ne $y.Count) { return $false }
    foreach ($k in $x.Keys) { if ($y[$k] -ne $x[$k]) { return $false } }
    $true
}
function Temp-Names { if (Test-Path $tempRoot) { (@(Get-ChildItem $tempRoot -Force | Where-Object { $_.Name -like 'usb-*' } | ForEach-Object { $_.Name }) | Sort-Object) -join ',' } else { '' } }

$vhdA = Join-Path $Dir 'stick-a.vhd'; $vhdB = Join-Path $Dir 'stick-b.vhd'; $vhdC = Join-Path $Dir 'small-c.vhd'
$sz8 = 8 * $GiB; $sz4 = 4 * $GiB
$relBefore = Tree-Hashes ($Release + '\')
$tempBefore = Temp-Names
Say "Release: $Release  tag $pinTag  manifest sha256 $manifestSha"
Say "Test exe: $Exe"

try {
    # ------------------------------------------------------------------------------------------------------------ 0. the guard itself
    New-Vhd $vhdA $sz8
    $nA = Attach $vhdA $sz8
    Say "VHD A: disk $nA"
    $outside = @(Get-Disk | Where-Object { $_.Number -ne $nA } | ForEach-Object { $_.Number })
    $refused = $true
    foreach ($o in $outside) { try { Assert-Ours $o; $refused = $false } catch { } }
    Check "guard: no other disk of this computer ($($outside.Count) found) passes Assert-Ours (none is ever used)" $refused

    # ------------------------------------------------------------------------------------------------------------ 1. create
    Say '=== 1. create on VHD A'
    $r = Usb 'create' $nA 'create-a' '2.6.0'
    Check 'create: exit 0, Success, the stick is Ours' ($r.Exit -eq 0 -and $r.Outcome -eq 'Success' -and $r.Left -eq 'Ours')
    Check 'create: all nine steps reported, the last is Done' ($r.Text -match 'STEP 9 Done start' -and $r.Text -match 'STEP 8 Cleanup Done')
    $sj = Check-Stick $nA 'create' $sz8 '2.6.0' ''
    $createdA = if ($sj) { [string]$sj.created } else { '' }
    Check 'create: no temporary folder of the program is left' ((Temp-Names) -eq $tempBefore)

    # ------------------------------------------------------------------------------------------------------------ 2. update of the program only
    Say '=== 2. update of the program (user files on p2 stay)'
    $root = P2-Root $nA
    $dd = Join-Path $root 'DiskDuplicator'
    $rnd = New-Object Random 17
    $buf = New-Object byte[] 300000; $rnd.NextBytes($buf)
    [IO.File]::WriteAllBytes((Join-Path $root 'keep.txt'), [Text.Encoding]::ASCII.GetBytes("user file before the update`r`n"))
    [IO.File]::WriteAllBytes((Join-Path $dd 'drivers\firmware\x.bin'), $buf)
    [IO.File]::WriteAllText((Join-Path $dd 'logs\old.log'), "an old log`r`n")
    # an old program on the stick: the update has to replace it
    [IO.File]::WriteAllBytes((Join-Path $dd 'DiskDuplicator.exe'), [Text.Encoding]::ASCII.GetBytes('old program'))
    Start-Sleep -Seconds 1
    $userBefore = @{}
    foreach ($rel in 'keep.txt', 'DiskDuplicator\drivers\firmware\x.bin', 'DiskDuplicator\logs\old.log', 'DiskDuplicator\drivers\README.txt') { $userBefore[$rel] = Hash-Of (Join-Path $root $rel) }
    $s0Before = Raw-Read $nA 0 512
    $headBefore = Raw-Sha $nA 0 1048576
    $r = Usb 'updateprogram' $nA 'updprog-a' '2.6.1'
    Check 'updateprogram: exit 0, Success, Ours' ($r.Exit -eq 0 -and $r.Outcome -eq 'Success' -and $r.Left -eq 'Ours')
    $root = P2-Root $nA; $dd = Join-Path $root 'DiskDuplicator'
    $same = $true; foreach ($k in $userBefore.Keys) { if ((Hash-Of (Join-Path $root $k)) -ne $userBefore[$k]) { $same = $false } }
    Check 'updateprogram: keep.txt, drivers\firmware\x.bin, logs\old.log and drivers\README.txt kept byte for byte' $same
    Check 'updateprogram: the old program is replaced by the test exe' ((Hash-Of (Join-Path $dd 'DiskDuplicator.exe')) -eq (Hash-Of $Exe))
    $sj2 = Get-Content (Join-Path $dd 'stick.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Check 'updateprogram: stick.json rewritten (app 2.6.1), created and base kept' ($sj2.app -eq '2.6.1' -and [string]$sj2.created -eq $createdA -and $sj2.base -eq $pinTag -and $sj2.format -eq 1)
    Check 'updateprogram: no unfinished.txt' (-not (Test-Path (Join-Path $dd 'unfinished.txt')))
    Check 'updateprogram: sector 0 and the head (LBA 0..2047) untouched' ((Same-Bytes (Raw-Read $nA 0 512) $s0Before) -and (Raw-Sha $nA 0 1048576) -eq $headBefore)
    Check 'updateprogram: p1 untouched (SHA-256 equals rawSha256)' ((Raw-Sha $nA 1048576 2147483648) -eq $rawSha)
    Check 'updateprogram: inspect says Ours' ((State-Of $nA 'inspect-updprog') -eq 'Ours')

    # ------------------------------------------------------------------------------------------------------------ 3. update of the system
    Say '=== 3. update of the system (p2 kept)'
    # Damage two sectors of the gap (outside every volume): the update has to write them again.
    $tampered = $false
    try {
        $junk = New-Object byte[] 512
        for ($i = 0; $i -lt 512; $i++) { $junk[$i] = 0xEE }
        Raw-Write $nA 2560 $junk
        Raw-Write $nA (2047 * 512) $junk
        $tampered = $true
    } catch { Say "      (the gap could not be damaged first: $($_.Exception.Message))" }
    if ($tampered) { Check 'updatesystem: the gap (LBA 5, LBA 2047) is damaged before the update' (-not (Same-Bytes (Raw-Read $nA 2560 512) (Slice $headBytes 2560 512))) }
    $r = Usb 'updatesystem' $nA 'updsys-a' '2.6.2'
    Check 'updatesystem: exit 0, Success, Ours' ($r.Exit -eq 0 -and $r.Outcome -eq 'Success' -and $r.Left -eq 'Ours')
    $root = P2-Root $nA; $dd = Join-Path $root 'DiskDuplicator'
    $same = $true; foreach ($k in $userBefore.Keys) { if ((Hash-Of (Join-Path $root $k)) -ne $userBefore[$k]) { $same = $false } }
    Check 'updatesystem: user files on p2 kept byte for byte' $same
    Check 'updatesystem: bytes 440..511 of sector 0 unchanged (signature and table)' (Same-Bytes (Slice (Raw-Read $nA 0 512) 440 72) (Slice $s0Before 440 72))
    $sj3 = Check-Stick $nA 'updatesystem' $sz8 '2.6.2' $createdA
    Check 'updatesystem: no temporary folder of the program is left' ((Temp-Names) -eq $tempBefore)

    # ------------------------------------------------------------------------------------------------------------ 4. interrupted update
    Say '=== 4. interrupted update of the system: refused program update, then Finish'
    $r = Usb 'updatesystem' $nA 'updsys-cancel' '2.6.2' @('--cancel-at', '5')
    Check 'interrupted update: exit 2, Cancelled, the job says OursUpdateInterrupted' ($r.Exit -eq 2 -and $r.Outcome -eq 'Cancelled' -and $r.Left -eq 'OursUpdateInterrupted')
    $st = State-Of $nA 'inspect-interrupted'
    Check 'interrupted update: inspect says OursUpdateInterrupted' ($st -eq 'OursUpdateInterrupted')
    $root = P2-Root $nA; $dd = Join-Path $root 'DiskDuplicator'
    $mk = Join-Path $dd 'unfinished.txt'
    Check 'interrupted update: unfinished.txt on p2 starts with "update"' ((Test-Path $mk) -and ((Get-Content $mk -TotalCount 1) -eq 'update'))
    $sjBefore = Hash-Of (Join-Path $dd 'stick.json'); $exeBefore = Hash-Of (Join-Path $dd 'DiskDuplicator.exe')
    $r = Usb 'updateprogram' $nA 'updprog-refused' '2.6.3'
    Check 'interrupted update: updateprogram refused with code "unfinished" (exit 1)' ($r.Exit -eq 1 -and $r.Code -eq 'unfinished')
    Check 'interrupted update: the refused updateprogram changed nothing on p2' ((Hash-Of (Join-Path $dd 'stick.json')) -eq $sjBefore -and (Hash-Of (Join-Path $dd 'DiskDuplicator.exe')) -eq $exeBefore -and (Test-Path $mk))
    Check 'interrupted update: inspect still says OursUpdateInterrupted' ((State-Of $nA 'inspect-after-refusal') -eq 'OursUpdateInterrupted')
    $r = Usb 'updatesystem' $nA 'updsys-finish' '2.6.2'
    Check 'finish: updatesystem exit 0, Success, Ours' ($r.Exit -eq 0 -and $r.Outcome -eq 'Success' -and $r.Left -eq 'Ours')
    $root = P2-Root $nA
    $same = $true; foreach ($k in $userBefore.Keys) { if ((Hash-Of (Join-Path $root $k)) -ne $userBefore[$k]) { $same = $false } }
    Check 'finish: user files on p2 kept byte for byte' $same
    $sj4 = Check-Stick $nA 'finish' $sz8 '2.6.2' $createdA
    Check 'finish: bytes 440..511 of sector 0 still the original' (Same-Bytes (Slice (Raw-Read $nA 0 512) 440 72) (Slice $s0Before 440 72))
    $a1 = Raw-Sha $nA 1048576 2147483648
    Check 'p1 not changed by Windows since the job (second raw hash equals rawSha256)' ($a1 -eq $rawSha)

    # ------------------------------------------------------------------------------------------------------------ 5. interrupted create, on VHD B
    Say '=== 5. refusals on a blank disk, interrupted create on VHD B'
    New-Vhd $vhdB $sz8
    $nB = Attach $vhdB $sz8
    Say "VHD B: disk $nB"
    $b0 = Raw-Sha $nB 0 1048576
    $r = Usb 'updatesystem' $nB 'upd-blank' '2.6.0'
    Check 'blank disk: updatesystem refused as not ours (code "ours", exit 1)' ($r.Exit -eq 1 -and $r.Code -eq 'ours')
    $r = Usb 'updateprogram' $nB 'updprog-blank' '2.6.0'
    Check 'blank disk: updateprogram refused as not ours (code "ours", exit 1)' ($r.Exit -eq 1 -and $r.Code -eq 'ours')
    Check 'blank disk: nothing was written' ((Raw-Sha $nB 0 1048576) -eq $b0)
    Check 'blank disk: inspect says Blank' ((State-Of $nB 'inspect-blank') -eq 'Blank')

    $r = Usb 'create' $nB 'create-cancel5' '2.6.0' @('--cancel-at', '5')
    Check 'create cancelled while p1 is written: exit 2, Cancelled' ($r.Exit -eq 2 -and $r.Outcome -eq 'Cancelled')
    Check 'create cancelled while p1 is written: the job says Blank or OursNoData' (@('Blank', 'OursNoData') -contains $r.Left)
    $st = State-Of $nB 'inspect-cancel5'
    Check "create cancelled while p1 is written: inspect says Blank or OursNoData (got $st), as the job said ($($r.Left))" (@('Blank', 'OursNoData') -contains $st -and $st -eq $r.Left)
    if ($st -eq 'Blank') { $z = Raw-Read $nB 0 512; Check 'create cancelled while p1 is written: Blank means sector 0 is all zero' (@($z | Where-Object { $_ -ne 0 }).Count -eq 0) }
    $r = Usb 'create' $nB 'create-cancel6' '2.6.0' @('--cancel-at', '6')
    Check 'create cancelled when the program step starts: exit 2, Cancelled' ($r.Exit -eq 2 -and $r.Outcome -eq 'Cancelled')
    $st = State-Of $nB 'inspect-cancel6'
    Check "create cancelled when the program step starts: the table is written, p2 not complete (inspect: $st, job: $($r.Left))" (@('OursNoData', 'OursIncomplete', 'OursUnchecked') -contains $st -and @('OursNoData', 'OursIncomplete') -contains $r.Left)
    if ($st -eq 'OursNoData') {
        $r = Usb 'updatesystem' $nB 'upd-nodata' '2.6.0' @() -Lang en
        Check 'p2 without a file system: updatesystem refused (exit 1, code "p2fs")' ($r.Exit -eq 1 -and $r.Code -eq 'p2fs')
    } else { Say "      (state ${st}: the refusal of an update without an exFAT p2 is not tried)" }
    $r = Usb 'create' $nB 'create-b' '2.6.0'
    Check 'create again after the interrupted ones: exit 0, Success, Ours' ($r.Exit -eq 0 -and $r.Outcome -eq 'Success' -and $r.Left -eq 'Ours')
    $null = Check-Stick $nB 'create again' $sz8 '2.6.0' ''
    Check 'cancelled and repeated creates leave no temporary folder' ((Temp-Names) -eq $tempBefore)

    # ------------------------------------------------------------------------------------------------------------ 6. refusals
    Say '=== 6. refusals'
    $b1 = Raw-Sha $nB 0 1048576
    $bP1 = Raw-Sha $nB 1048576 67108864
    $r = Usb 'create' $nB 'create-novhd' '2.6.0' @() -NoVhd -Lang en
    Check 'without DDUP_TEST_USB_ALLOW_VHD the VHD is refused as not USB (exit 1, "eligibility", "bus: VHD")' ($r.Exit -eq 1 -and $r.Code -eq 'eligibility' -and $r.Error -match 'not a USB drive' -and $r.Error -match 'VHD')
    Check 'refused as not USB: the disk is unchanged (first MiB and first 64 MiB of p1)' ((Raw-Sha $nB 0 1048576) -eq $b1 -and (Raw-Sha $nB 1048576 67108864) -eq $bP1)
    $r = Usb 'updatesystem' $nB 'updsys-novhd' '2.6.0' @() -NoVhd -Lang en
    Check 'without the switch updatesystem is refused as well (exit 1, "eligibility")' ($r.Exit -eq 1 -and $r.Code -eq 'eligibility')

    New-Vhd $vhdC $sz4
    $nC = Attach $vhdC $sz4
    Say "VHD C: disk $nC (4 GiB)"
    $c0 = Raw-Sha $nC 0 1048576
    $r = Usb 'create' $nC 'create-small' '2.6.0' @() -Lang en
    Check 'a 4 GiB VHD is refused as too small (exit 1, "eligibility", "too small")' ($r.Exit -eq 1 -and $r.Code -eq 'eligibility' -and $r.Error -match 'too small')
    Check 'too small: the disk is unchanged' ((Raw-Sha $nC 0 1048576) -eq $c0)
    $r = Usb 'create' $nC 'create-small-novhd' '2.6.0' @() -NoVhd -Lang en
    Check 'a 4 GiB VHD without the switch is refused too (both reasons)' ($r.Exit -eq 1 -and $r.Code -eq 'eligibility' -and $r.Error -match 'too small' -and $r.Error -match 'not a USB drive')
    # The job is never pointed at a disk that is not ours: Usb calls Assert-Ours first. A detached VHD has no disk number, and a
    # physical disk is never named here, so the "number of another disk" case is covered by the guard check at the start only.
    Check 'the release folder is unchanged (every file, no new file)' ((Same-Hashes $relBefore (Tree-Hashes ($Release + '\'))) -and (Tree-Hashes ($Release + '\')).Count -eq $relBefore.Count)
    Check 'no temporary folder of the program is left' ((Temp-Names) -eq $tempBefore)

    # ------------------------------------------------------------------------------------------------------------ 7. boot
    Detach $vhdC
    Detach $vhdB
    if ($Boot) {
        Say '=== 7. boot of stick A in QEMU (uefi-sb, bios)'
        $a2 = Raw-Sha $nA 1048576 2147483648
        Check 'before the boot: p1 still equals rawSha256' ($a2 -eq $rawSha)
        Detach $vhdA
        $out = Join-Path $Dir 'boot-out'
        New-Item -ItemType Directory $out | Out-Null
        $docker = Get-Command docker -ErrorAction SilentlyContinue
        $dockerOk = $false
        if ($docker) { $dockerOk = ((Invoke-Docker @('info') (Join-Path $Dir 'docker-info.log')) -eq 0) }
        Check 'Docker is running' $dockerOk
        if ($dockerOk) {
            $script = @'
set -uo pipefail
RES=/out; TMP=/tmp/ddstick; MEM=3072; TIMEOUT=300; FW=/usr/share/OVMF
mkdir -p "$TMP" "$RES"
STICK="$TMP/stick.img"
exec > >(tee "$RES/summary.txt") 2>&1
export DEBIAN_FRONTEND=noninteractive
fail=0
bad() { echo "FAIL: $*"; fail=1; }
die() { echo "FATAL: $*"; echo "STICK-VHD-BOOT: FAIL"; exit 1; }
[ -e /dev/kvm ] || die "no /dev/kvm"
[ -r /dev/kvm ] && [ -w /dev/kvm ] || die "/dev/kvm is not usable"
echo "== install tools"
apt-get update -qq
apt-get install -y -qq --no-install-recommends qemu-system-x86 qemu-utils ovmf seabios socat netpbm python3 gzip util-linux >/dev/null || die "cannot install tools"
for f in OVMF_CODE_4M.secboot.fd OVMF_VARS_4M.ms.fd OVMF_CODE_4M.fd OVMF_VARS_4M.fd; do [ -f "$FW/$f" ] || die "missing $FW/$f"; done
echo "== convert the VHD to a raw copy"
rm -f "$STICK"
qemu-img convert --image-opts -O raw "driver=vpc,force_size=on,file.filename=/in/$VHD_FILE" "$STICK" || { rm -f "$STICK"; qemu-img convert -f vpc -O raw "/in/$VHD_FILE" "$STICK"; } || die "qemu-img convert failed"
SZ=$(stat -c %s "$STICK")
[ "$SZ" = "$VHD_BYTES" ] || die "raw copy is $SZ bytes, the VHD is $VHD_BYTES"
GOT=$(dd if="$STICK" bs=1M skip=1 count=2048 status=none | sha256sum | cut -d' ' -f1)
[ "$GOT" = "$RAW_SHA" ] && echo "raw copy: p1 sha256 equals rawSha256" || bad "raw copy: p1 sha256 $GOT is not rawSha256"
'@
            $boot = @'
shot_drivers() { :; }
echo "== boots (RAM ${MEM} MB)"
for mode in uefi-sb bios; do
    boot "$mode" "$mode" "$MEM" || bad "boot $mode"
done
echo "== result"
if [ "$fail" = 0 ]; then echo "STICK-VHD-BOOT: PASS"; else echo "STICK-VHD-BOOT: FAIL"; fi
exit "$fail"
'@
            # the boot function itself is the one of image\test-stick.sh (cut out of it inside the container)
            $cut = "`n" + 'sed -n ''/^MARKER=""; WALL=0$/,/^# Opens the Drivers window/p'' /image/test-stick.sh | head -n -1 > "$TMP/boot-fn.sh"' + "`n" + '[ -s "$TMP/boot-fn.sh" ] || die "cannot cut the boot function out of test-stick.sh"' + "`n" + '. "$TMP/boot-fn.sh"' + "`n"
            $text = ($script + $cut + $boot) -replace "`r", ''
            [IO.File]::WriteAllText((Join-Path $out 'boot.sh'), $text, (New-Object Text.UTF8Encoding($false)))
            $repo = (Split-Path $PSScriptRoot).Replace('\', '/')
            $env:MSYS_NO_PATHCONV = '1'
            $dockerArgs = @('run', '--rm', '--cpus=3', '--memory=6g', '--memory-swap=6g', '--privileged', '--device', '/dev/kvm', '--name', 'dd-s0-tu17-boot',
                '-e', "VHD_FILE=stick-a.vhd", '-e', "VHD_BYTES=$sz8", '-e', "RAW_SHA=$rawSha",
                '-v', "$repo/image:/image:ro", '-v', "$($Dir.Replace('\', '/')):/in:ro", '-v', "$($out.Replace('\', '/')):/out", 'debian:trixie', 'bash', '/out/boot.sh')
            Say "docker $($dockerArgs -join ' ')"
            $dockerExit = Invoke-Docker $dockerArgs (Join-Path $Dir 'docker.log')
            $dl = Get-Content (Join-Path $Dir 'docker.log') -ErrorAction SilentlyContinue
            foreach ($line in $dl) { if ($line -match '^(uefi-sb|bios): |^FAIL|^FATAL|^STICK-VHD-BOOT|^raw copy|DD-BOOT-OK') { Log "      $line" } }
            Check 'boot: the raw copy of the VHD has the right size and p1 (read by QEMU tools)' (($dl -match '^raw copy: p1 sha256 equals rawSha256').Count -gt 0)
            Check 'boot: uefi-sb boots to DD-BOOT-OK with SB=1 and STICK=yes/yes' (($dl -match '^uefi-sb: PASS').Count -gt 0)
            Check 'boot: bios boots to DD-BOOT-OK with STICK=yes/yes' (($dl -match '^bios: PASS').Count -gt 0)
            Check "boot: the container ended with STICK-VHD-BOOT: PASS (exit $dockerExit)" ($dockerExit -eq 0 -and ($dl -match '^STICK-VHD-BOOT: PASS').Count -gt 0)
            foreach ($f in Get-ChildItem $out -Filter 'stick-*.png' -ErrorAction SilentlyContinue) { Say "      screenshot: $($f.FullName)" }
        }
    }
    Check 'the release folder is unchanged at the end' ((Same-Hashes $relBefore (Tree-Hashes ($Release + '\'))) -and (Tree-Hashes ($Release + '\')).Count -eq $relBefore.Count)
}
catch { Say "EXCEPTION: $($_.Exception.Message)  @ line $($_.InvocationInfo.ScriptLineNumber)"; $script:fail++ }
finally {
    # Only the VHD files this script created are detached and deleted.
    foreach ($x in $script:created) {
        Detach $x
        if (-not $Keep) { Remove-Item $x -Force -ErrorAction SilentlyContinue }
    }
    Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
    Remove-Item Env:\DISKDUPLICATOR_NO_STATS -ErrorAction SilentlyContinue
    Remove-Item Env:\MSYS_NO_PATHCONV -ErrorAction SilentlyContinue
    Say "FAILED: $script:fail"
    Log 'finished'
}
exit ([int]($script:fail -gt 0))
