# Larger-target test. Needs administrator rights. Works only on VHD files it creates itself in -Dir.
# Source: 1 GB disk laid out like a Windows disk (data partition followed by a recovery partition). Target: 3 GB.
param([string]$Dir, [string]$Exe)
$ErrorActionPreference = 'Stop'
$log = Join-Path $Dir 'grow-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
function Run([string[]]$a) { $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
$a = Join-Path $Dir 'gsrc.vhd'; $b = Join-Path $Dir 'gdst.vhd'; $img = Join-Path $Dir 'grow.ddup'
$Recovery = '{de94bbe4-06d1-4d40-a16a-bfd50179d6ac}'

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
    $rnd = New-Object Random 11
    New-Item -ItemType Directory "$root\docs" | Out-Null
    $buf = New-Object byte[] (40MB); $rnd.NextBytes($buf); [IO.File]::WriteAllBytes("$root\random.bin", $buf)
    1..150 | ForEach-Object { Set-Content "$root\docs\file$_.txt" ("line $_ " * (40 * $_)) }
}
# Mounts the target alone and checks its layout. $grown: the data partition must fill the disk; otherwise keep its size.
# $mb: target size; $minData: a grown data partition (and a moved recovery partition) starts beyond / is larger than this;
# $bigMB: size of the file that proves the new space is usable; $tailShift: exact expected move of the recovery partition.
function Inspect($name, $want, $src, $grown, $mb = 3072, $minData = 2800MB, $bigMB = 1200, $tailShift = $null) {
    $n = Attach $b $mb
    Update-Disk -Number $n -ErrorAction SilentlyContinue
    $d = Get-Disk -Number $n
    if ($d.IsOffline) { Set-Disk -Number $n -IsOffline $false }
    if ($d.IsReadOnly) { Set-Disk -Number $n -IsReadOnly $false }
    $d = Get-Disk -Number $n
    $parts = @(Get-Partition -DiskNumber $n)
    $data = $parts | Where-Object { $_.Type -eq 'Basic' -or $_.Type -eq 'IFS' } | Select-Object -First 1
    Check "$name partition table valid, $($parts.Count) partitions" ($null -ne $data -and $parts.Count -eq $src.Count)
    if ($null -eq $data) { Detach $b; return }
    Log "      data partition $([math]::Round($data.Size / 1MB)) MB, largest free extent $([math]::Round($d.LargestFreeExtent / 1MB)) MB"
    if ($src.Guid) { Check "$name disk identifier kept" ($d.Guid -eq $src.Guid) }
    else { Check "$name disk signature kept" ($d.Signature -eq $src.Signature) }
    if ($grown) {
        Check "$name data partition takes the disk" ($data.Size -gt $minData -and $d.LargestFreeExtent -lt 8MB)
    } else {
        Check "$name data partition keeps its size" ($data.Size -eq $src.DataSize)
        Check "$name the rest is unallocated" ($d.LargestFreeExtent -gt 2000MB)
    }
    if (-not $data.DriveLetter) { $data | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $data = Get-Partition -DiskNumber $n -PartitionNumber $data.PartitionNumber }
    $vol = Get-Volume -DriveLetter $data.DriveLetter
    Check "$name file system fills the partition ($([math]::Round($vol.Size / 1MB)) MB)" ($data.Size - $vol.Size -lt 4MB -and $vol.Size -le $data.Size)
    $got = Hashes "$($data.DriveLetter):\"
    Check "$name files identical ($($got.Count) files)" (Same $want $got)
    cmd /c "chkdsk $($data.DriveLetter): > `"$Dir\chkdsk.txt`" 2>&1"
    Check "$name chkdsk clean (exit $LASTEXITCODE)" ($LASTEXITCODE -eq 0)
    if ($grown) {
        # the new space is really usable
        $fs = [IO.File]::Create("$($data.DriveLetter):\big.bin")
        try {
            $buf = New-Object byte[] (16 * 1MB)
            for ($i = 0; $i -lt [math]::Floor($bigMB / 16); $i++) { $fs.Write($buf, 0, $buf.Length) }
            if ($bigMB % 16 -gt 0) { $fs.Write($buf, 0, ($bigMB % 16) * 1MB) }
        } finally { $fs.Dispose() }
        Check "$name new space is writable" ((Get-Item "$($data.DriveLetter):\big.bin").Length -eq $bigMB * 1MB)
    }
    if ($src.TailHash) {
        $tail = $parts | Where-Object { $_.GptType -eq $Recovery }
        Check "$name recovery partition follows the data partition" ($null -ne $tail -and $tail.Offset -ge $data.Offset + $data.Size -and $tail.Size -eq $src.TailSize)
        if ($grown) { Check "$name recovery partition moved to the end" ($null -ne $tail -and $tail.Offset -gt $minData) }
        else { Check "$name recovery partition not moved" ($tail.Offset -eq $src.TailOffset) }
        if ($null -ne $tailShift) {
            Check "$name recovery partition moved by $tailShift bytes" ($null -ne $tail -and $tail.Offset -eq $src.TailOffset + $tailShift)
            Check "$name recovery partition directly after the data partition" ($null -ne $tail -and $tail.Offset -eq $data.Offset + $data.Size)
        }
        # A recovery partition gets no drive letter, so it is turned into a plain one to read its file. The VHD is thrown away afterwards.
        $h = ''
        try {
            Set-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber -GptType '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
            Start-Sleep 2
            $t2 = Get-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber
            if (-not $t2.DriveLetter) { $t2 | Add-PartitionAccessPath -AssignDriveLetter; Start-Sleep 2; $t2 = Get-Partition -DiskNumber $n -PartitionNumber $tail.PartitionNumber }
            $h = HashOf "$($t2.DriveLetter):\tail.bin"
        } catch { Log "      $($_.Exception.Message)" }
        Check "$name recovery partition content intact" ($h -eq $src.TailHash)
    }
    Detach $b
}

try {
    # ---------- GPT: [MSR] [data NTFS] [recovery NTFS] ----------
    New-Vhd $a 1024
    $ns = Attach $a 1024
    Initialize-Disk -Number $ns -PartitionStyle GPT
    $part = New-Partition -DiskNumber $ns -Size 800MB -AssignDriveLetter
    Format-Volume -DriveLetter $part.DriveLetter -FileSystem NTFS -NewFileSystemLabel DDSRC -Confirm:$false | Out-Null
    Fill "$($part.DriveLetter):"
    $want = Hashes "$($part.DriveLetter):\"
    $tail = New-Partition -DiskNumber $ns -Size 100MB -AssignDriveLetter
    Format-Volume -DriveLetter $tail.DriveLetter -FileSystem NTFS -NewFileSystemLabel TAIL -Confirm:$false | Out-Null
    $tb = New-Object byte[] (5MB); (New-Object Random 5).NextBytes($tb)
    [IO.File]::WriteAllBytes("$($tail.DriveLetter):\tail.bin", $tb)
    $tailHash = HashOf "$($tail.DriveLetter):\tail.bin"
    $tail | Remove-PartitionAccessPath -AccessPath "$($tail.DriveLetter):\"
    Set-Partition -DiskNumber $ns -PartitionNumber $tail.PartitionNumber -GptType $Recovery
    Start-Sleep 2
    $tail = Get-Partition -DiskNumber $ns -PartitionNumber $tail.PartitionNumber
    $src = @{ Count = @(Get-Partition -DiskNumber $ns).Count; Guid = (Get-Disk -Number $ns).Guid; DataSize = (Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).Size
              TailHash = $tailHash; TailSize = $tail.Size; TailOffset = $tail.Offset }
    Log "GPT source: disk $ns, $($src.Count) partitions, $($want.Count) files"

    New-Vhd $b 3072; $nd = Attach $b 3072
    Check 'gpt clone to a larger disk' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\g1.log`"")) -eq 0)
    Get-Content "$Dir\g1.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'gpt clone: growth reported' (Select-String -Path "$Dir\g1.log" -Pattern 'takes the whole disk' -Quiet)
    Check 'gpt clone: write verified' (Select-String -Path "$Dir\g1.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect 'gpt clone:' $want $src $true

    $ns = Attach $a 1024
    New-Vhd $b 3072; $nd = Attach $b 3072
    Check 'gpt clone with --no-grow' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-grow', '--verify-write', '--lang', 'en', '--log', "`"$Dir\g2.log`"")) -eq 0)
    Get-Content "$Dir\g2.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'gpt no-grow: write verified' (Select-String -Path "$Dir\g2.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect 'gpt no-grow:' $want $src $false

    $ns = Attach $a 1024
    Check 'gpt backup to image' ((Run @('backup', "disk:$ns", "`"$img`"", '--password', 'grow-test', '--lang', 'en', '--log', "`"$Dir\g3.log`"")) -eq 0)
    Detach $a
    New-Vhd $b 3072; $nd = Attach $b 3072
    Check 'gpt restore image to a larger disk' ((Run @('restore', "`"$img`"", "disk:$nd", '--password', 'grow-test', '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\g4.log`"")) -eq 0)
    Get-Content "$Dir\g4.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'gpt restore: write verified' (Select-String -Path "$Dir\g4.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b
    Inspect 'gpt restore:' $want $src $true
    Remove-Item $img -Force

    # Slightly larger target (1064 MB). The plan shifts the recovery partition by about 130-150 MB, so its new place
    # [about 963 MB, 1063 MB) overlaps the unallocated tail of the source after it (up to the backup GPT near 1024 MB).
    # Those tail bytes (zeros, read as data) come later in the copy; written unshifted they would overwrite the start of
    # the moved recovery partition: its boot sector and MFT. They must be dropped.
    $ns = Attach $a 1024
    $S = (Get-Disk -Number $ns).LogicalSectorSize
    $T = [long](1064MB / $S)
    $newLastUsable = $T - 2 - [long](128 * 128 / $S)
    $maxLast = [long](($src.TailOffset + $src.TailSize) / $S) - 1
    $align = [long](1MB / $S)
    $shift = [long]([math]::Floor(($newLastUsable - $maxLast) / $align) * $align * $S)
    Log "      expected shift of the recovery partition: $shift bytes"
    Check 'slight: shift is positive and the new place overlaps the old disk' ($shift -gt 0 -and $src.TailOffset + $shift -lt 1024MB - 1MB)
    New-Vhd $b 1064; $nd = Attach $b 1064
    Check 'gpt clone to a slightly larger disk' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\g6.log`"")) -eq 0)
    Get-Content "$Dir\g6.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'slight: growth reported' (Select-String -Path "$Dir\g6.log" -Pattern 'takes the whole disk' -Quiet)
    Check 'slight: write verified' (Select-String -Path "$Dir\g6.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect 'gpt slight:' $want $src $true 1064 900MB 840 $shift

    # same size target: nothing may change
    $ns = Attach $a 1024
    Detach $b; Remove-Item $b -Force
    "create vdisk file=`"$b`" maximum=1024 type=expandable" | diskpart | Out-Null
    $nd = Attach $b 1024
    Check 'gpt clone to an equal disk' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\g5.log`"")) -eq 0)
    Get-Content "$Dir\g5.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'equal disk: write verified' (Select-String -Path "$Dir\g5.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    $nd = Attach $b 1024
    $d = Get-Disk -Number $nd; if ($d.IsOffline) { Set-Disk -Number $nd -IsOffline $false }
    $p2 = Get-Partition -DiskNumber $nd | Where-Object { $_.Type -eq 'Basic' }
    Check 'equal disk: layout unchanged' ($p2.Size -eq $src.DataSize -and (Get-Disk -Number $nd).Guid -eq $src.Guid)
    Detach $b

    # ---------- MBR: one NTFS partition ----------
    New-Vhd $a 1024
    $ns = Attach $a 1024
    Initialize-Disk -Number $ns -PartitionStyle MBR
    $part = New-Partition -DiskNumber $ns -UseMaximumSize -AssignDriveLetter
    Format-Volume -DriveLetter $part.DriveLetter -FileSystem NTFS -NewFileSystemLabel DDSRC -Confirm:$false | Out-Null
    Fill "$($part.DriveLetter):"
    $want = Hashes "$($part.DriveLetter):\"
    $src = @{ Count = 1; Signature = (Get-Disk -Number $ns).Signature; DataSize = (Get-Partition -DiskNumber $ns -PartitionNumber 1).Size }
    Log "MBR source: disk $ns, $($want.Count) files"
    New-Vhd $b 3072; $nd = Attach $b 3072
    Check 'mbr clone to a larger disk' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\m1.log`"")) -eq 0)
    Get-Content "$Dir\m1.log" -Encoding utf8 | ForEach-Object { Log "      $_" }
    Check 'mbr clone: write verified' (Select-String -Path "$Dir\m1.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect 'mbr clone:' $want $src $true

    $ns = Attach $a 1024
    New-Vhd $b 3072; $nd = Attach $b 3072
    Check 'mbr clone with --no-grow' ((Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--no-grow', '--verify-write', '--lang', 'en', '--log', "`"$Dir\m2.log`"")) -eq 0)
    Check 'mbr no-grow: write verified' (Select-String -Path "$Dir\m2.log" -Pattern 'Write verified:' -SimpleMatch -Quiet)
    Detach $b; Detach $a
    Inspect 'mbr no-grow:' $want $src $false
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    Detach $a; Detach $b
    Remove-Item $a, $b, $img -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
