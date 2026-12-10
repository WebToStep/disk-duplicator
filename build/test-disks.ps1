# Real-disk test. Needs administrator rights. Works only on VHD files it creates itself in -Dir.
# -Rescue (with -Exe pointing to the test build, DiskDuplicator.test.exe): also the rescue-copy section at the end.
param([string]$Dir, [string]$Exe, [switch]$Rescue)
$ErrorActionPreference = 'Stop'
$log = Join-Path $Dir 'disk-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
$script:extra = @()
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
function Run([string[]]$a) { $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
$a = Join-Path $Dir 'src.vhd'; $b = Join-Path $Dir 'dst.vhd'; $img = Join-Path $Dir 'vhd.ddup'

function New-Vhd($p, $mb = 1024) {
    if (Test-Path $p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Remove-Item $p -Force }
    "create vdisk file=`"$p`" maximum=$mb type=expandable" | diskpart | Out-Null
    if (-not (Test-Path $p)) { throw "VHD not created: $p" }
}
# Attaches a VHD and returns its disk number, after making sure it really is our virtual disk of the given size.
function Attach($p, $size = 1GB, [switch]$ReadOnly) {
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
        # --- 3. rescue copy (test build only: simulated faults on the source disk) ---
        # The source VHD is attached read-only from here on: Windows cannot write to its volume, so the change markers of the
        # source stay the same between a stopped run and its continuation. --no-vss: no snapshot of a read-only volume.
        $exeText = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($Exe)).Replace([string][char]0, '')
        Check 'rescue: -Exe is a test build (has the fault hooks)' ($exeText.Contains('DDUP_TEST_BAD') -and $exeText.Contains('DDUP_TEST_CANCEL'))
        Add-Type -TypeDefinition @'
using System; using System.IO; using System.Runtime.InteropServices; using System.Security.Cryptography; using Microsoft.Win32.SafeHandles;
public static class DdRaw {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    // Read-only handle on a disk this script attached (callers pass only numbers returned by Attach).
    static FileStream Open(int disk) {
        SafeFileHandle h = CreateFileW(@"\\.\PhysicalDrive" + disk, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException("cannot open disk " + disk + ": error " + Marshal.GetLastWin32Error());
        return new FileStream(h, FileAccess.Read, 1);
    }
    public static byte[] Read(int disk, long offset, int length) {
        using (FileStream f = Open(disk)) {
            f.Position = offset;
            byte[] b = new byte[length]; int n = 0;
            while (n < length) { int k = f.Read(b, n, length - n); if (k <= 0) break; n += k; }
            return b;
        }
    }
    public static string[] Blocks(int disk, long size) {
        string[] r = new string[(int)(size >> 20)];
        byte[] b = new byte[1 << 20];
        using (FileStream f = Open(disk))
        using (SHA256 s = SHA256.Create())
            for (int i = 0; i < r.Length; i++) {
                int n = 0;
                while (n < b.Length) { int k = f.Read(b, n, b.Length - n); if (k <= 0) break; n += k; }
                r[i] = BitConverter.ToString(s.ComputeHash(b, 0, n));
            }
        return r;
    }
}
'@
        function Ascii($bytes, $at, $n) { [Text.Encoding]::ASCII.GetString($bytes, $at, $n) }
        function Sector0Kind($n) {
            $s = [DdRaw]::Read($n, 0, 512)
            if ((Ascii $s 0 28) -eq 'DDUP RESCUE COPY IN PROGRESS') { return 'token:' + (Ascii $s 64 64) }
            if ($s[510] -eq 0x55 -and $s[511] -eq 0xAA -and $s[450] -eq 0xEE) { return 'protective-mbr' }
            'other'
        }
        function BackupGptOk($n) { $d = Get-Disk -Number $n; (Ascii ([DdRaw]::Read($n, $d.Size - 512, 512)) 0 8) -eq 'EFI PART' }
        function MapOf($dir) { $m = @(Get-ChildItem $dir -Filter 'rescue-*.map' -File -ErrorAction SilentlyContinue); if ($m.Count -eq 1) { [IO.File]::ReadAllText($m[0].FullName) } else { '' } }
        function RunLogged($name, [string[]]$a) { $c = Run ($a + @('--lang', 'en', '--log', "`"$Dir\$name.log`"")); Get-Content "$Dir\$name.log" -Encoding utf8 -ErrorAction SilentlyContinue | ForEach-Object { Log "      $_" }; $c }
        function TextOf($name) { if (Test-Path "$Dir\$name.log") { Get-Content "$Dir\$name.log" -Raw -Encoding utf8 } else { '' } }
        # Whole-disk comparison of two targets, each attached read-only alone; the first differing MiB blocks are logged.
        function SameRaw($p1, $p2, $size) {
            $n = Attach $p1 $size -ReadOnly; $x = [DdRaw]::Blocks($n, $size); Detach $p1
            $n = Attach $p2 $size -ReadOnly; $y = [DdRaw]::Blocks($n, $size); Detach $p2
            $diff = @(); for ($i = 0; $i -lt $x.Count; $i++) { if ($x[$i] -ne $y[$i]) { $diff += $i } }
            if ($diff.Count -gt 0) { Log "      raw content differs in $($diff.Count) MiB blocks, first at MiB: $(($diff | Select-Object -First 8) -join ', ')" }
            $diff.Count -eq 0
        }
        $c2 = Join-Path $Dir 'dst2.vhd'; $g = Join-Path $Dir 'grow.vhd'
        $script:extra = @($c2, $g)

        # Where random.bin lies on the source disk: the bad range is 1 MiB at 4 MiB into the file.
        $ns = Attach $a -ReadOnly
        $sp = Get-Partition -DiskNumber $ns | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1
        $svol = @($sp.AccessPaths | Where-Object { $_ -like '\\?\Volume*' })[0]
        $sroot = if ($sp.DriveLetter) { "$($sp.DriveLetter):\" } else { $svol }
        $cluster = (Get-CimInstance Win32_Volume | Where-Object { $_.DeviceID -eq $svol }).BlockSize
        $ext = (fsutil file queryextents "$($sroot)random.bin") -join "`n"
        $badAt = -1; $lcn = -1; $clusters = 0
        if ($ext -match 'VCN:\s*0x([0-9a-fA-F]+)\s+Clusters:\s*0x([0-9a-fA-F]+)\s+LCN:\s*0x([0-9a-fA-F]+)') {
            $clusters = [Convert]::ToInt64($Matches[2], 16); $lcn = [Convert]::ToInt64($Matches[3], 16)
            if ([long]$cluster * $clusters -ge 5MB) { $badAt = $sp.Offset + $lcn * $cluster + 4MB }
        }
        Log "      random.bin: first extent at LCN $lcn, $clusters clusters of $cluster bytes; bad range at disk offset $badAt"
        $orig = [IO.File]::ReadAllBytes("$($sroot)random.bin")
        Detach $a
        Check 'rescue: the bad range lies inside random.bin' ($badAt -gt 0 -and $orig.Length -eq 30MB)
        [Array]::Clear($orig, 4MB, 1MB)
        $want2 = @{}; foreach ($k in $want.Keys) { $want2[$k] = $want[$k] }
        $sha = [Security.Cryptography.SHA256]::Create()
        $want2['random.bin'] = ([BitConverter]::ToString($sha.ComputeHash($orig))).Replace('-', '')

        # 3.1 disk -> disk with a bad range in a data area
        $env:DDUP_TEST_LOGDIR = "$Dir\rescue1"
        New-Vhd $b
        $ns = Attach $a -ReadOnly; $nd = Attach $b
        $env:DDUP_TEST_BAD = "${badAt}:1048576"
        $c = RunLogged 'rescue1' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Remove-Item Env:\DDUP_TEST_BAD
        $t1 = TextOf 'rescue1'
        Check 'rescue clone with a bad range: exit 3' ($c -eq 3)
        Check 'rescue clone: exactly the bad MiB reported unreadable' ($t1 -match '\(1048576 bytes\) in 1 areas' -and $t1.Contains("offset $badAt,"))
        Check 'rescue clone: sector 0 is the real protective MBR, the token is gone' ((Sector0Kind $nd) -eq 'protective-mbr')
        Check 'rescue clone: backup GPT at the end of the disk' (BackupGptOk $nd)
        Check 'rescue clone: the map of the losses is kept (status finished)' ((MapOf "$Dir\rescue1").Contains('status=finished'))
        Detach $b; Detach $a
        Inspect $b $want2 'rescue clone (random.bin with 1 MiB of zeros):'

        # 3.2 a straight clone for comparison, then the same clone cancelled at 50% and continued
        $env:DDUP_TEST_LOGDIR = "$Dir\rescue2"
        New-Vhd $c2; New-Vhd $b
        $ns = Attach $a -ReadOnly; $nd = Attach $c2
        Check 'straight clone (test build): exit 0' ((RunLogged 'rescue2-straight' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')) -eq 0)
        Detach $c2
        $nd = Attach $b
        $env:DDUP_TEST_CANCEL = "$(512MB)"
        $c = RunLogged 'rescue2a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Remove-Item Env:\DDUP_TEST_CANCEL
        $mt = MapOf "$Dir\rescue2"
        $tok = if ($mt -match 'target-token=([0-9a-f]{64})') { $Matches[1] } else { 'none' }
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'cancelled at 50%: exit 1, progress saved' ($c -eq 1 -and $mt.Contains('status=stopped') -and (TextOf 'rescue2a').Contains('To continue later'))
        Check 'cancelled: the target has no partition table and holds this copy''s token' ((Get-Disk -Number $nd).PartitionStyle -eq 'RAW' -and (Sector0Kind $nd) -eq "token:$tok")
        $c = RunLogged 'rescue2b' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        Check 'continued: exit 0, really continued' ($c -eq 0 -and (TextOf 'rescue2b').Contains('Continuing an unfinished copy') -and -not (TextOf 'rescue2b').Contains('cannot be continued'))
        Check 'continued: protective MBR, backup GPT, map deleted' ((Sector0Kind $nd) -eq 'protective-mbr' -and (BackupGptOk $nd) -and (MapOf "$Dir\rescue2") -eq '')
        Detach $b; Detach $a
        Check 'continued: whole disk identical to the straight clone' (SameRaw $c2 $b 1GB)
        Inspect $b $want 'continued clone:'

        # 3.3 the same with the partition enlarged onto a 2 GB target
        $env:DDUP_TEST_LOGDIR = "$Dir\rescue3"
        New-Vhd $g 2048
        $ns = Attach $a -ReadOnly; $nd = Attach $g 2GB
        $env:DDUP_TEST_CANCEL = "$(512MB)"
        $c = RunLogged 'rescue3a' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss')
        Remove-Item Env:\DDUP_TEST_CANCEL
        $mt = MapOf "$Dir\rescue3"
        $tok = if ($mt -match 'target-token=([0-9a-f]{64})') { $Matches[1] } else { 'none' }
        Update-Disk -Number $nd -ErrorAction SilentlyContinue
        Check 'grow, cancelled at 50%: exit 1, token on the target, map has grow=yes' ($c -eq 1 -and (Sector0Kind $nd) -eq "token:$tok" -and $mt.Contains('grow=yes'))
        $c = RunLogged 'rescue3b' @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-vss', '--resume')
        Check 'grow, continued: exit 0, really continued' ($c -eq 0 -and (TextOf 'rescue3b').Contains('Continuing an unfinished copy'))
        Check 'grow, continued: protective MBR, backup GPT at the end of the 2 GB disk' ((Sector0Kind $nd) -eq 'protective-mbr' -and (BackupGptOk $nd))
        Detach $g; Detach $a
        Inspect $g $want 'grow continued:' 2GB
        $ng = Attach $g 2GB
        Check 'grow continued: the partition was enlarged' ((Get-Partition -DiskNumber $ng | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1).Size -gt 1.5GB)
        Detach $g
        Remove-Item Env:\DDUP_TEST_LOGDIR
    }
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    Detach $a; Detach $b
    foreach ($x in $script:extra) { Detach $x; Remove-Item $x -Force -ErrorAction SilentlyContinue }
    foreach ($v in 'DDUP_TEST_BAD', 'DDUP_TEST_CANCEL', 'DDUP_TEST_LOGDIR') { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    Remove-Item $a, $b, $img -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
