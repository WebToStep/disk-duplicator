# Real-disk test. Needs administrator rights. Works only on VHD files it creates itself in -Dir (an empty folder).
# -Rescue (with -Exe pointing to the TEST build, build\DiskDuplicator.test.exe): also the rescue-copy section at the end
# (faults are injected by the test hooks of the test build; the release exe has none).
param([string]$Dir, [string]$Exe, [switch]$Rescue)
$ErrorActionPreference = 'Stop'
$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Write-Host 'Needs administrator rights.'; exit 2 }
if (-not $Dir -or -not $Exe -or -not (Test-Path -LiteralPath $Dir -PathType Container) -or -not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
    Write-Host 'Usage: test-disks.ps1 -Dir <empty folder> -Exe <DiskDuplicator.exe | DiskDuplicator.test.exe> [-Rescue]'; exit 2
}
$Dir = (Resolve-Path -LiteralPath $Dir).Path.TrimEnd('\')
$Exe = (Resolve-Path -LiteralPath $Exe).Path
if (@(Get-ChildItem -LiteralPath $Dir -Force).Count -gt 0) { Write-Host "The folder $Dir is not empty: use an empty folder (the script deletes its own VHD files there)."; exit 2 }
# No test switch left over from an earlier session may reach this run; no statistics are sent.
Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
$env:DISKDUPLICATOR_NO_STATS = '1'
$log = Join-Path $Dir 'disk-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
$script:created = New-Object System.Collections.ArrayList     # every VHD this script made: the only disks it may ever name
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
# Throws unless disk number $n is, right now, the attached disk of a VHD file this script created (and not a system or boot disk).
function Assert-Ours($n) {
    foreach ($p in $script:created) {
        $di = Get-DiskImage -ImagePath $p -ErrorAction SilentlyContinue
        if ($null -eq $di -or -not $di.Attached) { continue }
        $d = $di | Get-Disk
        if ($d.Number -eq [int]$n -and $d.BusType -eq 'File Backed Virtual' -and -not $d.IsSystem -and -not $d.IsBoot) { return }
    }
    throw "Disk $n is not a VHD created by this script: refusing to go on"
}
# The program is started with a disk:N argument only after Assert-Ours confirmed that N.
function Run([string[]]$a) {
    foreach ($x in $a) { if ($x -match '^disk:(\d+)$') { Assert-Ours ([int]$Matches[1]) } }
    $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode
}
$a = Join-Path $Dir 'src.vhd'; $b = Join-Path $Dir 'dst.vhd'; $img = Join-Path $Dir 'vhd.ddup'

function New-Vhd($p, $mb = 1024) {
    if ([IO.Path]::GetDirectoryName($p) -ne $Dir) { throw "VHD outside the test folder: $p" }
    if (Test-Path $p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Remove-Item $p -Force }
    "create vdisk file=`"$p`" maximum=$mb type=expandable" | diskpart | Out-Null
    if (-not (Test-Path $p)) { throw "VHD not created: $p" }
    if ($script:created -notcontains $p) { [void]$script:created.Add($p) }
}
# Attaches a VHD and returns its disk number, after making sure it really is our virtual disk of the given size.
function Attach($p, $size = 1GB, [switch]$ReadOnly) {
    if ($script:created -notcontains $p) { throw "Not a VHD of this script: $p" }
    if ($ReadOnly) { Mount-DiskImage -ImagePath $p -Access ReadOnly | Out-Null } else { Mount-DiskImage -ImagePath $p | Out-Null }
    Start-Sleep -Seconds 2
    $d = Get-DiskImage -ImagePath $p | Get-Disk
    if ($d.BusType -ne 'File Backed Virtual' -or $d.Size -ne $size -or $d.IsSystem -or $d.IsBoot) { throw "Disk $($d.Number) is not the test VHD" }
    $d.Number
}
function Detach($p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Start-Sleep -Seconds 1 }
function Hashes($root) {
    $h = @{}
    Get-ChildItem $root -Recurse -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notmatch 'System Volume Information|\$RECYCLE' } |
        ForEach-Object { $h[$_.FullName.Substring($root.Length)] = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    $h
}
function Same($x, $y) {
    if ($x.Count -ne $y.Count -or $x.Count -eq 0) { return $false }
    foreach ($k in $x.Keys) { if ($y[$k] -ne $x[$k]) { return $false } }
    $true
}
# Mounts the VHD alone, gives its data volume a letter if needed, compares files with $want and runs chkdsk.
function Inspect($p, $want, $name, $size = 1GB) {
    $n = Attach $p $size
    Update-Disk -Number $n -ErrorAction SilentlyContinue
    $d = Get-Disk -Number $n
    if ($d.IsOffline) { Set-Disk -Number $n -IsOffline $false }
    if ($d.IsReadOnly) { Set-Disk -Number $n -IsReadOnly $false }
    $part = Get-Partition -DiskNumber $n | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1
    Check "$name partition table restored" ($null -ne $part)
    if ($null -eq $part) { Detach $p; return }
    if (-not $part.DriveLetter) { $part | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $part = Get-Partition -DiskNumber $n -PartitionNumber $part.PartitionNumber }
    $root = "$($part.DriveLetter):\"
    $got = Hashes $root
    Check "$name files identical ($($got.Count) files)" (Same $want $got)
    Check "$name volume label" ((Get-Volume -DriveLetter $part.DriveLetter).FileSystemLabel -eq 'DDSRC')
    cmd /c "chkdsk $($part.DriveLetter): > `"$Dir\chkdsk.txt`" 2>&1"
    Check "$name chkdsk clean (exit $LASTEXITCODE)" ($LASTEXITCODE -eq 0)
    Detach $p
}

try {
    New-Vhd $a; New-Vhd $b
    $ns = Attach $a
    Initialize-Disk -Number $ns -PartitionStyle GPT
    $part = New-Partition -DiskNumber $ns -UseMaximumSize -AssignDriveLetter
    Format-Volume -DriveLetter $part.DriveLetter -FileSystem NTFS -NewFileSystemLabel DDSRC -Confirm:$false | Out-Null
    $root = "$($part.DriveLetter):\"
    $rnd = New-Object Random 7
    New-Item -ItemType Directory "$root\docs\deep\deeper" | Out-Null
    $buf = New-Object byte[] (30MB); $rnd.NextBytes($buf); [IO.File]::WriteAllBytes("$root\random.bin", $buf)
    $buf = New-Object byte[] (20MB); $rnd.NextBytes($buf); [IO.File]::WriteAllBytes("$root\deleted.bin", $buf)
    [IO.File]::WriteAllBytes("$root\zeros.bin", (New-Object byte[] (8MB)))
    1..200 | ForEach-Object { Set-Content "$root\docs\file$_.txt" ("line $_ " * (50 * $_)) }
    $cyr = -join (0x43A, 0x438, 0x440, 0x438, 0x43B, 0x43B, 0x438, 0x446, 0x430 | ForEach-Object { [char]$_ })
    Set-Content -LiteralPath "$root\docs\deep\deeper\$cyr.txt" $cyr -Encoding utf8
    Remove-Item "$root\deleted.bin"
    $want = Hashes $root
    Log "source: disk $ns, volume $root, $($want.Count) files"

    # --- 1. disk -> disk ---
    $nd = Attach $b
    Check 'clone disk to disk' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\clone.log`"")) -eq 0)
    Get-Content "$Dir\clone.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'clone: every sector readable' (-not (Select-String -Path (Join-Path $Dir 'clone.log') -Pattern 'Unreadable' -Quiet))
    Check 'clone: write verified' (Select-String -Path (Join-Path $Dir 'clone.log') -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect $b $want 'clone:'

    # --- 2. disk -> file -> disk ---
    $ns = Attach $a
    $shadows = @(Get-CimInstance Win32_ShadowCopy).Count
    Check 'backup disk to image' ((Run @('backup', "disk:$ns", "`"$img`"", '--password', 'vhd-test', '--lang', 'en', '--log', "`"$Dir\backup.log`"")) -eq 0)
    Get-Content "$Dir\backup.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'backup: every sector readable' (-not (Select-String -Path (Join-Path $Dir 'backup.log') -Pattern 'Unreadable' -Quiet))
    Log "      image file: $((Get-Item $img).Length) bytes"
    Check 'no snapshots left behind' (@(Get-CimInstance Win32_ShadowCopy).Count -eq $shadows)
    Check 'verify image' ((Run @('verify', "`"$img`"", '--password', 'vhd-test')) -eq 0)
    Detach $a
    New-Vhd $b
    $nd = Attach $b
    Check 'restore with wrong password refused' ((Run @('restore', "`"$img`"", "disk:$nd", '--password', 'nope', '--yes')) -eq 1)
    Check 'restore image to disk' ((Run @('restore', "`"$img`"", "disk:$nd", '--password', 'vhd-test', '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\restore.log`"")) -eq 0)
    Get-Content "$Dir\restore.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'restore: write verified' (Select-String -Path (Join-Path $Dir 'restore.log') -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b
    Inspect $b $want 'restore:'

    if ($Rescue) {
        # --- 3. rescue copy (test build only: simulated read faults of the source disk, stop of the job, raw disk access) ---
        # The source VHD is attached read-only from here on: Windows cannot write to its volume, so the change markers of the
        # source stay the same between a stopped run and its continuation. --no-vss: no snapshot of a read-only volume.
        $exeText = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($Exe)).Replace([string][char]0, '')
        $isTest = $exeText.Contains('DDUP_TEST_FAIL_READ') -and $exeText.Contains('DDUP_TEST_CANCEL_AT') -and $exeText.Contains('DDUP_TEST_MAPDIR')
        Check 'rescue: -Exe is a test build (has the fault hooks)' $isTest
        if (-not $isTest) { throw 'the rescue section needs the test build (build\DiskDuplicator.test.exe)' }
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
    // Callers (the PowerShell wrappers Read-RawBytes, Wr, Blk) pass only numbers that Assert-Ours confirmed.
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
    public static void Write(int disk, long offset, byte[] data) {
        using (SafeFileHandle h = Open(disk, true)) {
            Seek(h, offset);
            int put;
            if (!WriteFile(h, data, data.Length, out put, IntPtr.Zero) || put != data.Length) throw new IOException("write failed: error " + Marshal.GetLastWin32Error());
            FlushFileBuffers(h);
        }
    }
    // SHA-256 of every whole MiB of the disk, as hex strings.
    public static string[] Blocks(int disk, long size) {
        string[] r = new string[(int)(size >> 20)];
        byte[] b = new byte[1 << 20];
        using (SafeFileHandle h = Open(disk, false))
        using (SHA256 s = SHA256.Create()) {
            Seek(h, 0);
            for (int i = 0; i < r.Length; i++) {
                if (ReadFull(h, b, b.Length) != b.Length) throw new IOException("short read in MiB " + i);
                r[i] = BitConverter.ToString(s.ComputeHash(b, 0, b.Length));
            }
        }
        return r;
    }
    public static bool IsZero(byte[] b) { for (int i = 0; i < b.Length; i++) if (b[i] != 0) return false; return true; }
    public static string Sha(byte[] b) { using (SHA256 s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)); }
}
'@
        function Read-RawBytes($n, [long]$off, [int]$len) { Assert-Ours $n; , [DdRaw]::Read([int]$n, $off, $len) }
        function Wr($n, [long]$off, [byte[]]$data) { Assert-Ours $n; [DdRaw]::Write([int]$n, $off, $data) }
        function Blk($n, [long]$size) { Assert-Ours $n; , [DdRaw]::Blocks([int]$n, $size) }
        function Ascii($bytes, $at, $n) { [Text.Encoding]::ASCII.GetString($bytes, $at, $n) }
        function Sector0Kind($n) {
            $s = Read-RawBytes $n 0 512
            if ((Ascii $s 0 28) -eq 'DDUP RESCUE COPY IN PROGRESS') { return 'token:' + (Ascii $s 64 64) }
            if ($s[510] -eq 0x55 -and $s[511] -eq 0xAA -and $s[450] -eq 0xEE) { return 'protective-mbr' }
            if ([DdRaw]::IsZero($s)) { return 'zeros' }
            'other'
        }
        function BackupGptOk($n) { $d = Get-Disk -Number $n; (Ascii (Read-RawBytes $n ([long]$d.Size - 512) 512) 0 8) -eq 'EFI PART' }

        # Folders of this section: the maps of the program (never on a test disk) and its diagnostic logs.
        $mapDir = Join-Path $Dir 'maps'; $diagDir = Join-Path $Dir 'diag'
        New-Item -ItemType Directory $mapDir, $diagDir | Out-Null
        # Takes the disk of one of this script's own VHDs offline (Windows then mounts no volume of it, writes no metadata to it and
        # the program has no mounted volume to read live or to lock). Raw access by the program and by this script still works.
        function Set-Offline($n, $what) {
            Assert-Ours $n
            Set-Disk -Number $n -IsOffline $true
            Start-Sleep -Seconds 1
            Log "      disk $n ($what) offline: $((Get-Disk -Number $n).IsOffline)"
        }
        function Reset-Hooks {
            Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
            $env:DDUP_TEST_MAPDIR = $mapDir; $env:DDUP_TEST_LOGDIR = $diagDir
        }
        # The source disk fails every read that touches [at, at+len) with error 23 (CRC): a bad area.
        function Set-BadRange($at, $len) { $env:DDUP_TEST_FAIL_READ = "$at"; $env:DDUP_TEST_FAIL_READ_LEN = "$len"; $env:DDUP_TEST_FAIL_READ_CODE = '23' }
        function ClearMaps { Get-ChildItem $mapDir -File -ErrorAction SilentlyContinue | Remove-Item -Force }
        function MapOf { $m = @(Get-ChildItem $mapDir -Filter 'rescue-*.map' -File -ErrorAction SilentlyContinue); if ($m.Count -eq 1) { [IO.File]::ReadAllText($m[0].FullName) } else { '' } }
        function RunLogged($name, [string[]]$a) {
            $c = Run ($a + @('--lang', 'en', '--no-stats', '--log', "`"$Dir\$name.log`""))
            Get-Content "$Dir\$name.log" -Encoding utf8 -ErrorAction SilentlyContinue | ForEach-Object { Log "      $_" }
            $c
        }
        function TextOf($name) { if (Test-Path "$Dir\$name.log") { Get-Content "$Dir\$name.log" -Raw -Encoding utf8 } else { '' } }
        function TokenOfMap($m) { if ($m -match 'target-token=([0-9a-f]{64})') { $Matches[1] } else { 'none' } }
        # Whole-disk comparison of two targets, each attached read-only alone; the first differing MiB blocks are logged.
        function SameRaw($p1, $p2, $size) {
            $n = Attach $p1 $size -ReadOnly; $x = Blk $n $size; Detach $p1
            $n = Attach $p2 $size -ReadOnly; $y = Blk $n $size; Detach $p2
            $diff = @(); for ($i = 0; $i -lt $x.Count; $i++) { if ($x[$i] -ne $y[$i]) { $diff += $i } }
            if ($diff.Count -gt 0) { Log "      raw content differs in $($diff.Count) MiB blocks, first at MiB: $(($diff | Select-Object -First 8) -join ', ')" }
            $diff.Count -eq 0
        }
        # Source and copy of a rescue clone: they may differ only in the MiB blocks that touch [lo, lo+len), and there the copy is zeros.
        function LostRangeOnly($p1, $p2, $size, $lo, $len) {
            $n = Attach $p1 $size -ReadOnly; $x = Blk $n $size; $srcRange = Read-RawBytes $n $lo $len; Detach $p1
            $n = Attach $p2 $size -ReadOnly; $y = Blk $n $size; $dstRange = Read-RawBytes $n $lo $len; Detach $p2
            $first = [int][math]::Floor($lo / 1MB); $last = [int][math]::Floor(($lo + $len - 1) / 1MB)
            $outside = @(); $inside = 0
            for ($i = 0; $i -lt $x.Count; $i++) { if ($x[$i] -ne $y[$i]) { if ($i -ge $first -and $i -le $last) { $inside++ } else { $outside += $i } } }
            $note = "      raw compare: $inside differing MiB blocks inside the lost range (MiB $first..$last), $($outside.Count) outside"
            if ($outside.Count -gt 0) { $note += ", first outside: $(($outside | Select-Object -First 8) -join ', ')" }
            Log $note
            Check 'rescue clone: the lost range is not zeros on the source (the test is meaningful)' (-not [DdRaw]::IsZero($srcRange))
            Check 'rescue clone: the lost range is zeros in the copy' ([DdRaw]::IsZero($dstRange))
            Check 'rescue clone: everything outside the lost range is identical to the source, byte for byte' ($outside.Count -eq 0 -and $inside -ge 1)
        }
        $c2 = Join-Path $Dir 'dst2.vhd'; $g = Join-Path $Dir 'grow.vhd'; $c3 = Join-Path $Dir 'grow2.vhd'; $oth = Join-Path $Dir 'other.vhd'
        function Drop($p) { Detach $p; Remove-Item $p -Force -ErrorAction SilentlyContinue }
        Reset-Hooks

        # Where random.bin lies on the source disk: the bad range is 1 MiB, aligned to a MiB of the disk (so it is whole 64 KiB pieces of the
        # rescue passes and exactly one MiB block of the raw comparison), 4 to 5 MiB into the file.
        $ns = Attach $a -ReadOnly
        $sp = Get-Partition -DiskNumber $ns | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1
        $svol = @($sp.AccessPaths | Where-Object { $_ -like '\\?\Volume*' })[0]
        $sroot = if ($sp.DriveLetter) { "$($sp.DriveLetter):\" } else { $svol }
        $cluster = (Get-CimInstance Win32_Volume | Where-Object { $_.DeviceID -eq $svol }).BlockSize
        $ext = (fsutil file queryextents "$($sroot)random.bin") -join "`n"
        $badAt = -1; $lcn = -1; $clusters = 0; $fstart = 0
        if ($ext -match 'VCN:\s*0x([0-9a-fA-F]+)\s+[^:\s]+:\s*0x([0-9a-fA-F]+)\s+LCN:\s*0x([0-9a-fA-F]+)') {
            $clusters = [Convert]::ToInt64($Matches[2], 16); $lcn = [Convert]::ToInt64($Matches[3], 16)
            if ([long]$cluster * $clusters -ge 7MB) { $fstart = [long]$sp.Offset + $lcn * $cluster; $badAt = [long]([math]::Ceiling(($fstart + 4MB) / 1MB) * 1MB) }
        }
        Log "      random.bin: first extent at LCN $lcn, $clusters clusters of $cluster bytes, starts at disk offset $fstart; bad range at disk offset $badAt"
        $orig = [IO.File]::ReadAllBytes("$($sroot)random.bin")
        Detach $a
        Check 'rescue: the bad range lies inside random.bin' ($badAt -gt 0 -and $orig.Length -eq 30MB -and $badAt + 1MB -lt 512MB)
        if (-not ($badAt -gt 0 -and $orig.Length -eq 30MB)) { throw 'random.bin was not found as one extent of 7 MiB or more: the rescue section cannot go on' }
        [Array]::Clear($orig, [int]($badAt - $fstart), 1MB)
        $want2 = @{}; foreach ($k in $want.Keys) { $want2[$k] = $want[$k] }
        $sha = [Security.Cryptography.SHA256]::Create()
        $want2['random.bin'] = ([BitConverter]::ToString($sha.ComputeHash($orig))).Replace('-', '')

        # 3.1 disk -> disk with a bad range in a data area: exit code 3, zeros in the lost range, the rest identical
        ClearMaps; Reset-Hooks
        New-Vhd $b
        $ns = Attach $a -ReadOnly; $nd = Attach $b
        Set-Offline $nd 'target'        # no mounting of the new volume by Windows before the byte comparison
        Set-BadRange $badAt 1MB
        $c = RunLogged 'rescue1' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        $t1 = TextOf 'rescue1'
        Check 'rescue clone with a bad range: exit code 3' ($c -eq 3)
        Check 'rescue clone: "Finished with data loss" is printed, no OK line' ($t1.Contains('Finished with data loss') -and $t1 -notmatch '(?m)^OK ')
        $lost = if ($t1 -match '\((\d+) bytes\) in (\d+) areas') { [long]$Matches[1] } else { -1 }
        Log "      reported as not read: $lost bytes"
        Check 'rescue clone: the reported loss is 1 MiB (at most one 4 MiB chunk)' ($lost -ge 1MB -and $lost -le 4MB)
        Check 'rescue clone: sector 0 is the real protective MBR, the token is gone' ((Sector0Kind $nd) -eq 'protective-mbr')
        Check 'rescue clone: backup GPT at the end of the disk' (BackupGptOk $nd)
        Check 'rescue clone: the map of the losses is kept (status finished)' ((MapOf).Contains('status=finished'))
        Detach $b; Detach $a
        LostRangeOnly $a $b 1GB $badAt 1MB
        Inspect $b $want2 'rescue clone (random.bin with 1 MiB of zeros):'

        # 3.2 a straight clone for comparison, then the same clone stopped part-way and continued
        ClearMaps; Reset-Hooks
        New-Vhd $c2; New-Vhd $b
        $ns = Attach $a -ReadOnly; $nd = Attach $c2
        Set-Offline $nd 'target of the straight clone'
        Check 'straight clone (test build): exit 0' ((RunLogged 'rescue2-straight' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')) -eq 0)
        Detach $c2
        $nd = Attach $b
        Set-Offline $nd 'target of the stopped and continued clone'
        Set-BadRange $badAt 1MB; $env:DDUP_TEST_CANCEL_AT = "$(512MB)"
        $c = RunLogged 'rescue2a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        $mt = MapOf
        $tok = TokenOfMap $mt
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'stopped at 512 MiB: exit 1, progress saved' ($c -eq 1 -and $mt.Contains('status=stopped') -and (TextOf 'rescue2a').Contains('Progress is saved'))
        Check 'stopped: the target has no partition table and holds the token of this copy' ((Get-Disk -Number $nd).PartitionStyle -eq 'RAW' -and (Sector0Kind $nd) -eq "token:$tok")
        # the source disk is healthy again for the continuation (no fault hook): the damaged area is read now
        $c = RunLogged 'rescue2b' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        $t = TextOf 'rescue2b'
        # The source stays mounted (read-only) here: run 1 read its NTFS volume live (--no-vss) until rescue mode locked it, so the
        # resumed run must finish with exit 3 and the "copied partly in an earlier run, without protection" warning (T29-T31), and
        # with no lost area (the damaged area reads fine now).
        $across = $t -match 'Volume \S+ was copied partly in an earlier run of this copy, without protection' -or $t -match 'Volume \S+ was read in an earlier run of this copy without protection'
        $noLoss = $t -notmatch '\(\d+ bytes\) in \d+ areas'
        Check 'continued: exit 3 (volume read live in the earlier run), warned, really continued, nothing lost' ($c -eq 3 -and $across -and $noLoss -and $t.Contains('Resuming the interrupted copy') -and -not $t.Contains('cannot be resumed'))
        Check 'continued: protective MBR, backup GPT, map deleted' ((Sector0Kind $nd) -eq 'protective-mbr' -and (BackupGptOk $nd) -and (MapOf) -eq '')
        Detach $b; Detach $a
        Check 'continued: whole disk identical to the straight clone, backup GPT included' (SameRaw $c2 $b 1GB)
        Inspect $b $want 'continued clone:'
        Drop $c2

        # 3.3 the same with the partitions enlarged onto a 2 GB target (grow is on by default)
        ClearMaps; Reset-Hooks
        New-Vhd $c3 2048; New-Vhd $g 2048
        # The source disk is OFFLINE in this scenario and the next resume one: no mounted volume, so nothing is read live and the
        # resume has no unguarded volume to warn about (exit 0 as for a clean copy).
        $ns = Attach $a -ReadOnly; Set-Offline $ns 'source'
        Check 'grow: the source disk is offline (no volume to read live)' ((Get-Disk -Number $ns).IsOffline)
        $nd = Attach $c3 2GB; Set-Offline $nd 'target of the straight clone'
        Check 'straight clone to 2 GB (grow): exit 0' ((RunLogged 'rescue3-straight' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')) -eq 0)
        Detach $c3
        $nd = Attach $g 2GB; Set-Offline $nd 'target of the stopped and continued clone'
        Set-BadRange $badAt 1MB; $env:DDUP_TEST_CANCEL_AT = "$(512MB)"
        $c = RunLogged 'rescue3a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        $mt = MapOf
        $tok = TokenOfMap $mt
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'grow, stopped at 512 MiB: exit 1, token on the target, map has grow=yes' ($c -eq 1 -and (Sector0Kind $nd) -eq "token:$tok" -and $mt.Contains('grow=yes'))
        $c = RunLogged 'rescue3b' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        Check 'grow, continued: exit 0, really continued' ($c -eq 0 -and (TextOf 'rescue3b').Contains('Resuming the interrupted copy'))
        Check 'grow, continued: protective MBR, backup GPT at the end of the 2 GB disk' ((Sector0Kind $nd) -eq 'protective-mbr' -and (BackupGptOk $nd))
        Detach $g; Detach $a
        Check 'grow, continued: whole 2 GB disk identical to the straight clone with grow' (SameRaw $c3 $g 2GB)
        Drop $c3
        Inspect $g $want 'grow continued:' 2GB
        $ng = Attach $g 2GB
        Check 'grow continued: the data partition was enlarged' ((Get-Partition -DiskNumber $ng | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1).Size -gt 1.5GB)
        Detach $g
        Drop $g

        # 3.4 a target with a rescue token and no partition table, and a NEW ordinary clone that fails right after the target was opened
        ClearMaps; Reset-Hooks
        New-Vhd $b
        $ns = Attach $a -ReadOnly; $nd = Attach $b
        Set-BadRange $badAt 1MB; $env:DDUP_TEST_CANCEL_AT = "$(512MB)"
        $c = RunLogged 'rescue4a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        $mt = MapOf
        $tok = TokenOfMap $mt
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'open question: a stopped rescue copy to start from (exit 1, map, token)' ($c -eq 1 -and $mt.Contains('status=stopped') -and (Sector0Kind $nd) -eq "token:$tok")
        # Stand-ins for data of the earlier run at the end of the disk and in the middle: this script writes them onto its own raw VHD.
        $bufE = New-Object byte[] (1MB); $rnd.NextBytes($bufE)
        $bufM = New-Object byte[] (1MB); $rnd.NextBytes($bufM)
        $atEnd = [long](1GB - 1MB); $atMid = [long]600MB
        Wr $nd $atEnd $bufE
        Wr $nd $atMid $bufM
        $hEnd = [DdRaw]::Sha((Read-RawBytes $nd $atEnd 1MB)); $hMid = [DdRaw]::Sha((Read-RawBytes $nd $atMid 1MB))
        Check 'open question: the test data is on the target before the new clone' ($hEnd -eq [DdRaw]::Sha($bufE) -and $hMid -eq [DdRaw]::Sha($bufM))
        # The new, ordinary clone: its source fails at 8 MiB with error 5 (not a media error, no rescue): the job stops with an error.
        $env:DDUP_TEST_FAIL_READ = "$(8MB)"; $env:DDUP_TEST_FAIL_READ_CODE = '5'
        $c = RunLogged 'rescue4b' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        Check 'open question: the new clone stopped with an error (exit 1) after the target was opened' ($c -eq 1 -and (TextOf 'rescue4b').Contains('Target:'))
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'open question (a): the last MiB of the disk is untouched by the layout deletion and the zeroing of sector 0' ([DdRaw]::Sha((Read-RawBytes $nd $atEnd 1MB)) -eq $hEnd)
        Check 'open question (a): the MiB in the middle is untouched as well' ([DdRaw]::Sha((Read-RawBytes $nd $atMid 1MB)) -eq $hMid)
        Check 'open question (b): sector 0 is zeros, the old token is gone' ((Sector0Kind $nd) -eq 'zeros')
        Check 'open question (b): the old rescue map is deleted' ((MapOf) -eq '')
        $before = Blk $nd 1GB
        $c = RunLogged 'rescue4c' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        $t = TextOf 'rescue4c'
        $after = Blk $nd 1GB
        $same = $true; for ($i = 0; $i -lt $before.Count; $i++) { if ($before[$i] -ne $after[$i]) { $same = $false; break } }
        Check 'open question (b): --resume of the old copy is refused (exit 1, nothing to resume)' ($c -eq 1 -and $t.Contains('There is no interrupted copy'))
        Check 'open question (b): the refused --resume wrote nothing (whole disk unchanged)' $same
        Detach $b; Detach $a

        # 3.5 the target swapped for another VHD of the same size: the continuation is refused and writes nothing
        ClearMaps; Reset-Hooks
        New-Vhd $b
        # As in 3.3: the source disk is offline, so the continuation of the real target is a clean exit 0.
        $ns = Attach $a -ReadOnly; Set-Offline $ns 'source'; $nd = Attach $b
        Set-BadRange $badAt 1MB; $env:DDUP_TEST_CANCEL_AT = "$(512MB)"
        $c = RunLogged 'rescue5a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Reset-Hooks
        $mt = MapOf
        $tok = TokenOfMap $mt
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'swap: a stopped rescue copy to start from (exit 1, map, token)' ($c -eq 1 -and $mt.Contains('status=stopped') -and (Sector0Kind $nd) -eq "token:$tok")
        Detach $b
        New-Vhd $oth
        $no = Attach $oth
        $before = Blk $no 1GB
        $c = RunLogged 'rescue5b' @('clone', "disk:$ns", "disk:$no", '--yes', '--no-vss', '--resume')
        $t = TextOf 'rescue5b'
        $after = Blk $no 1GB
        $same = $true; for ($i = 0; $i -lt $before.Count; $i++) { if ($before[$i] -ne $after[$i]) { $same = $false; break } }
        Check 'swap: --resume to another VHD is refused (exit 1)' ($c -eq 1 -and ($t.Contains('cannot be resumed') -or $t.Contains('There is no interrupted copy')))
        Check 'swap: the other VHD was not written (whole disk unchanged, sector 0 still zeros)' ($same -and (Sector0Kind $no) -eq 'zeros')
        Detach $oth
        Drop $oth
        $nd = Attach $b
        $c = RunLogged 'rescue5c' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        Check 'swap: the real target still continues after the refusal (exit 0)' ($c -eq 0 -and (TextOf 'rescue5c').Contains('Resuming the interrupted copy'))
        Detach $b; Detach $a
        Reset-Hooks
    }
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    # Only the VHD files this script created are detached and deleted.
    foreach ($x in $script:created) { Detach $x; Remove-Item $x -Force -ErrorAction SilentlyContinue }
    Get-ChildItem Env: | Where-Object { $_.Name -like 'DDUP_TEST_*' } | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
    Remove-Item Env:\DISKDUPLICATOR_NO_STATS -ErrorAction SilentlyContinue
    Remove-Item $img -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
