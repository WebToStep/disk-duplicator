# T-S02: the "Shrink volume" button through Windows' own resize (MSFT_Partition). Needs administrator rights.
# Works only on VHD files it creates itself in -Dir, and the test hook "volume-shrink" refuses anything that is not a VHD.
# Source: 8 GB GPT disk: EFI, MSR, one NTFS data volume with files whose last used cluster lies about 5 GB in, recovery (NTFS).
# Flow: (1) clone to a 3 GB VHD is refused with "shrink by at least n MB"; (2) volume-shrink without --yes changes nothing;
# (3) with --yes Windows shrinks the volume to the size the program chose; files identical, chkdsk /scan clean; (4) the clone
# to the same 3 GB VHD then works with a verified write, without any other step.
# VHD space: 8 GB source + 3 GB target, expandable.
# Exit code 2: not run as administrator (nothing was touched).
#   powershell -NoProfile -ExecutionPolicy Bypass -File build\test-shrink-button.ps1 -Dir <empty folder> -Exe <path to build\DiskDuplicator.test.exe>
# -Exe must be the TEST build (build.ps1 -Test): the release program has no volume-shrink command.
# Results: <Dir>\shrink-button-test.log, one PASS/FAIL line per check and "FAILED: <n>" at the end.
param([string]$Dir, [string]$Exe)
$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host 'test-shrink-button.ps1 needs administrator rights (it creates and attaches VHD files): start PowerShell as administrator. Nothing was done.'
    exit 2
}
if (-not $Dir -or -not $Exe -or -not (Test-Path $Dir) -or -not (Test-Path $Exe)) {
    Write-Host 'usage: test-shrink-button.ps1 -Dir <existing empty folder> -Exe <path to DiskDuplicator.test.exe>'
    exit 2
}
$Dir = (Resolve-Path $Dir).Path; $Exe = (Resolve-Path $Exe).Path
$log = Join-Path $Dir 'shrink-button-test.log'
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Log($s) { Add-Content $log $s -Encoding utf8 }
$fail = 0
function Check($name, $cond) { if ($cond) { Log "PASS  $name" } else { Log "FAIL  $name"; $script:fail++ } }
function Run([string[]]$a) { $p = Start-Process $Exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
$a = Join-Path $Dir 'bsrc.vhd'; $b = Join-Path $Dir 'bdst.vhd'
$SrcMB = 8192; $DstMB = 3072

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
function LogText($f) { if (Test-Path $f) { [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) } else { '' } }
function Keep($f) { Get-Content $f -Encoding utf8 -ErrorAction SilentlyContinue | ForEach-Object { Log "      $_" } }

try {
    New-Vhd $a $SrcMB
    $ns = Attach $a $SrcMB
    Initialize-Disk -Number $ns -PartitionStyle GPT
    Get-Partition -DiskNumber $ns -ErrorAction SilentlyContinue | Remove-Partition -Confirm:$false -ErrorAction SilentlyContinue      # the MSR Windows may add
    $efi = New-Partition -DiskNumber $ns -Size 100MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
    Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel EFI -Confirm:$false | Out-Null
    New-Partition -DiskNumber $ns -Size 16MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}' | Out-Null
    $part = New-Partition -DiskNumber $ns -Size ($SrcMB * 1MB - 100MB - 16MB - 600MB - 3MB) -AssignDriveLetter
    $dl = $part.DriveLetter
    Format-Volume -DriveLetter $dl -FileSystem NTFS -NewFileSystemLabel DDSRC -Confirm:$false | Out-Null
    $tail = New-Partition -DiskNumber $ns -UseMaximumSize -AssignDriveLetter
    Format-Volume -DriveLetter $tail.DriveLetter -FileSystem NTFS -NewFileSystemLabel RECOVERY -Confirm:$false | Out-Null
    $tail | Remove-PartitionAccessPath -AccessPath "$($tail.DriveLetter):\"
    Set-Partition -DiskNumber $ns -PartitionNumber $tail.PartitionNumber -GptType '{de94bbe4-06d1-4d40-a16a-bfd50179d6ac}'
    # files, then data close to the end: a big placeholder is allocated, a file lands behind it, the placeholder is deleted
    $rnd = New-Object Random 17
    for ($i = 0; $i -lt 6; $i++) { $buf = New-Object byte[] (40MB); $rnd.NextBytes($buf); [IO.File]::WriteAllBytes("$($dl):\random$i.bin", $buf) }
    cmd /c "fsutil file createnew $($dl):\pad.bin 5000000000" | Out-Null
    $late = New-Object byte[] (20MB); $rnd.NextBytes($late)
    [IO.File]::WriteAllBytes("$($dl):\late.bin", $late)
    Remove-Item "$($dl):\pad.bin" -Force
    $want = Hashes "$($dl):\"
    $before = Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber
    Log "source: disk $ns, data volume $($dl): $([math]::Round($before.Size / 1MB)) MB, $($want.Count) files"

    New-Vhd $b $DstMB; $nd = Attach $b $DstMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--lang', 'en', '--log', "`"$Dir\b1.log`"")
    Keep "$Dir\b1.log"
    Check 'clone before the shrink: refused, asks to shrink the volume' (($r -ne 0) -and (LogText "$Dir\b1.log") -match 'by at least \d+ MB')
    Detach $b
    $bytes = [long]$DstMB * 1MB

    $r = Run @('volume-shrink', "disk:$ns", "$bytes", '--lang', 'en', '--log', "`"$Dir\b2.log`"")
    Keep "$Dir\b2.log"
    $t = LogText "$Dir\b2.log"
    if ($t -notmatch 'newsize=(\d+) needed=(\d+)') { throw 'no decision in the output' }
    Check 'query only: exit 0, a decision is printed' ($r -eq 0)
    $newSize = [long]$Matches[1]; $needed = [long]$Matches[2]
    Check 'query only: nothing changed' ((Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber).Size -eq $before.Size)

    $r = Run @('volume-shrink', "disk:$ns", "$bytes", '--yes', '--lang', 'en', '--log', "`"$Dir\b3.log`"")
    Keep "$Dir\b3.log"
    Start-Sleep 2
    $after = Get-Partition -DiskNumber $ns -PartitionNumber $part.PartitionNumber
    Check "resize: exit 0" ($r -eq 0)
    Check "resize: same start, new size $($after.Size) (chosen $newSize, at least $needed freed)" ($after.Offset -eq $before.Offset -and $before.Size - $after.Size -ge $needed -and [math]::Abs($after.Size - $newSize) -lt 1MB)
    Check 'resize: files identical' (Same $want (Hashes "$($dl):\"))
    cmd /c "chkdsk $($dl): /scan > `"$Dir\chkdsk-b.txt`" 2>&1"
    $ck = $LASTEXITCODE
    Keep "$Dir\chkdsk-b.txt"
    Check "resize: chkdsk /scan clean (exit $ck)" ($ck -eq 0)

    New-Vhd $b $DstMB; $nd = Attach $b $DstMB
    $r = Run @('clone', "disk:$ns", "disk:$nd", '--yes', '--verify-write', '--lang', 'en', '--log', "`"$Dir\b4.log`"")
    Keep "$Dir\b4.log"
    Check "after the shrink the clone to $DstMB MB works, write verified" (($r -eq 0) -and (LogText "$Dir\b4.log").Contains('Write verified:'))
}
catch { Log "EXCEPTION: $($_.Exception.Message)  @ $($_.InvocationInfo.ScriptLineNumber)"; $fail++ }
finally {
    Detach $a; Detach $b
    Remove-Item $a, $b -Force -ErrorAction SilentlyContinue
    Log "FAILED: $fail"
    Log 'finished'
}
Get-Content $log -Encoding utf8 | Where-Object { $_ -match '^(PASS|FAIL|EXCEPTION)' }
