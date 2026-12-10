# Real-disk test. Needs administrator rights. Works only on two VHD files it creates itself in -Dir.
param([string]$Dir, [string]$Exe)
$ErrorActionPreference = 'Stop'
$log = Join-Path $Dir 'disk-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
function Run([string[]]$a) { $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
$a = Join-Path $Dir 'src.vhd'; $b = Join-Path $Dir 'dst.vhd'; $img = Join-Path $Dir 'vhd.ddup'

function New-Vhd($p) {
    if (Test-Path $p) { Dismount-DiskImage -ImagePath $p -ErrorAction SilentlyContinue | Out-Null; Remove-Item $p -Force }
    "create vdisk file=`"$p`" maximum=1024 type=expandable" | diskpart | Out-Null
    if (-not (Test-Path $p)) { throw "VHD not created: $p" }
}
# Attaches a VHD and returns its disk number, after making sure it really is our 1 GB virtual disk.
function Attach($p) {
    Mount-DiskImage -ImagePath $p | Out-Null
    Start-Sleep -Seconds 2
    $d = Get-DiskImage -ImagePath $p | Get-Disk
    if ($d.BusType -ne 'File Backed Virtual' -or $d.Size -ne 1GB -or $d.IsSystem -or $d.IsBoot) { throw "Disk $($d.Number) is not the test VHD" }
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
function Inspect($p, $want, $name) {
    $n = Attach $p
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
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    Detach $a; Detach $b
    Remove-Item $a, $b, $img -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
