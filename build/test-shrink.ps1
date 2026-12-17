# T-S01: smaller-target test. Needs administrator rights. Works only on VHD files it creates itself in -Dir.
# Source: 8 GB GPT disk laid out like a Windows disk: EFI (FAT32), MSR, C: (NTFS, about 7.3 GB, about 300 MB of files), recovery (NTFS).
# Flow: (1) a target below the data is refused; (2) a probe target of 1 GB is refused with "too small" and the program's own
# "at least N needed" line; (3) clone and restore to N + a little really shrink C: and move the recovery partition behind it;
# (4) a copy of the source with data near the end of C: is refused with an exact "shrink by at least n MB" advice; C: is shrunk
# in Windows by n MB and the clone then works; (5) an equal-size clone copies as before; (6, T-S03) C: is shrunk by 1 GB more in
# Windows, leaving an unallocated gap before the recovery partition, and cloned to a target that holds C: and the recovery
# partition but not the gap: success, files identical, recovery directly after C:, chkdsk clean.
# VHD space: 8 GB source + one target (at most about 7 GB) at a time + one image, below 20 GB.
# Exit code 2: not run as administrator (nothing was touched).
#   powershell -NoProfile -ExecutionPolicy Bypass -File build\test-shrink.ps1 -Dir <empty folder> -Exe <path to DiskDuplicator.exe>
# Results: <Dir>\shrink-test.log, one PASS/FAIL line per check and "FAILED: <n>" at the end.
param([string]$Dir, [string]$Exe)
$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host 'test-shrink.ps1 needs administrator rights (it creates and attaches VHD files): start PowerShell as administrator. Nothing was done.'
    exit 2
}
if (-not $Dir -or -not $Exe -or -not (Test-Path $Dir) -or -not (Test-Path $Exe)) {
    Write-Host 'usage: test-shrink.ps1 -Dir <existing empty folder> -Exe <path to DiskDuplicator.exe>'
    exit 2
}
$log = Join-Path $Dir 'shrink-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
function Run([string[]]$a) { $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
$a = Join-Path $Dir 'ssrc.vhd'; $b = Join-Path $Dir 'sdst.vhd'; $img = Join-Path $Dir 'shrink.ddup'
$Recovery = '{de94bbe4-06d1-4d40-a16a-bfd50179d6ac}'
$Basic = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
$SrcMB = 8192

function New-Vhd($p, $mb) {
    if (Test-Path $p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Remove-Item $p -Force }
    "create vdisk file=`"$p`" maximum=$mb type=expandable" | diskpart | Out-Null
    if (-not (Test-Path $p)) { throw "VHD not created: $p" }
}
# Attaches a VHD and returns its disk number, after making sure it really is our virtual disk of the expected size.
function Attach($p, $mb) {
    Mount-DiskImage -ImagePath $p | Out-Null
    Start-Sleep -Seconds 2
    $d = Get-DiskImage -ImagePath $p | Get-Disk
    if ($d.BusType -ne 'File Backed Virtual' -or $d.Size -ne ($mb * 1MB) -or $d.IsSystem -or $d.IsBoot) { throw "Disk $($d.Number) is not the test VHD" }
    if ($d.IsOffline) { Set-Disk -Number $d.Number -IsOffline $false }
    if ($d.IsReadOnly) { Set-Disk -Number $d.Number -IsReadOnly $false }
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
function HashOf($file) { (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
function Fill($root) {
    $rnd = New-Object Random 17
    New-Item -ItemType Directory "$root\docs" | Out-Null
    for ($i = 0; $i -lt 6; $i++) { $buf = New-Object byte[] (40MB); $rnd.NextBytes($buf); [IO.File]::WriteAllBytes("$root\random$i.bin", $buf) }
    1..300 | ForEach-Object { Set-Content "$root\docs\file$_.txt" ("line $_ " * (40 * $_)) }
}
function LogText($f) { if (Test-Path $f) { [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) } else { '' } }
# "at least 1,23 GB needed" / "by at least 512 MB": a size of the size line or message in MB.
function MBOf($text, $re) {
    $m = [regex]::Match($text, $re)
    if (-not $m.Success) { return -1 }
    $v = [double]::Parse($m.Groups[1].Value.Replace(',', '.').Replace(' ', ''), [Globalization.CultureInfo]::InvariantCulture)
    if ($m.Groups[2].Value -eq 'GB') { $v *= 1024 }
    [long][math]::Ceiling($v)
}
function Keep($name, $f) { Get-Content $f -Encoding utf8 -ErrorAction SilentlyContinue | ForEach-Object { Log "      $_" } }

# Mounts the target alone and checks it: four partitions in the old order and types, C: smaller than on the source and its file
# system filling it, every file identical, chkdsk /scan clean, the recovery partition directly after C:, same size and content.
function Inspect($name, $want, $src, $mb, $strict = $true) {
    $n = Attach $b $mb
    Update-Disk -Number $n -ErrorAction SilentlyContinue
    $d = Get-Disk -Number $n
    $parts = @(Get-Partition -DiskNumber $n | Sort-Object Offset)
    Check "$name four partitions" ($parts.Count -eq 4)
    Check "$name disk identifier kept" ($d.Guid -eq $src.Guid)
    $data = $parts | Where-Object { $_.GptType -eq $Basic } | Select-Object -First 1
    $tail = $parts | Where-Object { $_.GptType -eq $Recovery } | Select-Object -First 1
    if ($null -eq $data -or $null -eq $tail) { Check "$name data and recovery partitions found" $false; Detach $b; return }
    Log "      C: $([math]::Round($data.Size / 1MB)) MB at $($data.Offset), recovery $([math]::Round($tail.Size / 1MB)) MB at $($tail.Offset)"
    Check "$name EFI and MSR unchanged" ($parts[0].Offset -eq $src.EfiOffset -and $parts[0].Size -eq $src.EfiSize -and $parts[1].Offset -eq $src.MsrOffset -and $parts[1].Size -eq $src.MsrSize)
    Check "$name C: starts where it did and is smaller" ($data.Offset -eq $src.DataOffset -and (($data.Size -lt $src.DataSize) -or (-not $strict -and $data.Size -le $src.DataSize)))
    Check "$name recovery partition directly after C:, same size, inside the disk" ($tail.Offset -eq $data.Offset + $data.Size -and $tail.Size -eq $src.TailSize -and $tail.Offset + $tail.Size -le $mb * 1MB - 33 * 512)
    if (-not $data.DriveLetter) { $data | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $data = Get-Partition -DiskNumber $n -PartitionNumber $data.PartitionNumber }
    $vol = Get-Volume -DriveLetter $data.DriveLetter
    Check "$name file system fills C: ($([math]::Round($vol.Size / 1MB)) MB)" ($data.Size - $vol.Size -lt 4MB -and $vol.Size -le $data.Size)
    $got = Hashes "$($data.DriveLetter):\"
    Check "$name files identical ($($got.Count) files)" (Same $want $got)
    cmd /c "chkdsk $($data.DriveLetter): /scan > `"$Dir\chkdsk.txt`" 2>&1"
    $ck = $LASTEXITCODE
    Get-Content "$Dir\chkdsk.txt" -ErrorAction SilentlyContinue | ForEach-Object { Log "      $_" }
    Check "$name chkdsk /scan clean (exit $ck)" ($ck -eq 0)
    # the space of the volume is usable: a file of most of its free space
    $free = (Get-Volume -DriveLetter $data.DriveLetter).SizeRemaining
    $bigMB = [math]::Max(1, [math]::Floor($free / 1MB) - 64)
    $fs = [IO.File]::Create("$($data.DriveLetter):\big.bin")
    try { $buf = New-Object byte[] (1MB); for ($i = 0; $i -lt $bigMB; $i++) { $fs.Write($buf, 0, $buf.Length) } } finally { $fs.Dispose() }
    Check "$name free space of C: writable ($bigMB MB)" ((Get-Item "$($data.DriveLetter):\big.bin").Length -eq $bigMB * 1MB)
    # A recovery partition gets no drive letter, so it is turned into a plain one to read its file. The VHD is thrown away afterwards.
    $h = ''
    try {
        Set-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber -GptType $Basic
        Start-Sleep 2
        $t2 = Get-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber
        if (-not $t2.DriveLetter) { $t2 | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $t2 = Get-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber }
        $h = HashOf "$($t2.DriveLetter):\winre.bin"
        cmd /c "chkdsk $($t2.DriveLetter): /scan > `"$Dir\chkdsk2.txt`" 2>&1"
        Check "$name moved recovery volume: chkdsk /scan clean (exit $LASTEXITCODE)" ($LASTEXITCODE -eq 0)
    } catch { Log "      $($_.Exception.Message)" }
    Check "$name recovery partition content intact" ($h -eq $src.TailHash)
    Detach $b
}

try {
    # ---------- source: [EFI FAT32] [MSR] [C: NTFS] [recovery NTFS] ----------
    New-Vhd $a $SrcMB
    $ns = Attach $a $SrcMB
    Initialize-Disk -Number $ns -PartitionStyle GPT
    Get-Partition -DiskNumber $ns -ErrorAction SilentlyContinue | Remove-Partition -Confirm:$false -ErrorAction SilentlyContinue      # the MSR Windows may add
    $efi = New-Partition -DiskNumber $ns -Size 100MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
    Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel EFI -Confirm:$false | Out-Null
    $msr = New-Partition -DiskNumber $ns -Size 16MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
    $part = New-Partition -DiskNumber $ns -Size ($SrcMB * 1MB - 100MB - 16MB - 600MB - 3MB) -AssignDriveLetter
    Format-Volume -DriveLetter $part.DriveLetter -FileSystem NTFS -NewFileSystemLabel DDSRC -Confirm:$false | Out-Null
    Fill "$($part.DriveLetter):"
    $want = Hashes "$($part.DriveLetter):\"
    $tail = New-Partition -DiskNumber $ns -UseMaximumSize -AssignDriveLetter
    Format-Volume -DriveLetter $tail.DriveLetter -FileSystem NTFS -NewFileSystemLabel RECOVERY -Confirm:$false | Out-Null
    $tb = New-Object byte[] (20MB); (New-Object Random 5).NextBytes($tb)
    [IO.File]::WriteAllBytes("$($tail.DriveLetter):\winre.bin", $tb)
    $tailHash = HashOf "$($tail.DriveLetter):\winre.bin"
    $tail | Remove-PartitionAccessPath -AccessPath "$($tail.DriveLetter):\"
    Set-Partition -DiskNumber $ns -PartitionNumber $tail.PartitionNumber -GptType $Recovery
    Start-Sleep 2
    $tail = Get-Partition -DiskNumber $ns -PartitionNumber $tail.PartitionNumber
    $src = @{ Guid = (Get-Disk -Number $ns).Guid; EfiOffset = $efi.Offset; EfiSize = $efi.Size; MsrOffset = $msr.Offset; MsrSize = $msr.Size
              DataOffset = $part.Offset; DataSize = (Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).Size
              TailHash = $tailHash; TailSize = $tail.Size; TailOffset = $tail.Offset }
    Log "source: disk $ns, $(@(Get-Partition -DiskNumber $ns).Count) partitions, $($want.Count) files, C: $([math]::Round($src.DataSize / 1MB)) MB"

    # ---------- target below the data: refused, nothing written ----------
    New-Vhd $b 256; $nd = Attach $b 256
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--lang', 'en', '--log', "`"$Dir\s0.log`"")
    Keep 's0' "$Dir\s0.log"
    Check 'clone to a disk smaller than the data: refused with data and target size' (($r -ne 0) -and (LogText "$Dir\s0.log").Contains('The data does not fit'))
    Detach $b

    # ---------- probe: 1 GB is above the data but below the minimum: refused, the program names the size it needs ----------
    $probeMB = 1024
    New-Vhd $b $probeMB; $nd = Attach $b $probeMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--lang', 'en', '--log', "`"$Dir\s1.log`"")
    Keep 's1' "$Dir\s1.log"
    $t1 = LogText "$Dir\s1.log"
    Detach $b
    $needMB = MBOf $t1 'at least ([\d,.]+) (MB|GB) needed on the target disk'
    Check "probe $probeMB MB: refused, size line names a size above the target ($needMB MB)" (($r -ne 0) -and $needMB -gt $probeMB)
    Check 'probe: the message says the target is too small and names the size, not a partition' (($t1.Contains('is too small')) -and -not $t1.Contains('cannot be made smaller'))
    # the size line is rounded to 0.1 GB: take a little more; whole 16 MB
    $tMB = [int]([math]::Ceiling(($needMB + 160) / 16) * 16)
    if ($needMB -lt 0 -or $tMB -gt $SrcMB - 512) { throw "unusable minimum from the size line: $needMB MB" }
    Log "      target for the shrink tests: $tMB MB (program minimum $needMB MB)"

    # ---------- clone to the smallest target the program names, plus a little ----------
    New-Vhd $b $tMB; $nd = Attach $b $tMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s2.log`"")
    Keep 's2' "$Dir\s2.log"
    $t1 = LogText "$Dir\s2.log"
    Check "clone to a smaller disk ($tMB MB of $SrcMB MB)" ($r -eq 0)
    Check 'clone: size line shown' ($t1 -match 'Data [\d,. ]+ (MB|GB) . at least [\d,. ]+ (MB|GB) needed on the target disk')
    Check 'clone: the volume will be smaller (said in the log)' ($t1.Contains('will be smaller on the target disk'))
    Check 'clone: write verified' ($t1.Contains('Write verified:'))
    Detach $b; Detach $a
    Inspect 'clone:' $want $src $tMB

    # ---------- restore of an image to a smaller disk ----------
    $ns = Attach $a $SrcMB
    Check 'backup to image' ((Run @('backup', "disk:$ns", "`"$img`"", '--password', 'shrink-test', '--lang', 'en', '--log', "`"$Dir\s3.log`"")) -eq 0)
    Detach $a
    New-Vhd $b $tMB; $nd = Attach $b $tMB
    $r = Run @('restore', "`"$img`"", "disk:$nd", '--password', 'shrink-test', '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s4.log`"")
    Keep 's4' "$Dir\s4.log"
    $t4 = LogText "$Dir\s4.log"
    Check "restore to a smaller disk ($tMB MB)" ($r -eq 0)
    Check 'restore: write verified' ($t4.Contains('Write verified:'))
    Detach $b
    Inspect 'restore:' $want $src $tMB
    Remove-Item $img -Force

    # ---------- a target as big as the source: the copy of today ----------
    $ns = Attach $a $SrcMB
    New-Vhd $b $SrcMB; $nd = Attach $b $SrcMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s5.log`"")
    Keep 's5' "$Dir\s5.log"
    Check 'equal disk: copied, nothing shrunk' (($r -eq 0) -and -not (LogText "$Dir\s5.log").Contains('will be smaller'))
    Detach $b; Detach $a

    # ---------- data close to the end of C: ----------
    # A big placeholder file is created (fsutil allocates it without writing), a small file lands behind it, the placeholder is
    # deleted: C: is nearly empty, but its last used cluster lies about 5 GB into the volume.
    $ns = Attach $a $SrcMB
    $dl = (Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).DriveLetter
    if (-not $dl) { throw 'C: of the source has no drive letter' }
    cmd /c "fsutil file createnew $($dl):\pad.bin 5000000000" | Out-Null
    $tb2 = New-Object byte[] (20MB); (New-Object Random 9).NextBytes($tb2)
    [IO.File]::WriteAllBytes("$($dl):\late.bin", $tb2)
    Remove-Item "$($dl):\pad.bin" -Force
    $want = Hashes "$($dl):\"
    $probeMB = 1024
    New-Vhd $b $probeMB; $nd = Attach $b $probeMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--lang', 'en', '--log', "`"$Dir\s6.log`"")
    Keep 's6' "$Dir\s6.log"
    $needMB = MBOf (LogText "$Dir\s6.log") 'at least ([\d,.]+) (MB|GB) needed on the target disk'
    Detach $b
    Check "late data: probe refused, minimum named ($needMB MB)" (($r -ne 0) -and $needMB -gt 3072)
    $t2MB = [int]([math]::Floor(($needMB - 1024) / 16) * 16)
    New-Vhd $b $t2MB; $nd = Attach $b $t2MB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s7.log`"")
    Keep 's7' "$Dir\s7.log"
    $t7 = LogText "$Dir\s7.log"
    $n = MBOf $t7 'by at least (\d+) MB'
    Detach $b
    Check "data close to the end of C: ($t2MB MB target): refused with an exact positive size ($n MB) to shrink by" (($r -ne 0) -and $n -gt 0 -and $t7.Contains('Shrink volume') -and -not $t7.Contains('cannot be made smaller'))
    if ($n -gt 0) {
        $p = Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber
        Resize-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber -Size ($p.Size - [long]$n * 1MB)
        Start-Sleep 2
        $src.DataSize = (Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).Size
        Log "      C: shrunk in Windows by $n MB to $([math]::Round($src.DataSize / 1MB)) MB"
        New-Vhd $b $t2MB; $nd = Attach $b $t2MB
        $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s8.log`"")
        Keep 's8' "$Dir\s8.log"
        Check "after shrinking C: by $n MB the clone to $t2MB MB works" (($r -eq 0) -and (LogText "$Dir\s8.log").Contains('Write verified:'))
        Detach $b; Detach $a
        Inspect 'late data:' $want $src $t2MB $false
    }
    else { Detach $a }

    # ---------- T-S03: an unallocated gap between C: and the recovery partition ----------
    # C: is shrunk by 1 GB in Windows: 1 GB of unallocated space (with whatever C: held there) lies before the recovery partition.
    # The target holds C: as it is and the recovery partition right behind it, a little more, so the gap of the source reaches
    # past the target's end: it must not be copied. Nothing shrinks; the recovery partition moves down behind C:.
    $ns = Attach $a $SrcMB
    $p = Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber
    Resize-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber -Size ($p.Size - 1GB)
    Start-Sleep 2
    $p = Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber
    $src.DataSize = $p.Size
    $tl = Get-Partition -DiskNumber $ns | Where-Object { $_.GptType -eq $Recovery } | Select-Object -First 1
    $dl = $p.DriveLetter
    if (-not $dl) { $p | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $dl = (Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).DriveLetter }
    $want = Hashes "$($dl):\"
    $gapMB = [math]::Round(($tl.Offset - ($p.Offset + $p.Size)) / 1MB)
    $t3MB = [int]([math]::Ceiling((($p.Offset + $p.Size + $tl.Size) / 1MB + 16) / 16) * 16)
    Log "      C: shrunk in Windows by 1 GB to $([math]::Round($src.DataSize / 1MB)) MB; gap of $gapMB MB before the recovery partition at $($tl.Offset); target $t3MB MB"
    if ($gapMB -lt 1000 -or $t3MB * 1MB -ge $tl.Offset + $tl.Size) { throw "the gap case is not set up: gap $gapMB MB, target $t3MB MB" }
    New-Vhd $b $t3MB; $nd = Attach $b $t3MB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\s9.log`"")
    Keep 's9' "$Dir\s9.log"
    Check "gap before the recovery partition: clone to $t3MB MB works, write verified" (($r -eq 0) -and (LogText "$Dir\s9.log").Contains('Write verified:'))
    Detach $b; Detach $a
    Inspect 'gap:' $want $src $t3MB $false
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    Detach $a; Detach $b
    Remove-Item $a, $b, $img -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
