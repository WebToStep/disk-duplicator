param([string]$Dir)
$ErrorActionPreference='Stop'
$exe = Join-Path $PSScriptRoot 'DiskDuplicator.test.exe'
function Run([string[]]$a) { $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
function Hash($f) { (Get-FileHash $f -Algorithm SHA256).Hash }
$fail = 0
# T20: the test build writes its diagnostic logs here instead of next to the exe (DDUP_TEST_LOGDIR, VERIFYTEST only).
$env:DDUP_TEST_LOGDIR = "$Dir\diag"
function Check($name, $cond) { if ($cond) { "PASS  $name" } else { "FAIL  $name"; $script:fail++ } }

# source "disk": 67 MiB + 1536 bytes: random, zeros, compressible text, random
$src = "$Dir\src.img"
$fs = [IO.File]::Create($src); $rnd = New-Object Random 42
$b = New-Object byte[] (1MB)
for ($i=0;$i -lt 12;$i++){ $rnd.NextBytes($b); $fs.Write($b,0,$b.Length) }
$z = New-Object byte[] (1MB); for ($i=0;$i -lt 30;$i++){ $fs.Write($z,0,$z.Length) }
$t = [Text.Encoding]::ASCII.GetBytes(('The quick brown fox jumps over the lazy dog. ' * 23302).Substring(0,1MB))
for ($i=0;$i -lt 20;$i++){ $t[0]=[byte]$i; $fs.Write($t,0,$t.Length) }
for ($i=0;$i -lt 5;$i++){ $rnd.NextBytes($b); $fs.Write($b,0,$b.Length) }
$rnd.NextBytes($b); $fs.Write($b,0,1536); $fs.Close()
$h = Hash $src

$sw=[Diagnostics.Stopwatch]::StartNew()
Check 'backup encrypted+compressed' ((Run @('backup',"`"$src`"","`"$Dir\a.ddup`"",'--password','"s3cret pass"','--log',"`"$Dir\a.log`"")) -eq 0)
"      image size: $((Get-Item "$Dir\a.ddup").Length) of $((Get-Item $src).Length), $($sw.ElapsedMilliseconds) ms"
Check 'verify ok' ((Run @('verify',"`"$Dir\a.ddup`"",'--password','"s3cret pass"')) -eq 0)
Check 'verify wrong password fails' ((Run @('verify',"`"$Dir\a.ddup`"",'--password','wrong')) -eq 1)
Check 'verify without password fails' ((Run @('verify',"`"$Dir\a.ddup`"")) -eq 1)
Check 'restore' ((Run @('restore',"`"$Dir\a.ddup`"","`"$Dir\a.out`"",'--password','"s3cret pass"')) -eq 0)
Check 'restored data identical' ((Hash "$Dir\a.out") -eq $h)

Check 'backup plain uncompressed' ((Run @('backup',"`"$src`"","`"$Dir\b.ddup`"",'--no-compress')) -eq 0)
Check 'restore plain' ((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\b.out`"")) -eq 0)
Check 'plain data identical' ((Hash "$Dir\b.out") -eq $h)

# P1: the log of a finished job has one "time by stage" line; each stage percentage is its busy share of the wall time of the job,
# so each is 0..100. P2: the stages run at the same time (a pipeline), so together they may exceed 100.
function StageLine($f, $re) {
    if (-not (Test-Path $f)) { return $false }
    $m = [regex]::Match((Get-Content $f -Raw), $re)
    if (-not $m.Success) { return $false }
    for ($k = 1; $k -lt $m.Groups.Count; $k++) { $v = [int]$m.Groups[$k].Value; if ($v -lt 0 -or $v -gt 100) { return $false } }
    $true
}
$num = '[0-9]+[.,]?[0-9]*'
Check 'P1 backup: log has the time-by-stage line with sane percentages' (((Run @('backup',"`"$src`"","`"$Dir\p1.ddup`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\p1b.log`"")) -eq 0) -and (StageLine "$Dir\p1b.log" "Time by stage: reading $num s \((\d+) %, [^)]*/s\), encoding [^\r\n]*? $num s \((\d+) %\), writing $num s \((\d+) %, [^)]*/s\); total $num s, [^\r\n]*/s"))
Check 'P1 restore: log has the time-by-stage line with sane percentages' (((Run @('restore',"`"$Dir\p1.ddup`"","`"$Dir\p1.out`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\p1r.log`"")) -eq 0) -and (StageLine "$Dir\p1r.log" "Time by stage: reading the image $num s \((\d+) %, [^)]*/s\), decoding $num s \((\d+) %\), writing $num s \((\d+) %, [^)]*/s\); total $num s, [^\r\n]*/s") -and ((Hash "$Dir\p1.out") -eq $h))
Remove-Item "$Dir\p1.ddup","$Dir\p1.out" -ErrorAction SilentlyContinue

# P2: backup, clone, restore and verify run as pipelines: the source (or the image) is read, chunks are encoded (decoded) and
# the target (or the image) is written at the same time, in chunk order. The self-test runs the jobs in this process: items in
# order, errors of every stage passed on as the same exception (the first in chunk order wins), cancel, progress, no deadlock
# when a stage dies, no thread or open file left after a job.
function P2Has($f, $s) { (Test-Path $f) -and (Get-Content $f -Raw).Contains($s) }
Check 'P2 pipeline self-test: order, errors, cancel, progress, no deadlock, nothing left behind' (((Run @('pipeline-selftest',"`"$Dir`"",'--log',"`"$Dir\p2s.log`"")) -eq 0) -and (P2Has "$Dir\p2s.log" 'selftest OK'))
# Overlap, measured with slow devices: DDUP_TEST_READ_DELAY_MS / DDUP_TEST_WRITE_DELAY_MS make every read of the source or the
# image and every write of the target or of a chunk's records take that long more. One after the other, K chunks with a read and
# a write of d ms each take 2*K*d; overlapped about (K+1)*d. The job time is the "total" of the time-by-stage line.
$K = 20; $d = 50
$ov = "$Dir\ov.bin"
$fs = [IO.File]::Create($ov); $rnd2 = New-Object Random 5
for ($i = 0; $i -lt $K; $i++) { $rnd2.NextBytes($b); $fs.Write($b, 0, $b.Length) }
$fs.Close()
$hov = Hash $ov
function JobSeconds($f) {
    if (-not (Test-Path $f)) { return -1 }
    $m = [regex]::Match((Get-Content $f -Raw), 'Time by stage: .*; total ([0-9]+[.,]?[0-9]*) s,')
    if (-not $m.Success) { return -1 }
    [double]::Parse($m.Groups[1].Value.Replace(',', '.'), [Globalization.CultureInfo]::InvariantCulture)
}
$lo = $K * $d / 1000.0 * 0.95; $hi = 1.5 * $K * $d / 1000.0
try {
    Check 'P2 overlap: image for the restore made (no delays)' ((Run @('backup',"`"$ov`"","`"$Dir\ov.ddup`"")) -eq 0)
    $env:DDUP_TEST_READ_DELAY_MS = "$d"; $env:DDUP_TEST_WRITE_DELAY_MS = "$d"
    $null = Run @('backup',"`"$ov`"","`"$Dir\ov2.ddup`"",'--lang','en','--log',"`"$Dir\ov1.log`"")
    $t1 = JobSeconds "$Dir\ov1.log"
    Check "P2 overlap: backup of $K chunks, read and write $d ms each: $t1 s (one after the other: $(2 * $K * $d / 1000.0) s; limit $hi s)" (($t1 -ge $lo) -and ($t1 -lt $hi))
    $null = Run @('clone',"`"$ov`"","`"$Dir\ov.out`"",'--lang','en','--log',"`"$Dir\ov2.log`"")
    $t2 = JobSeconds "$Dir\ov2.log"
    Check "P2 overlap: clone of $K chunks, read and write $d ms each: $t2 s (limit $hi s)" (($t2 -ge $lo) -and ($t2 -lt $hi) -and ((Hash "$Dir\ov.out") -eq $hov))
    $null = Run @('restore',"`"$Dir\ov.ddup`"","`"$Dir\ov3.out`"",'--lang','en','--log',"`"$Dir\ov3.log`"")
    $t3 = JobSeconds "$Dir\ov3.log"
    Check "P2 overlap: restore of $K chunks, read and write $d ms each: $t3 s (limit $hi s)" (($t3 -ge $lo) -and ($t3 -lt $hi) -and ((Hash "$Dir\ov3.out") -eq $hov))
} finally { Remove-Item Env:\DDUP_TEST_READ_DELAY_MS, Env:\DDUP_TEST_WRITE_DELAY_MS -ErrorAction SilentlyContinue }
Check 'P2 overlap: the image made with delays restores identical' (((Run @('restore',"`"$Dir\ov2.ddup`"","`"$Dir\ov4.out`"")) -eq 0) -and ((Hash "$Dir\ov4.out") -eq $hov))
Remove-Item "$Dir\ov*" -ErrorAction SilentlyContinue

# Records of an unencrypted, uncompressed image against what the format prescribes for the source (worked out here from the
# source bytes, not by the program): one RAW record per chunk that is not all zeros, its payload the chunk itself; maximal runs
# of zero chunks as one ZERO record and of free chunks as one FREE record, at their first chunk with their count; END with the
# number of chunks. $free: free areas of the source (offset, length; DDUP_TEST_VSS_OLDFREE), read as zeros and skipped.
function ImageRecords($f) {
    $bytes = [IO.File]::ReadAllBytes($f); $p = 128; $l = New-Object Collections.ArrayList
    $sha = [Security.Cryptography.SHA256]::Create()
    while ($p -lt $bytes.Length) {
        $t = $bytes[$p]; $i = [BitConverter]::ToInt64($bytes, $p + 1); $n = [BitConverter]::ToInt32($bytes, $p + 9)
        if ($t -eq 1) { [void]$l.Add("RAW $i $n " + [BitConverter]::ToString($sha.ComputeHash($bytes, $p + 13, $n))) }
        elseif ($t -eq 3 -or $t -eq 4) { [void]$l.Add($(if ($t -eq 3) { 'ZERO' } else { 'FREE' }) + " $i " + [BitConverter]::ToInt64($bytes, $p + 13)) }
        elseif ($t -eq 0x7F) { [void]$l.Add("END " + [BitConverter]::ToInt64($bytes, $p + 13)) }
        elseif ($t -ne 0x10) { [void]$l.Add("TYPE $t") }
        $p += 13 + $n + 16
    }
    if ($p -ne $bytes.Length) { [void]$l.Add('BAD LENGTH') }
    , $l
}
function ExpectedRecords($f, $free) {
    $bytes = [IO.File]::ReadAllBytes($f); $CS = 1MB; $total = [long][Math]::Ceiling($bytes.Length / $CS)
    $sha = [Security.Cryptography.SHA256]::Create(); $l = New-Object Collections.ArrayList
    $runT = ''; $runS = 0; $runN = 0
    for ($c = 0; $c -lt $total; $c++) {
        $off = $c * $CS; $len = [int][Math]::Min($CS, $bytes.Length - $off)
        $chunk = New-Object byte[] $len; [Array]::Copy($bytes, $off, $chunk, 0, $len)
        $freeBytes = 0
        foreach ($a in $free) {
            $s0 = [Math]::Max($off, $a[0]); $e0 = [Math]::Min($off + $len, $a[0] + $a[1])
            if ($e0 -gt $s0) { [Array]::Clear($chunk, [int]($s0 - $off), [int]($e0 - $s0)); $freeBytes += $e0 - $s0 }
        }
        $zero = [BitConverter]::ToString($sha.ComputeHash($chunk)) -eq [BitConverter]::ToString($sha.ComputeHash((New-Object byte[] $len)))
        $kind = if ($freeBytes -eq $len) { 'FREE' } elseif ($zero) { 'ZERO' } else { 'RAW' }
        if ($kind -ne 'RAW' -and $runN -gt 0 -and $runT -eq $kind) { $runN++; continue }
        if ($runN -gt 0) { [void]$l.Add("$runT $runS $runN"); $runN = 0 }
        if ($kind -ne 'RAW') { $runT = $kind; $runS = $c; $runN = 1 }
        else { [void]$l.Add("RAW $c $len " + [BitConverter]::ToString($sha.ComputeHash($chunk))) }
    }
    if ($runN -gt 0) { [void]$l.Add("$runT $runS $runN") }
    [void]$l.Add("END $total")
    , $l
}
function SameList($a, $b) { ($a.Count -eq $b.Count) -and (-not (Compare-Object @($a) @($b) -SyncWindow 0)) }
Check 'P2 records: uncompressed image of the test source is exactly as the format prescribes' (((Run @('backup',"`"$src`"","`"$Dir\q1.ddup`"",'--no-compress')) -eq 0) -and (SameList (ImageRecords "$Dir\q1.ddup") (ExpectedRecords $src @())))
try {
    # Free areas: whole chunks (2-4 MiB: a FREE run), part of a chunk (9 MiB + 4 KiB for 5 MiB: chunk 9 is data with zeros, then 10-13 free) and inside the zero area.
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_OLDFREE = "$(2 * 1MB):$(3 * 1MB),$(9 * 1MB + 4096):$(5 * 1MB),$(20 * 1MB):$(4 * 1MB)"
    Check 'P2 records: with free areas, FREE and ZERO runs in their places' (((Run @('backup',"`"$src`"","`"$Dir\q2.ddup`"",'--no-compress')) -eq 0) -and (SameList (ImageRecords "$Dir\q2.ddup") (ExpectedRecords $src @(@((2 * 1MB), (3 * 1MB)), @((9 * 1MB + 4096), (5 * 1MB)), @((20 * 1MB), (4 * 1MB))))))
} finally { Remove-Item Env:\DDUP_TEST_VSS, Env:\DDUP_TEST_VSS_OLDFREE -ErrorAction SilentlyContinue }
Remove-Item "$Dir\q1.ddup", "$Dir\q2.ddup" -ErrorAction SilentlyContinue

# Round trips at sizes that are not a multiple of the chunk or of the number of chunks in flight: backup -> restore and clone
# give the source back byte for byte; one chunk, less than a sector, one byte short of two chunks, 16 chunks, 36 chunks and a byte.
$rtOk = $true; $rtWhat = @()
foreach ($sz in @(1000, 1MB, (2MB - 1), 16MB, (35MB + 1))) {
    $f = "$Dir\rt.bin"; $fs = [IO.File]::Create($f); $left = $sz; $rnd3 = New-Object Random ([int]($sz % 1000))
    while ($left -gt 0) { $n = [int][Math]::Min(1MB, $left); $rnd3.NextBytes($b); if ((($sz - $left) / 1MB) % 3 -eq 1) { [Array]::Clear($b, 0, $n) }; $fs.Write($b, 0, $n); $left -= $n }
    $fs.Close(); $hr = Hash $f
    $ok = ((Run @('backup',"`"$f`"","`"$Dir\rt.ddup`"")) -eq 0) -and ((Run @('restore',"`"$Dir\rt.ddup`"","`"$Dir\rt1.out`"")) -eq 0) -and ((Hash "$Dir\rt1.out") -eq $hr) -and
           ((Run @('clone',"`"$f`"","`"$Dir\rt2.out`"")) -eq 0) -and ((Hash "$Dir\rt2.out") -eq $hr)
    if (-not $ok) { $rtOk = $false; $rtWhat += $sz }
    Remove-Item "$Dir\rt.bin", "$Dir\rt.ddup", "$Dir\rt1.out", "$Dir\rt2.out" -ErrorAction SilentlyContinue
}
Check "P2 round trips at 1000 B, 1 MiB, 2 MiB - 1, 16 MiB, 35 MiB + 1: backup-restore and clone identical $rtWhat" $rtOk

# An encode or decode failing mid-way (DDUP_TEST_WORK_FAIL = chunk index; 50 lies in the text area, a data record in every image)
# stops the job with that error; no image is left.
try {
    $env:DDUP_TEST_WORK_FAIL = '50'
    Check 'P2 backup, encoding fails at chunk 50: exit 1, its message, no image, no .partial' (((Run @('backup',"`"$src`"","`"$Dir\wf.ddup`"",'--lang','en','--log',"`"$Dir\wf1.log`"")) -eq 1) -and (P2Has "$Dir\wf1.log" 'injected work failure at chunk 50') -and -not (Test-Path "$Dir\wf.ddup") -and -not (Test-Path "$Dir\wf.ddup.partial"))
    Check 'P2 restore, decoding fails at chunk 50: exit 1, its message' (((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\wf.out`"",'--lang','en','--log',"`"$Dir\wf2.log`"")) -eq 1) -and (P2Has "$Dir\wf2.log" 'injected work failure at chunk 50'))
    Check 'P2 verify, decoding fails at chunk 50: exit 1, its message' (((Run @('verify',"`"$Dir\b.ddup`"",'--lang','en','--log',"`"$Dir\wf3.log`"")) -eq 1) -and (P2Has "$Dir\wf3.log" 'injected work failure at chunk 50'))
} finally { Remove-Item Env:\DDUP_TEST_WORK_FAIL -ErrorAction SilentlyContinue }
Remove-Item "$Dir\wf.out" -ErrorAction SilentlyContinue

# image must not contain plaintext when encrypted
$img = [IO.File]::ReadAllBytes("$Dir\a.ddup")
Check 'no plaintext in encrypted image' (-not ([Text.Encoding]::ASCII.GetString($img)).Contains('quick brown fox'))
Check 'magic header' ([Text.Encoding]::ASCII.GetString($img,0,7) -eq 'DDUPIMG')

# corruption: flip one byte in the middle
$c = [byte[]]$img.Clone(); $c[$c.Length/2] = $c[$c.Length/2] -bxor 1; [IO.File]::WriteAllBytes("$Dir\c.ddup",$c)
Check 'bit flip detected' ((Run @('verify',"`"$Dir\c.ddup`"",'--password','"s3cret pass"')) -eq 1)
# header tamper: change disk size
$c = [byte[]]$img.Clone(); $c[24] = $c[24] -bxor 2; [IO.File]::WriteAllBytes("$Dir\c.ddup",$c)
Check 'header tamper detected' ((Run @('verify',"`"$Dir\c.ddup`"",'--password','"s3cret pass"')) -eq 1)
# truncation
$tr = New-Object byte[] ($img.Length-199); [Array]::Copy($img, $tr, $tr.Length); [IO.File]::WriteAllBytes("$Dir\c.ddup", $tr)
Check 'truncation detected' ((Run @('verify',"`"$Dir\c.ddup`"",'--password','"s3cret pass"')) -eq 1)
# plain image corruption
$pi = [IO.File]::ReadAllBytes("$Dir\b.ddup"); $pi[5000000] = $pi[5000000] -bxor 1; [IO.File]::WriteAllBytes("$Dir\c.ddup",$pi)
Check 'plain bit flip detected' ((Run @('verify',"`"$Dir\c.ddup`"")) -eq 1)
Check 'not an image rejected' ((Run @('verify',"`"$src`"")) -eq 1)

Check 'clone file to file' ((Run @('clone',"`"$src`"","`"$Dir\d.out`"")) -eq 0)
Check 'clone identical' ((Hash "$Dir\d.out") -eq $h)

# read-back verification of the written target
function LogHas($f, $s) { (Test-Path $f) -and (Get-Content $f -Raw).Contains($s) }
Check 'restore --verify-write' ((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\v.out`"",'--verify-write','--lang','en','--log',"`"$Dir\v.log`"")) -eq 0)
Check 'restore --verify-write: verification logged' (LogHas "$Dir\v.log" 'read back from the target matches what was written')
Check 'restore --verify-write: data identical' ((Hash "$Dir\v.out") -eq $h)
Check 'clone --verify-write' ((Run @('clone',"`"$src`"","`"$Dir\w.out`"",'--verify-write','--lang','en','--log',"`"$Dir\w.log`"")) -eq 0)
Check 'clone --verify-write: verification logged' (LogHas "$Dir\w.log" 'Write verified:')
Check 'clone --verify-write: data identical' ((Hash "$Dir\w.out") -eq $h)
# The test build damages one byte of the target between writing and reading back (DDUP_TEST_CORRUPT = byte offset).
# 5 MiB + 100 lies in random data (reported as the start of its 1 MiB piece), 20 MiB + 100 in the zero area (reported exactly).
try {
    $env:DDUP_TEST_CORRUPT = '5243000'
    Check 'damaged data detected' ((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\x.out`"",'--verify-write','--lang','en','--log',"`"$Dir\x1.log`"")) -eq 1)
    Check 'damaged data: offset reported' (LogHas "$Dir\x1.log" 'Write verification failed: the data read back from the target at byte offset 5242880 differs')
    $env:DDUP_TEST_CORRUPT = '20971620'
    Check 'damaged zeros detected' ((Run @('clone',"`"$src`"","`"$Dir\x.out`"",'--verify-write','--lang','en','--log',"`"$Dir\x2.log`"")) -eq 1)
    Check 'damaged zeros: offset reported' (LogHas "$Dir\x2.log" 'at byte offset 20971620 differs')
    Check 'no verification without --verify-write' ((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\x.out`"")) -eq 0)
} finally { Remove-Item Env:\DDUP_TEST_CORRUPT -ErrorAction SilentlyContinue }

# A disk that drops off the bus. The test build injects error 433 (ERROR_NO_SUCH_DEVICE):
#   DDUP_TEST_FAIL_WRITE = byte offset: the target write covering it fails, DDUP_TEST_FAIL_WRITE_TIMES times (default 1);
#   DDUP_TEST_FAIL_READ = byte offset: every source read covering it fails, with DDUP_TEST_FAIL_READ_CODE (default 433);
#   DDUP_TEST_FAIL_REOPEN = 1: the target never comes back; DDUP_TEST_REOPEN_LENGTH = n: it comes back n bytes longer;
#   DDUP_TEST_WAIT_MS: interval of the reconnect attempts (the wait is 30 intervals).
# 50 MiB + 100 lies in the text area, 20 MiB + 100 in the zero area.
function LogMatch($f, $re) { (Test-Path $f) -and ((Get-Content $f -Raw) -match $re) }
function ZeroFrom($f, [long]$at) {
    $b = [IO.File]::ReadAllBytes($f); $n = $b.Length - $at
    $sha = [Security.Cryptography.SHA256]::Create()
    [BitConverter]::ToString($sha.ComputeHash($b, $at, $n)) -eq [BitConverter]::ToString($sha.ComputeHash((New-Object byte[] $n)))
}
$hooks = 'DDUP_TEST_FAIL_WRITE','DDUP_TEST_FAIL_WRITE_TIMES','DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE','DDUP_TEST_FAIL_REOPEN','DDUP_TEST_REOPEN_LENGTH','DDUP_TEST_WAIT_MS'
$hint = 'The disk seems to have disconnected'
try {
    $env:DDUP_TEST_WAIT_MS = '50'
    $env:DDUP_TEST_FAIL_WRITE = '52428900'
    Check 'clone, target lost once: succeeds' ((Run @('clone',"`"$src`"","`"$Dir\g1.out`"",'--lang','en','--log',"`"$Dir\g1.log`"")) -eq 0)
    Check 'clone, target lost once: reconnect logged' ((LogHas "$Dir\g1.log" 'stopped responding') -and (LogHas "$Dir\g1.log" 'is back and it is the same disk'))
    Check 'clone, target lost once: verification advised' (LogHas "$Dir\g1.log" 'Verify after writing')
    Check 'clone, target lost once: data identical' ((Hash "$Dir\g1.out") -eq $h)
    Check 'clone --verify-write, target lost once: verified' (((Run @('clone',"`"$src`"","`"$Dir\g2.out`"",'--verify-write','--lang','en','--log',"`"$Dir\g2.log`"")) -eq 0) -and (LogHas "$Dir\g2.log" 'Write verified:'))
    Check 'clone --verify-write, target lost once: data identical' ((Hash "$Dir\g2.out") -eq $h)
    $env:DDUP_TEST_FAIL_WRITE_TIMES = '4'
    Check 'clone, target lost 4 times: fails' ((Run @('clone',"`"$src`"","`"$Dir\g3.out`"",'--lang','en','--log',"`"$Dir\g3.log`"")) -eq 1)
    Check 'clone, target lost 4 times: clear message' ((LogMatch "$Dir\g3.log" 'Could not write to the target \(.*\) at 50[.,]0 MB') -and (LogHas "$Dir\g3.log" 'reconnected 3 times') -and (LogHas "$Dir\g3.log" $hint))
    Remove-Item Env:\DDUP_TEST_FAIL_WRITE_TIMES
    $env:DDUP_TEST_FAIL_REOPEN = '1'
    Check 'clone, target never back: fails' ((Run @('clone',"`"$src`"","`"$Dir\g4.out`"",'--lang','en','--log',"`"$Dir\g4.log`"")) -eq 1)
    Check 'clone, target never back: clear message' ((LogMatch "$Dir\g4.log" 'Error: Could not write to the target .* at 50[.,]0 MB') -and (LogHas "$Dir\g4.log" 'did not come back') -and (LogHas "$Dir\g4.log" $hint))
    Remove-Item Env:\DDUP_TEST_FAIL_REOPEN
    $env:DDUP_TEST_REOPEN_LENGTH = '4096'
    Check 'clone, another disk comes back: fails' ((Run @('clone',"`"$src`"","`"$Dir\g5.out`"",'--lang','en','--log',"`"$Dir\g5.log`"")) -eq 1)
    Check 'clone, another disk comes back: clear message' ((LogHas "$Dir\g5.log" 'not the same disk') -and (LogMatch "$Dir\g5.log" 'at 50[.,]0 MB'))
    Check 'clone, another disk comes back: nothing written after' (ZeroFrom "$Dir\g5.out" 52428800)
    Remove-Item Env:\DDUP_TEST_REOPEN_LENGTH
    Check 'restore, target lost: fails' ((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\g6.out`"",'--lang','en','--log',"`"$Dir\g6.log`"")) -eq 1)
    Check 'restore, target lost: clear message, no reconnect' ((LogMatch "$Dir\g6.log" 'Could not write to the target .* at 50[.,]0 MB') -and (LogHas "$Dir\g6.log" $hint) -and -not (LogHas "$Dir\g6.log" 'stopped responding'))
    Remove-Item Env:\DDUP_TEST_FAIL_WRITE
    $env:DDUP_TEST_FAIL_READ = '20971620'
    Check 'clone, source lost: fails' ((Run @('clone',"`"$src`"","`"$Dir\g7.out`"",'--lang','en','--log',"`"$Dir\g7.log`"")) -eq 1)
    Check 'clone, source lost: clear message, no zeros' ((LogMatch "$Dir\g7.log" 'Could not read the source .* at 20[.,]0 MB') -and (LogHas "$Dir\g7.log" $hint) -and -not (LogHas "$Dir\g7.log" 'replaced with zeros'))
    Check 'backup, source lost: fails, no file' (((Run @('backup',"`"$src`"","`"$Dir\g8.ddup`"",'--lang','en','--log',"`"$Dir\g8.log`"")) -eq 1) -and -not (Test-Path "$Dir\g8.ddup") -and (LogHas "$Dir\g8.log" 'Could not read the source'))
    $env:DDUP_TEST_FAIL_READ_CODE = '23'
    Check 'clone, bad sector: still replaced with zeros' (((Run @('clone',"`"$src`"","`"$Dir\g9.out`"",'--lang','en','--log',"`"$Dir\g9.log`"")) -eq 0) -and (LogHas "$Dir\g9.log" 'Unreadable areas replaced with zeros: 512 B') -and ((Hash "$Dir\g9.out") -eq $h))
} finally { foreach ($v in $hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
# Transient "not enough system resources" (error 1450) is repeated, never mistaken for a bad sector.
#   DDUP_TEST_TRANSIENT_READ / DDUP_TEST_TRANSIENT_WRITE = byte offset, ..._TIMES = how many times the request fails (default 1),
#   DDUP_TEST_RETRY_MS = pause before each repeat (the program waits 0.5 .. 8 s: 6 attempts in all).
$hooks2 = 'DDUP_TEST_TRANSIENT_READ','DDUP_TEST_TRANSIENT_READ_TIMES','DDUP_TEST_TRANSIENT_WRITE','DDUP_TEST_TRANSIENT_WRITE_TIMES','DDUP_TEST_RETRY_MS','DDUP_TEST_IMAGE_FAIL','DDUP_TEST_IMAGE_FAIL_CODE'
try {
    $env:DDUP_TEST_RETRY_MS = '20'
    $env:DDUP_TEST_TRANSIENT_READ = '5243000'
    Check 'backup, 1450 on read once: succeeds' ((Run @('backup',"`"$src`"","`"$Dir\t1.ddup`"",'--lang','en','--log',"`"$Dir\t1.log`"")) -eq 0)
    Remove-Item Env:\DDUP_TEST_TRANSIENT_READ
    Check 'backup, 1450 on read once: image verifies' ((Run @('verify',"`"$Dir\t1.ddup`"")) -eq 0)
    Check 'backup, 1450 on read once: restored data identical' (((Run @('restore',"`"$Dir\t1.ddup`"","`"$Dir\t1.out`"")) -eq 0) -and ((Hash "$Dir\t1.out") -eq $h))
    $env:DDUP_TEST_TRANSIENT_WRITE = '52428900'; $env:DDUP_TEST_TRANSIENT_WRITE_TIMES = '2'
    Check 'clone, 1450 on write twice: succeeds, identical' (((Run @('clone',"`"$src`"","`"$Dir\t2.out`"",'--lang','en','--log',"`"$Dir\t2.log`"")) -eq 0) -and ((Hash "$Dir\t2.out") -eq $h))
    $env:DDUP_TEST_TRANSIENT_WRITE_TIMES = '1000000'
    Check 'clone, 1450 on write never ends: fails' ((Run @('clone',"`"$src`"","`"$Dir\t3.out`"",'--lang','en','--log',"`"$Dir\t3.log`"")) -eq 1)
    Check 'clone, 1450 on write never ends: message with attempts' ((LogMatch "$Dir\t3.log" 'Could not write to the target .* at 50[.,]0 MB') -and (LogHas "$Dir\t3.log" 'after 6 attempts'))
    Remove-Item Env:\DDUP_TEST_TRANSIENT_WRITE
    $env:DDUP_TEST_TRANSIENT_READ = '20971620'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '1000000'
    Check 'clone, 1450 on read never ends: fails' ((Run @('clone',"`"$src`"","`"$Dir\t4.out`"",'--lang','en','--log',"`"$Dir\t4.log`"")) -eq 1)
    Check 'clone, 1450 on read never ends: message, no zeros' ((LogMatch "$Dir\t4.log" 'Could not read the source .* at 20[.,]0 MB') -and (LogHas "$Dir\t4.log" 'after 6 attempts') -and -not (LogHas "$Dir\t4.log" 'replaced with zeros'))
    Check 'backup, 1450 on read never ends: fails, no file' (((Run @('backup',"`"$src`"","`"$Dir\t5.ddup`"",'--lang','en','--log',"`"$Dir\t5.log`"")) -eq 1) -and -not (Test-Path "$Dir\t5.ddup") -and (LogHas "$Dir\t5.log" 'after 6 attempts'))
    Remove-Item Env:\DDUP_TEST_TRANSIENT_READ; Remove-Item Env:\DDUP_TEST_TRANSIENT_READ_TIMES
    # the image file filling the drive (error 112), and another write error of the image file
    $env:DDUP_TEST_IMAGE_FAIL = '5000000'
    Check 'backup, drive full: fails, image removed' (((Run @('backup',"`"$src`"","`"$Dir\t6.ddup`"",'--lang','en','--log',"`"$Dir\t6.log`"")) -eq 1) -and -not (Test-Path "$Dir\t6.ddup"))
    Check 'backup, drive full: clear message' ((LogMatch "$Dir\t6.log" 'No space left on .* while writing the image .*t6\.ddup') -and (LogHas "$Dir\t6.log" 'unfinished image was deleted'))
    $env:DDUP_TEST_IMAGE_FAIL_CODE = '1450'
    Check 'backup, image write error: clear message, image removed' (((Run @('backup',"`"$src`"","`"$Dir\t7.ddup`"",'--lang','en','--log',"`"$Dir\t7.log`"")) -eq 1) -and -not (Test-Path "$Dir\t7.ddup") -and (LogMatch "$Dir\t7.log" 'Could not write the image .*t7\.ddup'))
} finally { foreach ($v in $hooks2) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }

# Size estimate: data and expected image size (compressed sample), and the lines of the log.
function EstimateOf($f, $logName) {
    Run @('estimate',"`"$f`"",'--lang','en','--log',"`"$Dir\$logName`"") | Out-Null
    $m = [regex]::Match((Get-Content "$Dir\$logName" -Raw), 'data=(\d+) expected=(\d+) samples=(\d+)')
    if ($m.Success) { @([long]$m.Groups[1].Value, [long]$m.Groups[2].Value, [int]$m.Groups[3].Value) } else { @(-1, -1, 0) }
}
$len = (Get-Item $src).Length
$e = EstimateOf $src 'est1.log'
Check 'estimate: data is the file length plus a small margin' (($e[0] -ge $len) -and ($e[0] -le $len + $len/100 + 20MB))
$real = (Get-Item "$Dir\a.ddup").Length
Check 'estimate: compressed size close to the real image' (($e[1] -gt $real * 0.7) -and ($e[1] -lt $real * 1.5 + 8MB) -and ($e[2] -gt 10))
"      estimate $($e[1]) for a real image of $real"
$zf = "$Dir\zero.img"; $zs = [IO.File]::Create($zf); $zs.SetLength(32MB); $zs.Close()
$ez = EstimateOf $zf 'est2.log'
Check 'estimate: all-zero source is near zero' (($ez[1] -ge 0) -and ($ez[1] -lt 6MB) -and ($ez[0] -gt 30MB))
$tf = "$Dir\text.img"; [IO.File]::WriteAllBytes($tf, [Text.Encoding]::ASCII.GetBytes(('The quick brown fox jumps over the lazy dog. ' * 800000).Substring(0, 32MB)))
$et = EstimateOf $tf 'est3.log'
Check 'estimate: text compresses to a small part' (($et[1] -gt 0) -and ($et[1] -lt 12MB))
Check 'backup: estimate and free space logged' ((LogHas "$Dir\t1.log" 'Image size estimate') -and (LogHas "$Dir\t1.log" 'Free space on'))
Check 'health score self-test' (((Run @('health-selftest','--log',"`"$Dir\hs.log`"")) -eq 0) -and (LogHas "$Dir\hs.log" 'selftest OK'))
# error reports: built, scrubbed and stored by the program; the files are then checked here, independently of the program's own checks
$rep = "$Dir\reports"
try {
    $env:DD_REPORTS_DIR = $rep
    Check 'report self-test' (((Run @('report-selftest','--log',"`"$Dir\rs.log`"")) -eq 0) -and (LogHas "$Dir\rs.log" 'report selftest OK'))
    Check 'report self-test: I2 audit leak strings and real log lines' (LogHas "$Dir\rs.log" 'case I2 paths, accounts, addresses, log lines: ok')
    Check 'report self-test: C1 image of another PC, I1 labels of disks the job met' (LogHas "$Dir\rs.log" 'case C1 image host and labels, I1 disks met by the job: ok')
    Check 'report self-test: M1 address, M3 once per error, M6 claim, M12 never sends nothing' (LogHas "$Dir\rs.log" 'case M1 M3 M6 M12 sending: ok')
} finally { Remove-Item Env:\DD_REPORTS_DIR -ErrorAction SilentlyContinue }
# C1 through the command line: an image of a file in a folder with spaces, cut short, fails verify after its description was logged.
# The description holds the source file name and the host name; the report must hold neither. I2: a missing file in that folder.
$pd = "$Dir\Ivan Petrov Docs"; $rep4 = "$Dir\rep4"
New-Item -ItemType Directory -Force $pd | Out-Null
[IO.File]::WriteAllBytes("$pd\tax return 2025.img", [byte[]]$b)
try {
    $env:DD_REPORTS_DIR = $rep4
    Check 'C1: backup of a file with spaces in its name' ((Run @('backup',"`"$pd\tax return 2025.img`"","`"$pd\laptop backup.ddup`"",'--lang','en')) -eq 0)
    $li = [IO.File]::ReadAllBytes("$pd\laptop backup.ddup"); [IO.File]::WriteAllBytes("$pd\laptop backup.ddup", $li[0..($li.Length-300)])
    Check 'C1: verify of the cut image fails' ((Run @('verify',"`"$pd\laptop backup.ddup`"",'--lang','en','--log',"`"$Dir\c1.log`"")) -eq 1)
    Check 'C1: the log shows the host and the file name' ((LogHas "$Dir\c1.log" "on $env:COMPUTERNAME") -and (LogHas "$Dir\c1.log" 'tax return 2025.img'))
    Check 'I2: backup of a missing file in a folder with spaces fails' ((Run @('backup',"`"$pd\missing medical record.img`"","`"$Dir\m.ddup`"",'--lang','en')) -eq 1)
    $c1 = @(Get-ChildItem $rep4 -Filter '*.json' -ErrorAction SilentlyContinue)
    $c1leak = @()
    foreach ($f in $c1) {
        $t = [IO.File]::ReadAllText($f.FullName)
        foreach ($s in @('Ivan', 'Petrov', 'tax return', 'laptop backup', 'medical record', (Split-Path $Dir -Leaf))) { if ($t.IndexOf($s, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $c1leak += $s } }
        if ($t -match ('(?i)(?<![\p{L}\p{N}])' + [regex]::Escape($env:COMPUTERNAME) + '(?![\p{L}\p{N}])')) { $c1leak += 'computer name' }
    }
    Check 'C1/I2: two reports written, no host, file or folder name in them' ($c1.Count -eq 2 -and $c1leak.Count -eq 0)
    if ($c1leak.Count -gt 0) { "      leaked: $($c1leak -join ', ')" }
} finally { Remove-Item Env:\DD_REPORTS_DIR -ErrorAction SilentlyContinue }
Add-Type -AssemblyName System.Web.Extensions
$jsr = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$rf = @(Get-ChildItem $rep -Filter '*.json' -ErrorAction SilentlyContinue)
Check 'reports: count capped at 20' ($rf.Count -eq 20)
$okJson = $true; $leak = @(); $docs = @()
$secrets = @('Planted', 'Secret Stuff', 'PLANTEDLABEL', 'SN-PLANTED-12345', 'TARGETSERIAL99', 'fileserver')
# Cyrillic file name with spaces ("Foto Mashi.ddup" in the folder "Moi obrazy"), built from code points so this script stays ASCII
foreach ($w in @(@(0x424,0x43E,0x442,0x43E), @(0x41C,0x430,0x448,0x438), @(0x41C,0x43E,0x438), @(0x43E,0x431,0x440,0x430,0x437,0x44B))) { $secrets += (-join ([char[]]$w)) }
foreach ($f in $rf) {
    $t = [IO.File]::ReadAllText($f.FullName)
    try { $d = $jsr.DeserializeObject($t); if ($d['schema'] -ne 1) { $okJson = $false }; $docs += ,$d } catch { $okJson = $false }
    foreach ($s in $secrets) { if ($t.IndexOf($s, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $leak += $s } }
    foreach ($s in @($env:USERNAME, $env:COMPUTERNAME)) {
        if ($s -and $s.Length -ge 2 -and $t -match ('(?i)(?<![\p{L}\p{N}])' + [regex]::Escape($s) + '(?![\p{L}\p{N}])')) { $leak += $s }
    }
}
Check 'reports: valid JSON, schema 1' ($okJson -and $docs.Count -eq 20)
Check 'reports: path, label, user, computer name and serial removed' ($leak.Count -eq 0)
function Fp($pred) { @($docs | Where-Object { $_['kind'] -eq 'job' -and (& $pred $_) } | ForEach-Object { $_['fingerprint'] } | Select-Object -Unique) }
$fpA = @(Fp { param($d) $d['error']['message'] -like '*offset 111*' })
$fpB = @(Fp { param($d) $d['error']['message'] -like '*offset 99999*' })
$fpC = @(Fp { param($d) $d['error']['key'] -eq 'err.password' })
Check 'reports: same error, other offsets and paths: same fingerprint' ($fpA.Count -eq 1 -and $fpB.Count -eq 1 -and $fpA[0] -eq $fpB[0] -and $fpA[0] -match '^[0-9a-f]{64}$')
Check 'reports: different error: different fingerprint' ($fpC.Count -eq 1 -and $fpC[0] -ne $fpA[0])
Check 'reports: wrong password is expected' (@($docs | Where-Object { $_['error']['key'] -eq 'err.password' -and $_['expected'] -eq $true }).Count -gt 0)
# sending: a local receiver (TcpListener on 127.0.0.1, in a background runspace) stands in for the server; nothing leaves this computer
$rx = "$Dir\rx"; $rep2 = "$Dir\rep2"
New-Item -ItemType Directory -Force $rx, $rep2 | Out-Null
$tcp = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
$tcp.Start()
$port = $tcp.LocalEndpoint.Port
$rxScript = {
    param($lst, $out)
    $n = 0
    while ($true) {
        try { $c = $lst.AcceptTcpClient() } catch { break }
        try {
            $ns = $c.GetStream(); $ms = New-Object IO.MemoryStream; $buf = New-Object byte[] 4096
            $hdrEnd = -1; $need = -1
            while ($true) {
                $r = $ns.Read($buf, 0, $buf.Length); if ($r -le 0) { break }
                $ms.Write($buf, 0, $r)
                $all = $ms.ToArray(); $txt = [Text.Encoding]::ASCII.GetString($all)
                if ($hdrEnd -lt 0) {
                    $hdrEnd = $txt.IndexOf("`r`n`r`n")
                    if ($hdrEnd -ge 0) { $m = [regex]::Match($txt.Substring(0, $hdrEnd), '(?im)^Content-Length:\s*(\d+)'); $need = $hdrEnd + 4 + [int]$m.Groups[1].Value }
                }
                if ($hdrEnd -ge 0 -and $all.Length -ge $need) { break }
            }
            $all = $ms.ToArray(); $n++
            [IO.File]::WriteAllBytes("$out\$n.hdr", $all[0..($hdrEnd - 1)])
            [IO.File]::WriteAllBytes("$out\$n.body", $all[($hdrEnd + 4)..($all.Length - 1)])
            $b = [Text.Encoding]::ASCII.GetBytes('{"id":"R-TEST1"}')
            $h = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: application/json`r`nContent-Length: $($b.Length)`r`nConnection: close`r`n`r`n")
            $ns.Write($h, 0, $h.Length); $ns.Write($b, 0, $b.Length); $ns.Flush()
        } catch { }
        try { $c.Close() } catch { }
    }
}
$rs = [runspacefactory]::CreateRunspace(); $rs.Open()
$ps = [powershell]::Create(); $ps.Runspace = $rs
[void]$ps.AddScript($rxScript).AddArgument($tcp).AddArgument($rx)
$async = $ps.BeginInvoke()
function RxCount { @(Get-ChildItem $rx -Filter '*.body' -ErrorAction SilentlyContinue).Count }
function CountJson($d) { @(Get-ChildItem $d -Filter '*.json' -ErrorAction SilentlyContinue).Count }
try {
    $env:DD_REPORTS_DIR = $rep2
    $env:DD_REPORT_URL = "http://127.0.0.1:$port/v1/report"
    Check 'report url: local http allowed with DD_REPORT_URL' (((Run @('report-url','--log',"`"$Dir\u1.log`"")) -eq 0) -and (LogHas "$Dir\u1.log" 'report url: ok'))
    $env:DD_REPORT_URL = 'http://example.com/v1/report'
    Check 'report url: other plain http refused' (((Run @('report-url','--log',"`"$Dir\u2.log`"")) -eq 0) -and (LogHas "$Dir\u2.log" 'report url: none'))
    $env:DD_REPORT_URL = 'http://localhost:1@evil.example/v1/report'
    Check 'M1 report url: loopback name with user info pointing elsewhere refused' (((Run @('report-url','--log',"`"$Dir\u4.log`"")) -eq 0) -and (LogHas "$Dir\u4.log" 'report url: none'))
    $env:DD_REPORT_URL = "http://127.0.0.1:$port/v1/report"

    # failed job with --send-report: one POST, correct header and body, id shown
    $e1 = Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e1.ddup`"",'--send-report','--lang','en','--log',"`"$Dir\s1.log`"")
    Check 'send: failed job still exits 1' ($e1 -eq 1)
    Check 'send: exactly one request received' ((RxCount) -eq 1)
    $hdr = if (Test-Path "$rx\1.hdr") { [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$rx\1.hdr")) } else { '' }
    Check 'send: POST /v1/report' ($hdr -match '^POST /v1/report HTTP/1\.[01]')
    Check 'send: X-DD-App header' ($hdr -match '(?im)^X-DD-App:\s*dd-public-app-key-1\s*$')
    Check 'send: JSON content type and user agent' (($hdr -match '(?im)^Content-Type:\s*application/json') -and ($hdr -match '(?im)^User-Agent:\s*DiskDuplicator/\d'))
    $bd = $null
    try { $bd = $jsr.DeserializeObject([Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$rx\1.body"))) } catch { }
    Check 'send: body is a schema 1 job report' ($bd -ne $null -and $bd['schema'] -eq 1 -and $bd['kind'] -eq 'job' -and $bd['mode'] -eq 'backup')
    Check 'send: path not in the body' (-not ([Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$rx\1.body"))).Contains('missing.img'))
    Check 'send: id shown in the log' (LogHas "$Dir\s1.log" 'R-TEST1')
    Check 'send: nothing left in the outbox' ((CountJson "$rep2\outbox") -eq 0)
    Check 'send: local copy written' ((CountJson $rep2) -eq 1)

    # the same job without --send-report: nothing is sent, a local copy is written
    $e2 = Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e2.ddup`"",'--lang','en','--log',"`"$Dir\s2.log`"")
    Check 'no flag: still exits 1' ($e2 -eq 1)
    Check 'no flag: nothing received' ((RxCount) -eq 1)
    Check 'no flag: local copy written' ((CountJson $rep2) -eq 2)
    Check 'no flag: not queued' ((CountJson "$rep2\outbox") -eq 0)

    # M12: SendReports = never (kept in the reports folder in test mode, the registry is not touched) wins over --send-report
    [IO.File]::WriteAllText("$rep2\send-reports", 'never')
    $e7 = Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e7.ddup`"",'--send-report','--lang','en','--log',"`"$Dir\s7.log`"")
    Check 'M12 never: still exits 1' ($e7 -eq 1)
    Check 'M12 never: nothing received' ((RxCount) -eq 1)
    Check 'M12 never: not queued' ((CountJson "$rep2\outbox") -eq 0)
    Check 'M12 never: local copy written' ((CountJson $rep2) -eq 3)
    Remove-Item "$rep2\send-reports"
} finally {
    $tcp.Stop()
    try { [void]$ps.EndInvoke($async) } catch { }
    $ps.Dispose(); $rs.Close()
}
try {
    # the receiver is stopped: the report the user agreed to send goes to the outbox
    $e3 = Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e3.ddup`"",'--send-report','--lang','en','--log',"`"$Dir\s3.log`"")
    Check 'offline: exits 1' ($e3 -eq 1)
    Check 'offline: report queued in the outbox' ((CountJson "$rep2\outbox") -eq 1)
    Check 'offline: queued line in the log' (LogHas "$Dir\s3.log" 'will be sent at the next start')
    Check 'offline: local copy written' ((CountJson $rep2) -eq 4)

    # the placeholder address (CHANGE-ME) and no DD_REPORT_URL: no request is made at all, the report is queued
    Remove-Item Env:\DD_REPORT_URL -ErrorAction SilentlyContinue
    Check 'placeholder address: no request possible' (((Run @('report-url','--log',"`"$Dir\u3.log`"")) -eq 0) -and (LogHas "$Dir\u3.log" 'report url: none'))
    $e4 = Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e4.ddup`"",'--send-report','--lang','en','--log',"`"$Dir\s4.log`"")
    Check 'placeholder address: queued' (($e4 -eq 1) -and (LogHas "$Dir\s4.log" 'will be sent at the next start') -and ((CountJson "$rep2\outbox") -eq 2))
} finally { Remove-Item Env:\DD_REPORTS_DIR -ErrorAction SilentlyContinue; Remove-Item Env:\DD_REPORT_URL -ErrorAction SilentlyContinue }
# the install id is made only when a report is sent or queued with consent
$rep3 = "$Dir\rep3"
try {
    $env:DD_REPORTS_DIR = $rep3
    [void](Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e5.ddup`"",'--lang','en'))
    Check 'install id: not created by a report that is not sent' ((CountJson $rep3) -eq 1 -and -not (Test-Path "$rep3\install.id"))
    [void](Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e6.ddup`"",'--send-report','--lang','en'))
    Check 'install id: created when a report is sent or queued' (Test-Path "$rep3\install.id")
    $q = @(Get-ChildItem "$rep3\outbox" -Filter '*.json' -ErrorAction SilentlyContinue)
    $qd = $null; if ($q.Count -eq 1) { $qd = $jsr.DeserializeObject([IO.File]::ReadAllText($q[0].FullName)) }
    Check 'install id: queued report carries it' ($qd -ne $null -and $qd['install'] -eq ([IO.File]::ReadAllText("$rep3\install.id")).Trim())
} finally { Remove-Item Env:\DD_REPORTS_DIR -ErrorAction SilentlyContinue }
Check 'disk target without --yes refused' ((Run @('restore',"`"$Dir\b.ddup`"",'disk:0')) -eq 2)
Check 'failed backup leaves no file' ((Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e.ddup`"")) -eq 1 -and -not (Test-Path "$Dir\e.ddup"))

# T10
# Re-backup to an existing image: the new image is written to <image>.partial and replaces the old one only when complete.
#   DDUP_TEST_SNAPSHOT = 1: a plain-file source is read as one snapshotted volume (the "snapshot" is a second handle to the file);
#   DDUP_TEST_SNAP_FAIL = byte offset: every snapshot read covering it fails with DDUP_TEST_SNAP_FAIL_CODE (default 31, 0 = end of stream);
#   DDUP_TEST_SNAP_GONE = 1: asked afterwards, the snapshot no longer exists.
$hooks3 = 'DDUP_TEST_IMAGE_FAIL','DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE','DDUP_TEST_SNAPSHOT','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_SNAP_GONE','DDUP_TEST_WAIT_MS','DDUP_TEST_FAIL_WRITE'
try {
    $r = "$Dir\r.ddup"
    Check 're-backup: first image' ((Run @('backup',"`"$src`"","`"$r`"",'--no-compress')) -eq 0)
    $old = Hash $r
    $env:DDUP_TEST_IMAGE_FAIL = '5000000'
    Check 're-backup failing mid-way: fails' ((Run @('backup',"`"$src`"","`"$r`"",'--lang','en','--log',"`"$Dir\r1.log`"")) -eq 1)
    Remove-Item Env:\DDUP_TEST_IMAGE_FAIL
    Check 're-backup failing mid-way: old image kept, no .partial' ((Test-Path $r) -and ((Hash $r) -eq $old) -and -not (Test-Path "$r.partial"))
    Check 're-backup failing mid-way: old image still verifies' ((Run @('verify',"`"$r`"")) -eq 0)
    [IO.File]::WriteAllBytes("$r.partial", (New-Object byte[] 4096))
    Check 're-backup: succeeds over a stale .partial' ((Run @('backup',"`"$src`"","`"$r`"",'--lang','en','--log',"`"$Dir\r2.log`"")) -eq 0)
    Check 're-backup: image replaced, no .partial' (((Hash $r) -ne $old) -and -not (Test-Path "$r.partial") -and (LogHas "$Dir\r2.log" "Image: $r"))
    Check 're-backup: new image restores identical' (((Run @('restore',"`"$r`"","`"$Dir\r.out`"")) -eq 0) -and ((Hash "$Dir\r.out") -eq $h))
    Check 'backup without warnings: no summary' (-not (LogHas "$Dir\r2.log" 'Warnings ('))
    # an unreadable sector (error 23) is replaced with zeros: success, exit 0, with the warnings summary at the end
    $env:DDUP_TEST_FAIL_READ = '20971620'; $env:DDUP_TEST_FAIL_READ_CODE = '23'
    Check 'backup, bad sector: exit 0 with warnings summary' (((Run @('backup',"`"$src`"","`"$Dir\w1.ddup`"",'--lang','en','--log',"`"$Dir\w1.log`"")) -eq 0) -and (LogMatch "$Dir\w1.log" 'Warnings \(1\):\s+- Unreadable areas replaced with zeros: 512 B'))
    Remove-Item Env:\DDUP_TEST_FAIL_READ; Remove-Item Env:\DDUP_TEST_FAIL_READ_CODE
    # snapshot faults; 50 MiB + 100 lies in the text area
    $env:DDUP_TEST_SNAPSHOT = '1'
    Check 'snapshot source, no faults: no warnings, identical' (((Run @('backup',"`"$src`"","`"$Dir\s0.ddup`"",'--lang','en','--log',"`"$Dir\s0.log`"")) -eq 0) -and -not (LogHas "$Dir\s0.log" 'Warnings (') -and ((Run @('restore',"`"$Dir\s0.ddup`"","`"$Dir\s0.out`"")) -eq 0) -and ((Hash "$Dir\s0.out") -eq $h))
    $env:DDUP_TEST_SNAP_FAIL = '52428900'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'
    Check 'snapshot bad sector: read from the disk, warned, identical' (((Run @('backup',"`"$src`"","`"$Dir\s1.ddup`"",'--lang','en','--log',"`"$Dir\s1.log`"")) -eq 0) -and (LogMatch "$Dir\s1.log" 'Warnings \(1\):\s+- Volume T: .{1,3} 64[.,]0 KB could not be read from the snapshot') -and ((Run @('restore',"`"$Dir\s1.ddup`"","`"$Dir\s1.out`"")) -eq 0) -and ((Hash "$Dir\s1.out") -eq $h))
    # the clone target is lost after the bad piece was read: the clone reads that range again, but the warning counts it once
    $env:DDUP_TEST_WAIT_MS = '50'; $env:DDUP_TEST_FAIL_WRITE = '52428900'
    Check 'snapshot bad sector, target reconnects: counted once' (((Run @('clone',"`"$src`"","`"$Dir\s1b.out`"",'--lang','en','--log',"`"$Dir\s1b.log`"")) -eq 0) -and (LogHas "$Dir\s1b.log" 'is back and it is the same disk') -and (LogMatch "$Dir\s1b.log" 'Warnings \(2\):\s+- Volume T: .{1,3} 64[.,]0 KB could not be read from the snapshot') -and ((Hash "$Dir\s1b.out") -eq $h))
    Remove-Item Env:\DDUP_TEST_WAIT_MS; Remove-Item Env:\DDUP_TEST_FAIL_WRITE
    $env:DDUP_TEST_SNAP_FAIL_CODE = '31'
    Check 'snapshot other error, snapshot still there: warned, identical' (((Run @('clone',"`"$src`"","`"$Dir\s2.out`"",'--lang','en','--log',"`"$Dir\s2.log`"")) -eq 0) -and (LogHas "$Dir\s2.log" 'could not be read from the snapshot and was read from the disk itself') -and ((Hash "$Dir\s2.out") -eq $h))
    $env:DDUP_TEST_SNAP_GONE = '1'
    Check 'snapshot deleted by Windows: backup stopped, no file' (((Run @('backup',"`"$src`"","`"$Dir\s3.ddup`"",'--lang','en','--log',"`"$Dir\s3.log`"")) -eq 1) -and -not (Test-Path "$Dir\s3.ddup") -and -not (Test-Path "$Dir\s3.ddup.partial") -and (LogHas "$Dir\s3.log" 'Windows deleted the snapshot of volume T:'))
    Remove-Item Env:\DDUP_TEST_SNAP_GONE
    $env:DDUP_TEST_SNAP_FAIL_CODE = '433'
    Check 'snapshot device gone: clone stopped' (((Run @('clone',"`"$src`"","`"$Dir\s4.out`"",'--lang','en','--log',"`"$Dir\s4.log`"")) -eq 1) -and (LogHas "$Dir\s4.log" 'Windows deleted the snapshot'))
    $env:DDUP_TEST_SNAP_FAIL = [string]((Get-Item $src).Length - 100); $env:DDUP_TEST_SNAP_FAIL_CODE = '0'
    Check 'snapshot end of stream at the tail: logged, no warning' (((Run @('backup',"`"$src`"","`"$Dir\s5.ddup`"",'--lang','en','--log',"`"$Dir\s5.log`"")) -eq 0) -and (LogHas "$Dir\s5.log" 'were not returned by the snapshot') -and -not (LogHas "$Dir\s5.log" 'Warnings ('))
    $env:DDUP_TEST_SNAP_FAIL = '52428900'; $env:DDUP_TEST_SNAP_GONE = '1'
    Check 'snapshot end of stream mid-volume, snapshot deleted: stopped' ((Run @('backup',"`"$src`"","`"$Dir\s6.ddup`"",'--lang','en','--log',"`"$Dir\s6.log`"")) -eq 1)
} finally { foreach ($v in $hooks3) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }

# T9
# Disk identity rules (made-up disks), the sector size check, and the physical disks under a path. Everything that looks at the
# real disks here is a read-only query; no disk is opened for writing.
Check 'disk identity self-test' (((Run @('identity-selftest','--log',"`"$Dir\id.log`"")) -eq 0) -and (LogHas "$Dir\id.log" 'selftest OK'))
# DDUP_TEST_TARGET_SECTOR = n: a file target pretends to have n-byte logical sectors (the image was made with 512).
$s1 = "$Dir\s1.out"; $sb = New-Object byte[] (1MB); (New-Object Random 7).NextBytes($sb); [IO.File]::WriteAllBytes($s1, $sb); $s1h = Hash $s1
try {
    $env:DDUP_TEST_TARGET_SECTOR = '4096'
    Check 'restore 512 image to 4096 target: refused' ((Run @('restore',"`"$Dir\b.ddup`"","`"$s1`"",'--lang','en','--log',"`"$Dir\s1.log`"")) -eq 1)
    Check 'restore 512 image to 4096 target: clear message' (LogHas "$Dir\s1.log" 'the source uses 512-byte sectors, the target disk uses 4096-byte sectors')
    Check 'restore 512 image to 4096 target: target untouched' ((Hash $s1) -eq $s1h)
    $env:DDUP_TEST_TARGET_SECTOR = '512'
    Check 'restore 512 image to 512 target: succeeds, identical' (((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\s2.out`"")) -eq 0) -and ((Hash "$Dir\s2.out") -eq $h))
} finally { Remove-Item Env:\DDUP_TEST_TARGET_SECTOR -ErrorAction SilentlyContinue }
Check 'restore to a disk number that is not there: refused' (((Run @('restore',"`"$Dir\b.ddup`"",'disk:64','--yes','--lang','en','--log',"`"$Dir\nd.log`"")) -eq 1) -and (LogHas "$Dir\nd.log" 'Disk 64 not found'))
function WhereOf($p, $logName) {
    Run @('where',"`"$p`"",'--log',"`"$Dir\$logName`"") | Out-Null
    $m = [regex]::Match((Get-Content "$Dir\$logName" -Raw), 'known=(\w+) share=(\w+) remote=(\w+) disks=([\d,]*)')
    if ($m.Success) { @($m.Groups[1].Value, $m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value) } else { @('', '', '', '') }
}
$tmpFile = Join-Path $env:TEMP ("ddup-where-" + [Guid]::NewGuid().ToString('N') + '.tmp'); [IO.File]::WriteAllText($tmpFile, 'x')
try { $wt = WhereOf $tmpFile 'wh1.log' } finally { Remove-Item $tmpFile -ErrorAction SilentlyContinue }
Check 'path to disks: a file in TEMP is on at least one disk' (($wt[0] -eq 'True') -and ($wt[3] -match '^\d'))
$wr = WhereOf $src 'wh2.log'
Check 'path to disks: a file that does not exist yet uses its folder' (((WhereOf "$Dir\new\sub\x.ddup" 'wh3.log')[3]) -eq $wr[3] -and $wr[3] -match '^\d')
$letter = $null
foreach ($c in [char[]]'QRSTUVWXYZ') { if (-not (Test-Path "${c}:\")) { $letter = "${c}:"; break } }
$substOk = $false
if ($letter) { cmd /c "subst $letter `"$Dir`" >nul 2>nul"; $substOk = ($LASTEXITCODE -eq 0) -and (Test-Path "$letter\src.img") }
if ($substOk) {
    try { $ws = WhereOf "$letter\src.img" 'wh4.log' } finally { cmd /c "subst $letter /d >nul 2>nul" }
    Check 'path to disks: subst drive gives the disks of the real path' (($ws[0] -eq 'True') -and ($ws[3] -eq $wr[3]))
} else { "SKIP  path to disks: subst drive (subst not available)" }
$wl = WhereOf '\\localhost\c$\Backups\x.ddup' 'wh5.log'
$w127 = WhereOf '\\127.0.0.2\share\x.ddup' 'wh6.log'
$wme = WhereOf ("\\" + $env:COMPUTERNAME + "\share\x.ddup") 'wh7.log'
Check 'path to disks: loopback shares cannot be verified' (($wl[0] -eq 'False') -and ($wl[1] -eq 'True') -and ($w127[1] -eq 'True') -and ($wme[1] -eq 'True'))
$wrem = WhereOf '\\backup-server.invalid\share\x.ddup' 'wh8.log'
Check 'path to disks: a share on another computer is on no local disk' (($wrem[0] -eq 'True') -and ($wrem[2] -eq 'True') -and ($wrem[3] -eq ''))

# T11
# Restore with --check-first: a damaged image is found before the target is opened; a good one is checked, then written.
$cb = New-Object byte[] (3MB); (New-Object Random 11).NextBytes($cb)
$cf = "$Dir\cf.out"; [IO.File]::WriteAllBytes($cf, $cb); $cfh = Hash $cf
$cn = "$Dir\cn.out"; [IO.File]::WriteAllBytes($cn, $cb)
$pi = [IO.File]::ReadAllBytes("$Dir\b.ddup"); $pi[5000000] = $pi[5000000] -bxor 1; [IO.File]::WriteAllBytes("$Dir\cf.ddup", $pi)
Check 'restore --check-first, damaged image: fails' ((Run @('restore',"`"$Dir\cf.ddup`"","`"$cf`"",'--check-first','--lang','en','--log',"`"$Dir\cf1.log`"")) -eq 1)
Check 'restore --check-first, damaged image: target unchanged' ((Hash $cf) -eq $cfh)
Check 'restore --check-first, damaged image: stopped in stage 1' ((LogHas "$Dir\cf1.log" 'Stage 1 of 2: checking the image') -and -not (LogHas "$Dir\cf1.log" 'Stage 2 of 2'))
Check 'restore without --check-first, damaged image: fails after changing the target' (((Run @('restore',"`"$Dir\cf.ddup`"","`"$cn`"")) -eq 1) -and ((Hash $cn) -ne $cfh))
Check 'restore --check-first, good image: succeeds, identical' (((Run @('restore',"`"$Dir\b.ddup`"","`"$cf`"",'--check-first','--lang','en','--log',"`"$Dir\cf2.log`"")) -eq 0) -and ((Hash $cf) -eq $h))
Check 'restore --check-first, good image: both stages logged' ((Test-Path "$Dir\cf2.log") -and ((Get-Content "$Dir\cf2.log" -Raw) -match '(?s)Stage 1 of 2: checking the image.*The image is intact\..*Stage 2 of 2: writing\..*The disk has been written\.'))
# Protection flags of the real disks (read-only): the disk with the Windows folder and the disk of the exe must be protected.
$pr = Run @('protect-selftest','--log',"`"$Dir\pr.log`"")
if (LogHas "$Dir\pr.log" 'SKIP: no disks') { "SKIP  protected disks: enumeration needs elevation here" }
else { Check 'protected disks: Windows disk and exe disk flagged' (($pr -eq 0) -and (LogHas "$Dir\pr.log" 'selftest OK')) }

# T12
# Unreadable sectors are counted once after a target reconnect (the clone goes back and reads the same range again).
$hooks4 = 'DDUP_TEST_WAIT_MS','DDUP_TEST_FAIL_WRITE','DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE','DDUP_TEST_SRC_EXTRA','DDUP_TEST_TRANSIENT_READ','DDUP_TEST_TRANSIENT_READ_TIMES','DDUP_TEST_RETRY_MS','DDUP_TEST_SNAPFILE'
try {
    $env:DDUP_TEST_WAIT_MS = '50'; $env:DDUP_TEST_FAIL_WRITE = '52428900'
    $env:DDUP_TEST_FAIL_READ = '20971620'; $env:DDUP_TEST_FAIL_READ_CODE = '23'
    Check 'clone, bad sector and target reconnect: bad sector counted once' (((Run @('clone',"`"$src`"","`"$Dir\u1.out`"",'--lang','en','--log',"`"$Dir\u1.log`"")) -eq 0) -and (LogHas "$Dir\u1.log" 'stopped responding') -and (LogMatch "$Dir\u1.log" 'Unreadable areas replaced with zeros: 512 B\b') -and ((Hash "$Dir\u1.out") -eq $h))
    Remove-Item Env:\DDUP_TEST_FAIL_WRITE; Remove-Item Env:\DDUP_TEST_FAIL_READ; Remove-Item Env:\DDUP_TEST_FAIL_READ_CODE
    # a source that ends before its reported size (DDUP_TEST_SRC_EXTRA = bytes the file source claims to have beyond its real length)
    $env:DDUP_TEST_SRC_EXTRA = '2097152'
    Check 'backup, source ends early: fails, no file' (((Run @('backup',"`"$src`"","`"$Dir\u2.ddup`"",'--lang','en','--log',"`"$Dir\u2.log`"")) -eq 1) -and -not (Test-Path "$Dir\u2.ddup") -and -not (Test-Path "$Dir\u2.ddup.partial"))
    Check 'backup, source ends early: source-side message' ((LogMatch "$Dir\u2.log" 'The source .* ended at about .*, earlier than its reported size') -and -not (LogHas "$Dir\u2.log" 'Could not write the image'))
    Check 'clone, source ends early: same message' (((Run @('clone',"`"$src`"","`"$Dir\u3.out`"",'--lang','en','--log',"`"$Dir\u3.log`"")) -eq 1) -and (LogHas "$Dir\u3.log" 'earlier than its reported size'))
    Remove-Item Env:\DDUP_TEST_SRC_EXTRA
    # the pause between repeats of a transient error ends when the job is cancelled (the command line cannot cancel: a self-test does)
    $env:DDUP_TEST_TRANSIENT_READ = '0'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '1000000'; $env:DDUP_TEST_RETRY_MS = '30000'
    $sw2 = [Diagnostics.Stopwatch]::StartNew()
    Check 'retry pause is cancellable' (((Run @('retry-selftest',"`"$src`"",'--log',"`"$Dir\u4.log`"")) -eq 0) -and (LogHas "$Dir\u4.log" 'selftest OK') -and ($sw2.ElapsedMilliseconds -lt 20000))
    Remove-Item Env:\DDUP_TEST_TRANSIENT_READ; Remove-Item Env:\DDUP_TEST_TRANSIENT_READ_TIMES; Remove-Item Env:\DDUP_TEST_RETRY_MS
    # the file of snapshot IDs, the cleanup rules and concurrent writers (made-up IDs in a temp file; no real snapshot is touched)
    $env:DDUP_TEST_SNAPFILE = "$Dir\snapshots.txt"
    Check 'snapshot registry self-test' (((Run @('snapreg-selftest','--log',"`"$Dir\u5.log`"")) -eq 0) -and (LogHas "$Dir\u5.log" 'selftest OK'))
} finally { foreach ($v in $hooks4) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }

# T13
# Key check in the header (bytes 84..99): a wrong password and a damaged first record are told apart; images without it still open.
# The PBKDF2 iteration count from the header is bounded. The password can come from an environment variable or standard input.
function KeyCheckOf($f) { $hb = New-Object byte[] 128; $fs = [IO.File]::OpenRead($f); [void]$fs.Read($hb, 0, 128); $fs.Close(); ($hb[84..99] | Where-Object { $_ -ne 0 }).Count }
function RunIn([string[]]$a, [string]$inFile) { $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -NoNewWindow -RedirectStandardInput $inFile; $p.ExitCode }
Check 'T13 pbkdf2 written out = Rfc2898DeriveBytes, cancellable, bounded' (((Run @('kdf-selftest','--log',"`"$Dir\k1.log`"")) -eq 0) -and (LogHas "$Dir\k1.log" 'selftest OK'))
Check 'T13 new encrypted image has a key check' ((KeyCheckOf "$Dir\a.ddup") -gt 0)
Check 'T13 plain image has no key check' ((KeyCheckOf "$Dir\b.ddup") -eq 0)
Check 'T13 wrong password: "Wrong password"' (((Run @('verify',"`"$Dir\a.ddup`"",'--password','wrong','--lang','en','--log',"`"$Dir\k2.log`"")) -eq 1) -and (LogHas "$Dir\k2.log" 'Wrong password.'))
$c = [byte[]]$img.Clone(); $c[128 + 13 + 5] = $c[128 + 13 + 5] -bxor 1; [IO.File]::WriteAllBytes("$Dir\k3.ddup", $c)
Check 'T13 damaged first record, right password: damaged, not wrong password' (((Run @('verify',"`"$Dir\k3.ddup`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\k3.log`"")) -eq 1) -and (LogHas "$Dir\k3.log" 'damaged at its beginning') -and -not (LogHas "$Dir\k3.log" 'Wrong password'))
$c = [byte[]]$img.Clone(); $c[128 + 9] = 0xFF; $c[128 + 10] = 0xFF; [IO.File]::WriteAllBytes("$Dir\k4.ddup", $c)
Check 'T13 garbled first record length, right password: damaged' (((Run @('verify',"`"$Dir\k4.ddup`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\k4.log`"")) -eq 1) -and (LogHas "$Dir\k4.log" 'damaged at its beginning'))
Check 'T13 damaged first record, wrong password: still "Wrong password"' (((Run @('verify',"`"$Dir\k3.ddup`"",'--password','wrong','--lang','en','--log',"`"$Dir\k5.log`"")) -eq 1) -and (LogHas "$Dir\k5.log" 'Wrong password.'))
try {
    $env:DDUP_T13_PWD = 's3cret pass'
    $env:DDUP_TEST_NO_KEYCHECK = '1'
    Check 'T13 old-style image (no key check): backup' ((Run @('backup',"`"$src`"","`"$Dir\old.ddup`"",'--password-env','DDUP_T13_PWD')) -eq 0)
    Remove-Item Env:\DDUP_TEST_NO_KEYCHECK
    Check 'T13 old-style image: key check field is zero' ((KeyCheckOf "$Dir\old.ddup") -eq 0)
    Check 'T13 old-style image: opens and verifies with the right password' ((Run @('verify',"`"$Dir\old.ddup`"",'--password-env','DDUP_T13_PWD','--lang','en','--log',"`"$Dir\k12.log`"")) -eq 0)
    Check 'T13 old-style image: restore identical' (((Run @('restore',"`"$Dir\old.ddup`"","`"$Dir\old.out`"",'--password-env','DDUP_T13_PWD')) -eq 0) -and ((Hash "$Dir\old.out") -eq $h))
    Check 'T13 old-style image: wrong password as before' (((Run @('verify',"`"$Dir\old.ddup`"",'--password','wrong','--lang','en','--log',"`"$Dir\k6.log`"")) -eq 1) -and (LogHas "$Dir\k6.log" 'Wrong password.'))

    Check 'T13 --password-env: backup' ((Run @('backup',"`"$src`"","`"$Dir\e.ddup`"",'--password-env','DDUP_T13_PWD','--lang','en','--log',"`"$Dir\k7.log`"")) -eq 0)
    Check 'T13 --password-env: no warning' (-not (LogHas "$Dir\k7.log" 'visible to other programs'))
    Check 'T13 --password-env: image encrypted with that password' ((Run @('verify',"`"$Dir\e.ddup`"",'--password','"s3cret pass"')) -eq 0)
    [IO.File]::WriteAllText("$Dir\pw.txt", "s3cret pass`r`n")
    Check 'T13 --password-stdin: verify' ((RunIn @('verify',"`"$Dir\e.ddup`"",'--password-stdin','--lang','en','--log',"`"$Dir\k8.log`"") "$Dir\pw.txt") -eq 0)
    Check 'T13 --password-stdin: no warning' (-not (LogHas "$Dir\k8.log" 'visible to other programs'))
    Check 'T13 --password-stdin: backup' ((RunIn @('backup',"`"$src`"","`"$Dir\f.ddup`"",'--password-stdin') "$Dir\pw.txt") -eq 0)
    Check 'T13 --password-stdin: restore identical' (((Run @('restore',"`"$Dir\f.ddup`"","`"$Dir\f.out`"",'--password-env','DDUP_T13_PWD')) -eq 0) -and ((Hash "$Dir\f.out") -eq $h))
    [IO.File]::WriteAllText("$Dir\empty.txt", "")
    Check 'T13 --password-stdin with empty input: wrong arguments' (((RunIn @('verify',"`"$Dir\e.ddup`"",'--password-stdin','--lang','en','--log',"`"$Dir\k9.log`"") "$Dir\empty.txt") -eq 2) -and (LogHas "$Dir\k9.log" 'No password on standard input'))
    Check 'T13 two password options: wrong arguments' ((Run @('verify',"`"$Dir\e.ddup`"",'--password','x','--password-env','DDUP_T13_PWD')) -eq 2)
} finally { Remove-Item Env:\DDUP_TEST_NO_KEYCHECK, Env:\DDUP_T13_PWD -ErrorAction SilentlyContinue }
Check 'T13 --password-env with an unset variable: wrong arguments' (((Run @('verify',"`"$Dir\e.ddup`"",'--password-env','DDUP_T13_NOT_SET','--lang','en','--log',"`"$Dir\k10.log`"")) -eq 2) -and (LogHas "$Dir\k10.log" 'DDUP_T13_NOT_SET is not set'))
Check 'T13 --password still works and warns' (((Run @('verify',"`"$Dir\a.ddup`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\k13.log`"")) -eq 0) -and (LogHas "$Dir\k13.log" 'visible to other programs') -and (LogHas "$Dir\k13.log" 'Use --password-env NAME or --password-stdin'))
foreach ($it in @(2000001, 2147483647)) {
    $c = [byte[]]$img.Clone(); [Buffer]::BlockCopy([BitConverter]::GetBytes([int]$it), 0, $c, 80, 4); [IO.File]::WriteAllBytes("$Dir\k11.ddup", $c)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $rc = Run @('verify',"`"$Dir\k11.ddup`"",'--password','"s3cret pass"','--lang','en','--log',"`"$Dir\k11.log`"")
    $ms = $sw.ElapsedMilliseconds
    Check "T13 header with $it iterations: refused fast ($ms ms) with a clear message" (($rc -eq 1) -and ($ms -lt 5000) -and (LogHas "$Dir\k11.log" 'damaged or not supported'))
}

# --- T20 diagnostic log ---
function DiagFiles($d) { if (Test-Path $d) { @(Get-ChildItem $d -Filter '*.log' | Where-Object { $_.Name -match '^\d{8}-\d{6}-[a-z]+(-\d{1,2})?\.log$' } | Sort-Object Name) } else { @() } }
function DiagText($f) { if ($f -and (Test-Path $f)) { [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) } else { '' } }
function LastLineOf($t) { @($t -split "`r?`n" | Where-Object { $_.Trim() -ne '' })[-1] }
$pwMark = 'Zx9-T20-Pwd-Marker'
$pdir = Join-Path $env:USERPROFILE 'ddup-t20-test'          # under the profile, so a leaked profile path would show
New-Item -ItemType Directory -Force $pdir | Out-Null
try {
    $small = "$pdir\small.img"
    $rb = New-Object byte[] (3MB); (New-Object Random 7).NextBytes($rb); [IO.File]::WriteAllBytes($small, $rb)

    # a successful job: file name, last line, [shown] marks, the password never written, the profile folder cut out
    $env:DDUP_TEST_LOGDIR = "$Dir\t20a"
    $env:DDUP_T20_PWD = $pwMark
    Check 'T20 diag: backup with a password from the environment' ((Run @('backup',"`"$small`"","`"$pdir\small.ddup`"",'--password-env','DDUP_T20_PWD','--lang','en','--log',"`"$Dir\t20a.log`"")) -eq 0)
    $dl = DiagFiles "$Dir\t20a"
    $dt = if ($dl.Count -eq 1) { DiagText $dl[0].FullName } else { '' }
    Check 'T20 diag: one file named yyyyMMdd-HHmmss-backup.log' ($dl.Count -eq 1 -and $dl[0].Name -match '^\d{8}-\d{6}-backup\.log$')
    Check 'T20 diag: last line is RESULT: ok' ((LastLineOf $dt) -match ' RESULT: ok; total time ')
    Check 'T20 diag: header has version, os, mode, options' ($dt.Contains('diagnostic log') -and $dt.Contains('os: ') -and $dt.Contains('mode: backup') -and $dt.Contains('options: compress yes'))
    Check 'T20 diag: lines shown to the user are marked [shown]' ($dt.Contains('[shown] ') -and $dt.Contains('[shown] Encryption: AES-256-GCM'))
    Check 'T20 diag: password only as yes + where from' ($dt.Contains('password: yes (from environment)') -and -not $dt.Contains($pwMark))
    Check 'T20 diag: user profile path is not in the log' (($dt.IndexOf($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase) -lt 0) -and $dt.Contains('%USERPROFILE%'))
    Check 'T20 diag: CLI prints the log path as the last line' ((LastLineOf (DiagText "$Dir\t20a.log")) -eq ('Diagnostic log: ' + $dl[0].FullName))

    # the password given the other two ways: argument and stdin
    $env:DDUP_TEST_LOGDIR = "$Dir\t20b"
    Check 'T20 diag: backup with --password' ((Run @('backup',"`"$small`"","`"$pdir\small2.ddup`"",'--password',$pwMark,'--lang','en')) -eq 0)
    [IO.File]::WriteAllText("$Dir\t20pw.txt", "$pwMark`r`n")
    Check 'T20 diag: verify with --password-stdin' ((RunIn @('verify',"`"$pdir\small.ddup`"",'--password-stdin','--lang','en') "$Dir\t20pw.txt") -eq 0)
    $dl = DiagFiles "$Dir\t20b"
    $all = ($dl | ForEach-Object { DiagText $_.FullName }) -join "`n"
    Check 'T20 diag: two logs (backup, verify); password in none of them' ($dl.Count -eq 2 -and -not $all.Contains($pwMark) -and $all.Contains('password: yes (from argument)') -and $all.Contains('password: yes (from stdin)'))

    # a failed job
    $env:DDUP_TEST_LOGDIR = "$Dir\t20c"
    Check 'T20 diag: failed clone exits 1' ((Run @('clone',"`"$pdir\missing.img`"","`"$pdir\h.out`"",'--lang','en','--log',"`"$Dir\t20c.log`"")) -eq 1)
    $dl = DiagFiles "$Dir\t20c"
    $dt = if ($dl.Count -eq 1) { DiagText $dl[0].FullName } else { '' }
    Check 'T20 diag: failed job has an ERROR line with the exception' ($dt -match ' ERROR exception: System\.')
    Check 'T20 diag: last line is RESULT: failed with the exception type' ((LastLineOf $dt) -match ' ERROR RESULT: failed: System\.\w+\S*(, Win32 error \d+)?, ')
    Check 'T20 diag: failed job: the profile path is cut out too' ($dt.IndexOf($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase) -lt 0)
    Check 'T20 diag: failed job: CLI prints the log path last' ($dl.Count -eq 1 -and (LastLineOf (DiagText "$Dir\t20c.log")) -eq ('Diagnostic log: ' + $dl[0].FullName))
} finally {
    Remove-Item Env:\DDUP_T20_PWD -ErrorAction SilentlyContinue
    Remove-Item $pdir -Recurse -Force -ErrorAction SilentlyContinue
}

# rotation: the newest 20 log files stay; other files are never touched
New-Item -ItemType Directory -Force "$Dir\t20d" | Out-Null
for ($i = 10; $i -lt 35; $i++) { Set-Content "$Dir\t20d\20000101-0000$i-backup.log" 'old' }
Set-Content "$Dir\t20d\notes.txt" 'x'; Set-Content "$Dir\t20d\keep-me.log" 'x'
$env:DDUP_TEST_LOGDIR = "$Dir\t20d"
Check 'T20 diag rotation: a job runs' ((Run @('verify',"`"$Dir\b.ddup`"")) -eq 0)
$dl = DiagFiles "$Dir\t20d"
Check 'T20 diag rotation: 20 newest kept' ($dl.Count -eq 20 -and $dl[0].Name -eq '20000101-000016-backup.log' -and $dl[-1].Name -match 'verify\.log$')
Check 'T20 diag rotation: other files untouched' ((Test-Path "$Dir\t20d\notes.txt") -and (Test-Path "$Dir\t20d\keep-me.log"))

# without the test override the log goes to DiskDuplicator-logs next to the exe
Remove-Item Env:\DDUP_TEST_LOGDIR
$exeLogs = Join-Path $PSScriptRoot 'DiskDuplicator-logs'
$before = @(DiagFiles $exeLogs | ForEach-Object { $_.Name })
Check 'T20 diag: default folder next to the exe' (((Run @('verify',"`"$Dir\b.ddup`"")) -eq 0) -and @(DiagFiles $exeLogs | Where-Object { $before -notcontains $_.Name }).Count -eq 1)
DiagFiles $exeLogs | Where-Object { $before -notcontains $_.Name } | Remove-Item
if ((Test-Path $exeLogs) -and @(Get-ChildItem $exeLogs).Count -eq 0) { Remove-Item $exeLogs }
$env:DDUP_TEST_LOGDIR = "$Dir\diag"

# folder choice: reject rule, exe on the source disk, unwritable folder; cleaning; Windows error codes
New-Item -ItemType Directory -Force "$Dir\t20e" | Out-Null
Check 'T20 diag self-test: folder rules, cleaning, result line' (((Run @('diaglog-selftest',"`"$Dir\t20e`"",'--log',"`"$Dir\t20e.log`"")) -eq 0) -and (LogHas "$Dir\t20e.log" 'selftest OK') -and -not (LogHas "$Dir\t20e.log" 'FAIL'))

# (the check that the release exe has no test hooks is one: the last check of this script)
# --- end T20 ---
# --- T21 io errors ---
# One I/O error layer. Transient errors are repeated first; what is left is classified: media error (23 25 27 30 1117 1127)
# on a device that answers -> zeros; device gone, or a device that does not answer -> the job fails as "disk gone";
# 31 / 121 / 995 are decided by the answer; anything else -> the job fails. Limits: a failed read over 10 s or 16 bad sectors
# in a row give up the rest of the 64 KiB piece. Hooks (test build only):
#   DDUP_TEST_FAIL_READ_LEN = bytes from DDUP_TEST_FAIL_READ that fail (default 1); DDUP_TEST_FAIL_READ_MS = how long the
#   injected failure "took" (no real wait); DDUP_TEST_TRANSIENT_MS = the same for an injected transient failure;
#   DDUP_TEST_NO_ANSWER = 1: the source does not answer when asked after an error; DDUP_TEST_FAIL_FLUSH = Windows error of every flush.
# 5 MiB + 120 lies in random data; its sector starts at 5242880.
$t21hooks = 'DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE','DDUP_TEST_FAIL_READ_LEN','DDUP_TEST_FAIL_READ_MS','DDUP_TEST_NO_ANSWER','DDUP_TEST_FAIL_FLUSH','DDUP_TEST_TRANSIENT_READ','DDUP_TEST_TRANSIENT_READ_TIMES','DDUP_TEST_TRANSIENT_MS','DDUP_TEST_RETRY_MS'
$srcBytes = [IO.File]::ReadAllBytes($src)
$srcLen = $srcBytes.Length
function HashZeroed([long]$off, [int]$len) {
    $c = [byte[]]$srcBytes.Clone(); [Array]::Clear($c, $off, $len)
    $sha = [Security.Cryptography.SHA256]::Create(); [BitConverter]::ToString($sha.ComputeHash($c)).Replace('-', '')
}
function T21Clone($name) { Run @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`"") }
$t21sw = [Diagnostics.Stopwatch]::StartNew()
try {
    Check 'T21 io-selftest: table, tolerant read rules and limits, messages' (((Run @('io-selftest','--log',"`"$Dir\io1.log`"")) -eq 0) -and (LogHas "$Dir\io1.log" 'selftest OK'))
    $env:DDUP_TEST_TRANSIENT_READ = '0'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '2'; $env:DDUP_TEST_TRANSIENT_MS = '8000'; $env:DDUP_TEST_RETRY_MS = '1'
    $env:DDUP_TEST_FAIL_READ = '0'; $env:DDUP_TEST_FAIL_READ_CODE = '23'; $env:DDUP_TEST_FAIL_READ_MS = '100'; $env:DDUP_TEST_FAIL_FLUSH = '1784'
    Check 'T21 io-selftest on a file: last attempt timed, FlushStrict throws, Flush does not' (((Run @('io-selftest',"`"$src`"",'--log',"`"$Dir\io2.log`"")) -eq 0) -and (LogHas "$Dir\io2.log" 'selftest OK'))
    foreach ($v in $t21hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    $env:DDUP_TEST_FAIL_FLUSH = '1784'
    Check 'T21 flush refused by the target: clone still succeeds, identical (Flush stays soft)' (((T21Clone 'n0') -eq 0) -and ((Hash "$Dir\n0.out") -eq $h))
    Remove-Item Env:\DDUP_TEST_FAIL_FLUSH

    $env:DDUP_TEST_FAIL_READ = '5243000'; $env:DDUP_TEST_FAIL_READ_CODE = '23'
    $z512 = HashZeroed 5242880 512
    Check 'T21 media error, device answers: clone succeeds with warning, only that sector zero' (((T21Clone 'n1') -eq 0) -and (LogMatch "$Dir\n1.log" 'Warnings \(1\):\s+- Unreadable areas replaced with zeros: 512 B') -and ((Hash "$Dir\n1.out") -eq $z512))
    Check 'T21 media error, device answers: backup succeeds with warning' (((Run @('backup',"`"$src`"","`"$Dir\n1.ddup`"",'--lang','en','--log',"`"$Dir\n1b.log`"")) -eq 0) -and (LogHas "$Dir\n1b.log" 'Unreadable areas replaced with zeros: 512 B'))
    $env:DDUP_TEST_NO_ANSWER = '1'
    Check 'T21 media error, device does not answer: clone fails as disk gone, no zeros' (((T21Clone 'n2') -eq 1) -and (LogHas "$Dir\n2.log" $hint) -and (LogHas "$Dir\n2.log" 'no longer answered') -and -not (LogHas "$Dir\n2.log" 'Unreadable areas replaced'))
    Check 'T21 error message: Win32 code and byte offset' (LogHas "$Dir\n2.log" 'Windows error code 23, byte offset 5242880.')
    Check 'T21 media error, device does not answer: backup fails, no image' (((Run @('backup',"`"$src`"","`"$Dir\n2.ddup`"",'--lang','en','--log',"`"$Dir\n2b.log`"")) -eq 1) -and -not (Test-Path "$Dir\n2.ddup") -and -not (Test-Path "$Dir\n2.ddup.partial") -and (LogHas "$Dir\n2b.log" $hint))
    Remove-Item Env:\DDUP_TEST_NO_ANSWER
    $env:DDUP_TEST_FAIL_READ_CODE = '87'
    Check 'T21 unknown error (87), device answers: clone fails, not as disk gone, no zeros' (((T21Clone 'n3') -eq 1) -and (LogHas "$Dir\n3.log" 'not a known sign of a damaged sector') -and (LogHas "$Dir\n3.log" 'Windows error code 87') -and -not (LogHas "$Dir\n3.log" $hint) -and -not (LogHas "$Dir\n3.log" 'Unreadable areas replaced'))
    foreach ($code in '31','121','995') {
        $env:DDUP_TEST_FAIL_READ_CODE = $code
        Check "T21 error $code, device answers: bad sector, zeros, success" (((T21Clone "n4_$code") -eq 0) -and (LogHas "$Dir\n4_$code.log" 'Unreadable areas replaced with zeros: 512 B') -and ((Hash "$Dir\n4_$code.out") -eq $z512))
        $env:DDUP_TEST_NO_ANSWER = '1'
        Check "T21 error $code, device does not answer: disk gone, no zeros" (((T21Clone "n5_$code") -eq 1) -and (LogHas "$Dir\n5_$code.log" $hint) -and -not (LogHas "$Dir\n5_$code.log" 'Unreadable areas replaced'))
        Remove-Item Env:\DDUP_TEST_NO_ANSWER
    }
    $env:DDUP_TEST_FAIL_READ_CODE = '433'
    Check 'T21 device gone by code (433): fails as before, code and offset in the message' (((T21Clone 'n6') -eq 1) -and (LogHas "$Dir\n6.log" $hint) -and (LogHas "$Dir\n6.log" 'Windows error code 433, byte offset 5242880.'))

    # limits: 16 bad sectors in a row (20 failing from the piece start) give up the 64 KiB piece; 15 do not
    $env:DDUP_TEST_FAIL_READ = '5242880'; $env:DDUP_TEST_FAIL_READ_CODE = '27'; $env:DDUP_TEST_FAIL_READ_LEN = '10240'
    Check 'T21 16 bad sectors in a row: rest of the 64 KiB piece zero-filled, counted' (((T21Clone 'n7') -eq 0) -and (LogMatch "$Dir\n7.log" 'replaced with zeros: 64[.,]0 KB') -and ((Hash "$Dir\n7.out") -eq (HashZeroed 5242880 65536)))
    $env:DDUP_TEST_FAIL_READ_LEN = '7680'
    Check 'T21 15 bad sectors in a row: only they are zero-filled' (((T21Clone 'n8') -eq 0) -and (LogMatch "$Dir\n8.log" 'replaced with zeros: 7[.,]5 KB') -and ((Hash "$Dir\n8.out") -eq (HashZeroed 5242880 7680)))
    Remove-Item Env:\DDUP_TEST_FAIL_READ_LEN
    # limits: a failed read that "took" over 10 s (simulated, no real wait) gives up the 64 KiB piece; 9 s does not
    $env:DDUP_TEST_FAIL_READ = '5243000'; $env:DDUP_TEST_FAIL_READ_CODE = '23'; $env:DDUP_TEST_FAIL_READ_MS = '12000'
    Check 'T21 failed read over 10 s: the 64 KiB piece zero-filled unread' (((T21Clone 'n9') -eq 0) -and (LogMatch "$Dir\n9.log" 'replaced with zeros: 64[.,]0 KB') -and ((Hash "$Dir\n9.out") -eq (HashZeroed 5242880 65536)))
    $env:DDUP_TEST_FAIL_READ_MS = '9000'
    Check 'T21 failed read of 9 s: sector by sector as usual' (((T21Clone 'n10') -eq 0) -and (LogHas "$Dir\n10.log" 'replaced with zeros: 512 B') -and ((Hash "$Dir\n10.out") -eq $z512))
    Remove-Item Env:\DDUP_TEST_FAIL_READ; Remove-Item Env:\DDUP_TEST_FAIL_READ_CODE; Remove-Item Env:\DDUP_TEST_FAIL_READ_MS

    # the transient repeat comes before classification: a device that would not answer is never asked, nothing is lost
    $env:DDUP_TEST_TRANSIENT_READ = '5243000'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '2'; $env:DDUP_TEST_RETRY_MS = '20'; $env:DDUP_TEST_NO_ANSWER = '1'
    Check 'T21 transient error repeated before classification: clone identical, no zeros' (((T21Clone 'n11') -eq 0) -and ((Hash "$Dir\n11.out") -eq $h) -and -not (LogHas "$Dir\n11.log" 'Unreadable areas replaced'))
} finally { foreach ($v in $t21hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
"      T21 section: $($t21sw.ElapsedMilliseconds) ms"

# --- T22 rescue ---
# Rescue mode of a clone of a failing disk. The test build lets the file source stand in for a physical disk:
#   DDUP_TEST_RESCUE=1  rescue mode is possible; DDUP_TEST_BAD=offset:length[:ms],...  reads touching a range fail with error 23
#   (ms: how long the failed read "took", nothing waits); DDUP_TEST_MAPDIR: folder of the rescue maps; DDUP_TEST_CANCEL_AT: the
#   job is cancelled when pass 1 reaches this offset; DDUP_TEST_MARKER: the change marker of the pretend source volume;
#   DDUP_TEST_TLOST=offset: the target acknowledges writes from there on without storing them, then drops out (a lost write cache);
#   DDUP_TEST_PERSISTMS: checkpoint interval; DDUP_TEST_TARGET_PROTECTED=1 / DDUP_TEST_TARGET_SERIAL: a refused / another target;
#   DDUP_TEST_FAIL_TABLE=1: the target drops out while the partition table is written at the end.
$t22sw = [Diagnostics.Stopwatch]::StartNew()
$t22hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_BAD','DDUP_TEST_MAPDIR','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER','DDUP_TEST_TLOST','DDUP_TEST_TLOST_STAY','DDUP_TEST_PERSISTMS','DDUP_TEST_TARGET_PROTECTED','DDUP_TEST_TARGET_SERIAL','DDUP_TEST_FAIL_TABLE','DDUP_TEST_FAIL_FLUSH','DDUP_TEST_FAIL_REOPEN','DDUP_TEST_WAIT_MS','DDUP_TEST_CORRUPT'
$maps = "$Dir\maps"
function R22($name, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function Maps { @(Get-ChildItem $maps -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
function ClearMaps { Remove-Item "$maps\*" -Force -ErrorAction SilentlyContinue }
function LastDiag { $f = @(Get-ChildItem "$Dir\diag" -Filter '*.log' | Sort-Object LastWriteTime)[-1]; [IO.File]::ReadAllText($f.FullName, [Text.Encoding]::UTF8) }
function HasMarker($f) { $b = New-Object byte[] 64; $fs = [IO.File]::OpenRead($f); [void]$fs.Read($b, 0, 64); $fs.Close(); [Text.Encoding]::ASCII.GetString($b, 0, 28) -eq 'DDUP RESCUE COPY IN PROGRESS' }
$bad = '5243000:3000:5'                 # 3000 bytes in the random data at 5 MiB: sectors 5242880 .. 5246464 (3584 bytes)
$hBad = HashZeroed 5242880 3584
try {
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $maps
    New-Item -ItemType Directory -Force $maps | Out-Null

    # A healthy clone never enters rescue mode and never needs a confirmed flush: it succeeds although every flush fails.
    $env:DDUP_TEST_FAIL_FLUSH = '1784'
    Check 'T22 healthy clone: exit 0, identical, no rescue mode, no strict flush' (((R22 'r1') -eq 0) -and ((Hash "$Dir\r1.out") -eq $h) -and -not (LogHas "$Dir\r1.log" 'Rescue mode') -and -not (LogHas "$Dir\r1.log" 'does not confirm') -and ((Maps).Count -eq 0))
    # Target without a confirmed flush in rescue mode: warned once, no map, the copy goes on.
    $env:DDUP_TEST_BAD = $bad
    Check 'T22 target rejects flush: warned, not resumable, copy finished' (((R22 'r11') -eq 3) -and (LogHas "$Dir\r11.log" 'does not confirm that written data is stored') -and ((Maps).Count -eq 0) -and ((Hash "$Dir\r11.out") -eq $hBad))
    Remove-Item Env:\DDUP_TEST_FAIL_FLUSH

    # A bad area: exit 3, warning, zeros exactly at the lost sectors, the rest identical; the map stays as a record.
    ClearMaps
    Check 'T22 bad area: exit 3, warning, list of lost areas' (((R22 'r2') -eq 3) -and (LogHas "$Dir\r2.log" 'Rescue mode') -and (LogHas "$Dir\r2.log" 'Data could not be read from the source') -and (LogHas "$Dir\r2.log" 'offset 5242880: 3') -and -not (LogHas "$Dir\r2.log" 'restart'))
    Check 'T22 bad area: zeros exactly at the lost range, rest identical' ((Hash "$Dir\r2.out") -eq $hBad)
    $d2 = LastDiag
    Check 'T22 bad area: diag log has passes and RESULT partial' ($d2.Contains('pass 1 (fast copy) started') -and $d2.Contains('pass 3 (scrape) started') -and $d2.Contains('RESULT: partial: 3584 bytes lost in 1 areas'))
    Check 'T22 bad area: finished map kept' (((Maps).Count -eq 1) -and ([IO.File]::ReadAllText((Maps)[0].FullName)).Contains('status=finished'))

    # The start of the source unreadable: sector for sector, only sector 0 lost.
    ClearMaps; $env:DDUP_TEST_BAD = '100:10:5'
    Check 'T22 first sector unreadable: exit 3, only it is zeros' (((R22 'r14') -eq 3) -and ((Hash "$Dir\r14.out") -eq (HashZeroed 0 512)) -and (LogHas "$Dir\r14.log" 'copied sector for sector'))

    # Budget 0: pass 1 only; T26: no time for failed reads, so the failure skips 64 MiB at once (here: to the end of the source).
    ClearMaps; $env:DDUP_TEST_BAD = $bad
    Check 'T22 --rescue-budget 0: pass 1 only, 64 MiB skip after the failure (zeros to the end), exit 3' (((R22 'r10' @('--rescue-budget','0')) -eq 3) -and ((Hash "$Dir\r10.out") -eq (HashZeroed 5242880 ($srcLen - 5242880))) -and (LogHas "$Dir\r10.log" 'not read because of the time limit') -and -not (LastDiag).Contains('pass 2 (trim) started') -and (LastDiag).Contains('every media error skips 64 MiB at once'))
    Check 'T22 --rescue-budget bad value: exit 2' ((R22 'r10b' @('--rescue-budget','x')) -eq 2)

    # Cancelled in pass 1: the target holds the marker in sector 0 (no partition table), the map is kept.
    ClearMaps; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    Check 'T22 cancel: exit 1, progress saved, resume hint' (((R22 'r3') -eq 1) -and (LogHas "$Dir\r3.log" 'run the same clone with --resume') -and (LogHas "$Dir\r3.log" 'Do not open the volumes'))
    Check 'T22 cancel: marker in sector 0, map stopped' ((HasMarker "$Dir\r3.out") -and ((Maps).Count -eq 1) -and ([IO.File]::ReadAllText((Maps)[0].FullName)).Contains('status=stopped'))
    Remove-Item Env:\DDUP_TEST_CANCEL_AT; Remove-Item Env:\DDUP_TEST_BAD
    $h3 = Hash "$Dir\r3.out"
    # Refusals write nothing: a protected target, another target, a changed source.
    $env:DDUP_TEST_TARGET_PROTECTED = '1'
    Check 'T22 resume refused for a protected target, nothing written' (((R22 'r3' @('--resume')) -eq 1) -and ((Hash "$Dir\r3.out") -eq $h3))
    Remove-Item Env:\DDUP_TEST_TARGET_PROTECTED; $env:DDUP_TEST_TARGET_SERIAL = 'OTHER'
    Check 'T22 resume refused for another disk, nothing written' (((R22 'r3' @('--resume')) -eq 1) -and ((Hash "$Dir\r3.out") -eq $h3) -and (LogHas "$Dir\r3.log" 'no interrupted copy'))
    Remove-Item Env:\DDUP_TEST_TARGET_SERIAL; $env:DDUP_TEST_MARKER = 'B'
    Check 'T22 source changed: resume refused without --resume-changed, nothing written' (((R22 'r3' @('--resume')) -eq 1) -and ((Hash "$Dir\r3.out") -eq $h3) -and (LogHas "$Dir\r3.log" 'The source was changed') -and ((Maps).Count -eq 1))
    Check 'T22 resume without a map: refused, target not created' (((R22 'r13' @('--resume')) -eq 1) -and -not (Test-Path "$Dir\r13.out"))
    $env:DDUP_TEST_MARKER = 'A'
    Check 'T22 resume: exit 0, byte-identical to an ordinary clone' (((R22 'r3' @('--resume')) -eq 0) -and ((Hash "$Dir\r3.out") -eq $h) -and ((Maps).Count -eq 0))
    $d3 = LastDiag
    Check 'T22 resume: copied data not read again (lowest read 5 MiB)' ($d3.Contains('lowest offset 5242880') -and $d3.Contains('RESULT: ok'))

    # The same, continued after the source changed: exit 3 and the inconsistency warning.
    ClearMaps; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    [void](R22 'r4')
    Remove-Item Env:\DDUP_TEST_CANCEL_AT; Remove-Item Env:\DDUP_TEST_BAD; $env:DDUP_TEST_MARKER = 'C'
    Check 'T22 --resume-changed: exit 3, may be inconsistent' (((R22 'r4' @('--resume-changed')) -eq 3) -and (LogHas "$Dir\r4.log" 'The copy may be inconsistent') -and ((Hash "$Dir\r4.out") -eq $h) -and (LastDiag).Contains('the copy may be inconsistent'))
    Remove-Item Env:\DDUP_TEST_MARKER

    # The target loses its write cache and drops out inside rescue mode, and comes back: the map goes back to the last
    # confirmed state, the lost writes are made again.
    ClearMaps; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_TLOST = '41943040'; $env:DDUP_TEST_PERSISTMS = '0'; $env:DDUP_TEST_WAIT_MS = '10'
    Check 'T22 target back inside rescue: exit 3, rolled back, final data correct' (((R22 'r5') -eq 3) -and (LogHas "$Dir\r5.log" 'The target is back') -and ((Hash "$Dir\r5.out") -eq $hBad) -and (LastDiag).Contains('map rolled back to the last confirmed state'))
    # ... and does not come back: the map of the last confirmed state stays; resuming gives the right result.
    ClearMaps; $env:DDUP_TEST_FAIL_REOPEN = '1'
    Check 'T22 target not back: exit 1, map kept, message how to resume' (((R22 'r6') -eq 1) -and (LogHas "$Dir\r6.log" 'run the same clone with --resume') -and ((Maps).Count -eq 1))
    Remove-Item Env:\DDUP_TEST_FAIL_REOPEN; Remove-Item Env:\DDUP_TEST_TLOST
    Check 'T22 target not back: resumed copy correct' (((R22 'r6' @('--resume')) -eq 3) -and ((Hash "$Dir\r6.out") -eq $hBad))
    Remove-Item Env:\DDUP_TEST_PERSISTMS

    # Errors that leave the target's state unknown delete the map.
    ClearMaps; $env:DDUP_TEST_CORRUPT = '20971620'
    Check 'T22 write verification error: exit 1, map deleted' (((R22 'r8' @('--verify-write')) -eq 1) -and ((Maps).Count -eq 0) -and (LogHas "$Dir\r8.log" 'cannot be resumed'))
    Remove-Item Env:\DDUP_TEST_CORRUPT
    ClearMaps; $env:DDUP_TEST_FAIL_TABLE = '1'
    Check 'T22 target lost while the table is written: not resumable, map deleted' (((R22 'r9') -eq 1) -and ((Maps).Count -eq 0) -and (LogHas "$Dir\r9.log" 'while the partition table was written'))
    Remove-Item Env:\DDUP_TEST_FAIL_TABLE
    Check 'T22 rescue with --verify-write: exit 3, verified' (((R22 'r12' @('--verify-write')) -eq 3) -and (LogHas "$Dir\r12.log" 'Write verified:') -and ((Hash "$Dir\r12.out") -eq $hBad))
    ClearMaps

    # Unit checks: passes, skip sizes, budget, the cursor, the map file, markers, the map folder rule.
    $stCode = Run @('rescue-selftest',"`"$Dir`"",'--log',"`"$Dir\rst.log`"")
    Get-Content "$Dir\rst.log" | Where-Object { $_ -match '^(FAIL|      )' }
    Check 'T22 rescue self-test: map, passes, skip sizes, budget, cursor, map file, marker, change markers, map folder' (($stCode -eq 0) -and (LogHas "$Dir\rst.log" 'selftest OK'))
} finally {
    foreach ($v in $t22hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    Remove-Item $maps -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\r*.out" -Force -ErrorAction SilentlyContinue
}
"      T22 section: $($t22sw.ElapsedMilliseconds) ms"

# --- T23 vss ---
# Snapshots and locks of a failing source. A plain file stands for a disk with one NTFS volume "T:" that has a "snapshot":
#   DDUP_TEST_VSS=1; DDUP_TEST_VSS_SNAPFILE = a file with the content of the snapshot (it differs from the live file);
#   DDUP_TEST_VSS_OLDFREE / DDUP_TEST_VSS_NEWFREE = offset:length,... free areas of the bitmap of the snapshot / of the live volume;
#   DDUP_TEST_VSS_LOCK=fail: the volume cannot be locked; DDUP_TEST_HEALTH=bad|caution|ok: the health of the source disk;
#   DDUP_TEST_BAD_ONCE=1: the bad areas fail on the first read only (a read error that goes away); DDUP_TEST_SNAP_FAIL: as in the snapshot section.
$t23sw = [Diagnostics.Stopwatch]::StartNew()
$t23hooks = 'DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE','DDUP_TEST_VSS_LOCK','DDUP_TEST_HEALTH','DDUP_TEST_BAD_ONCE','DDUP_TEST_BAD','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_SNAP_GONE','DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER'
function V23($name, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function Fill([byte]$v, [int]$n) { $f = New-Object byte[] $n; $f[0] = $v; $k = 1; while ($k -lt $n) { $c = [Math]::Min($k, $n - $k); [Buffer]::BlockCopy($f, 0, $f, $k, $c); $k += $c }; , $f }
function HashOf([byte[]]$bytes) { $sha = [Security.Cryptography.SHA256]::Create(); [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
function Patched($patches) {      # @(offset, length, value) ...: the source with these areas replaced (value 0: zeros)
    $c = [byte[]]$srcBytes.Clone()
    foreach ($p in $patches) { $f = Fill ([byte]$p[2]) ([int]$p[1]); [Buffer]::BlockCopy($f, 0, $c, [int]$p[0], [int]$p[1]) }
    , $c
}
function Count($f, $s) { if (-not (Test-Path $f)) { return 0 }; ([IO.File]::ReadAllText($f, [Text.Encoding]::UTF8).Split(@($s), [StringSplitOptions]::None).Count) - 1 }
function CanOpenExclusively($f) { try { $x = [IO.File]::Open($f, 'Open', 'ReadWrite', 'None'); $x.Close(); $true } catch { $false } }
$MiB = 1048576
$snap = "$Dir\snap.img"
[IO.File]::WriteAllBytes($snap, (Patched @(,@($MiB, $MiB, 0xAA))))        # the snapshot shows the old state: 0xAA in [1, 2) MiB
$hSnap = Hash $snap
$hLive = HashOf (Patched @(,@((2 * $MiB), (2 * $MiB), 0)))                # [2, 4) MiB free per bitmap: not copied (zeros)
$hHealthy = HashOf (Patched @(@($MiB, $MiB, 0xAA), @((2 * $MiB), (2 * $MiB), 0)))     # the snapshot, free chunks of its bitmap not copied
$hMixed = HashOf (Patched @(@($MiB, $MiB, 0xAA), @((2 * $MiB), $MiB, 0)))  # first 5 MiB from the snapshot, free [2, 3) MiB zeros, the rest live
$hLive4 = HashOf (Patched @(,@((2 * $MiB), $MiB, 0)))                      # all live; [2, 3) MiB are free per the live bitmap
$t23maps = "$Dir\maps23"
function Maps23 { @(Get-ChildItem $t23maps -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
try {
    New-Item -ItemType Directory -Force $t23maps | Out-Null
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $t23maps; $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_SNAPFILE = $snap
    $env:DDUP_TEST_VSS_OLDFREE = "$(2 * $MiB):$(2 * $MiB)"

    # Healthy source, no media error: as before. Snapshot made and read, bitmap from the snapshot, no lock, no rescue mode.
    Check 'T23 healthy: exit 0, image is the snapshot (free chunks of its bitmap skipped), snapshot made' (((V23 'v1') -eq 0) -and ((Hash "$Dir\v1.out") -eq $hHealthy) -and (LogHas "$Dir\v1.log" 'Creating a snapshot of volume T:'))
    $d = LastDiag
    Check 'T23 healthy: no lock, no rescue mode, no warnings' (-not (LogHas "$Dir\v1.log" 'locked') -and -not (LogHas "$Dir\v1.log" 'Rescue mode') -and -not (LogHas "$Dir\v1.log" 'inconsistent') -and -not $d.Contains('locked until') -and $d.Contains('RESULT: ok;'))
    Remove-Item "$Dir\v1.out"

    # B: a media error in the ordinary phase; the program deletes the snapshot itself, locks the volume, reads the bitmap again.
    # [2, 4) MiB were free in the snapshot's bitmap (skipped); the live bitmap says [3, 4) MiB are used: they are copied after all.
    $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$MiB"
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'
    Check 'T23 snapshot dropped by the program: the copy goes on, nothing lost, exit 3 because the volume is mixed' (((V23 'v2') -eq 3) -and (LogHas "$Dir\v2.log" 'Rescue mode') -and (LogHas "$Dir\v2.log" 'is deleted') -and -not (LogHas "$Dir\v2.log" 'Windows deleted the snapshot'))
    Check 'T23 mixed: image = snapshot before the error, live bitmap and data after it' ((Hash "$Dir\v2.out") -eq $hMixed)
    $d = LastDiag
    Check 'T23 mixed: one warning naming the volume, result may be inconsistent' (((Count "$Dir\v2.log" 'was read partly from a snapshot and partly directly') -eq 2) -and $d.Contains('warnings 1;') -and $d.Contains('RESULT: partial: 0 bytes lost in 0 areas, the copy may be inconsistent (a volume was read partly from a snapshot and partly directly)'))
    Check 'T23 volume locked until the end (told in the log), unlocked in the end, bytes re-queued logged' ((LogHas "$Dir\v2.log" 'Volume T: is locked until the end of the job') -and $d.Contains('locked until the job ends') -and $d.Contains('T: - unlocked') -and $d.Contains('1048576 bytes skipped as free before are used now') -and (LogHas "$Dir\v2.log" 'are in use now and are copied after all'))
    Check 'T23 snapshot dropped: diag says who removed it' ($d.Contains('the program removes the snapshot of volume T: itself'))
    Remove-Item "$Dir\v2.out"; ClearMaps

    # T26: the volume cannot be locked (in use) at the rescue switch: its snapshot is kept and still read (lock first, then delete),
    # one log line says so; nothing is mixed, the image is the snapshot's view, no inconsistency.
    $env:DDUP_TEST_VSS_LOCK = 'fail'
    Check 'T23 lock fails at the switch (T26): snapshot kept, one line, not deleted, not mixed, exit 0' (((V23 'v3') -eq 0) -and (LogHas "$Dir\v3.log" 'Rescue mode') -and (LogHas "$Dir\v3.log" 'its snapshot is kept') -and -not (LogHas "$Dir\v3.log" 'is deleted') -and -not (LogHas "$Dir\v3.log" 'is locked until') -and -not (LogHas "$Dir\v3.log" 'partly') -and ((Hash "$Dir\v3.out") -eq $hHealthy))
    $d = LastDiag
    Check 'T23 lock fails at the switch (T26): diag says the snapshot is kept, the result is not called inconsistent' ($d.Contains('its snapshot is kept and the volume is still read from it') -and -not $d.Contains('may be inconsistent') -and -not $d.Contains('read live with neither'))
    Remove-Item "$Dir\v3.out"; ClearMaps; Remove-Item Env:\DDUP_TEST_VSS_LOCK

    # An unmixed volume: the error is in the very first chunk, nothing was read from the snapshot. No warning, exit 0, all data live.
    $env:DDUP_TEST_BAD = '100:10:5'; $env:DDUP_TEST_SNAP_FAIL = '100'
    Check 'T23 error before anything was read from the snapshot: no mixed warning, exit 0, image is the live data' (((V23 'v4') -eq 0) -and ((Hash "$Dir\v4.out") -eq $hLive4) -and -not (LogHas "$Dir\v4.log" 'partly') -and (LogHas "$Dir\v4.log" 'is deleted') -and (LastDiag).Contains('RESULT: ok;'))
    Remove-Item "$Dir\v4.out"; ClearMaps

    # A: Windows deleted the snapshot by itself: the job stops, as before, also when rescue mode would have started.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_SNAP_FAIL = '4194400'; $env:DDUP_TEST_SNAP_FAIL_CODE = '433'
    Check 'T23 snapshot lost (error 433): job stops, no rescue mode, no lock' (((V23 'v5') -eq 1) -and (LogHas "$Dir\v5.log" 'Windows deleted the snapshot of volume T:') -and -not (LogHas "$Dir\v5.log" 'Rescue mode') -and -not (LogHas "$Dir\v5.log" 'locked') -and (LastDiag).Contains('SnapshotLost'))
    Remove-Item "$Dir\v5.out" -ErrorAction SilentlyContinue; ClearMaps
    $env:DDUP_TEST_SNAP_FAIL_CODE = '31'; $env:DDUP_TEST_SNAP_GONE = '1'
    Check 'T23 snapshot gone after a read error: job stops, as before' (((V23 'v5') -eq 1) -and (LogHas "$Dir\v5.log" 'Windows deleted the snapshot of volume T:') -and -not (LogHas "$Dir\v5.log" 'Rescue mode'))
    Remove-Item "$Dir\v5.out" -ErrorAction SilentlyContinue; ClearMaps; Remove-Item Env:\DDUP_TEST_SNAP_GONE; Remove-Item Env:\DDUP_TEST_SNAP_FAIL; Remove-Item Env:\DDUP_TEST_SNAP_FAIL_CODE

    # D: bad health: no snapshot for a clone, the volume is locked instead, its live bitmap is used; a media error is rescue mode as usual.
    $env:DDUP_TEST_HEALTH = 'bad'; $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$(2 * $MiB)"; $env:DDUP_TEST_BAD = $bad
    Check 'T23 bad health, clone: no snapshot, volume locked, one line why, rescue copy exact (exit 0)' (((V23 'v6') -eq 0) -and ((Hash "$Dir\v6.out") -eq $hLive) -and (LogHas "$Dir\v6.log" 'health of the source disk is bad') -and (LogHas "$Dir\v6.log" 'Volume T: is locked until the end of the job') -and -not (LogHas "$Dir\v6.log" 'Creating a snapshot') -and (LogHas "$Dir\v6.log" 'Rescue mode'))
    $d = LastDiag
    Check 'T23 bad health, clone: diag has no snapshot, no mixed, lock and unlock' (-not $d.Contains('snapshot of volume T: created') -and -not $d.Contains('partly') -and $d.Contains('T: - unlocked') -and $d.Contains('RESULT: ok;'))
    Remove-Item "$Dir\v6.out"; ClearMaps
    # T26: bad health and the volume cannot be locked: a snapshot is made instead (consistent), one line, no warning, exit 0.
    $env:DDUP_TEST_VSS_LOCK = 'fail'
    Check 'T23 bad health, clone, volume cannot be locked (T26): snapshot instead, one line, no warning, exit 0' (((V23 'v7') -eq 0) -and (LogHas "$Dir\v7.log" 'a snapshot of it is made instead') -and (LogHas "$Dir\v7.log" 'Creating a snapshot of volume T:') -and -not (LogHas "$Dir\v7.log" 'could not be locked') -and ((Hash "$Dir\v7.out") -eq $hHealthy) -and (LastDiag).Contains('RESULT: ok;'))
    Remove-Item "$Dir\v7.out" -ErrorAction SilentlyContinue; ClearMaps; Remove-Item Env:\DDUP_TEST_VSS_LOCK
    Remove-Item Env:\DDUP_TEST_BAD; Remove-Item Env:\DDUP_TEST_BAD_ONCE
    # T26: a backup of a disk in bad health locks the volume instead of a snapshot, as a clone does; the image holds the live data.
    $a = @('backup',"`"$src`"","`"$Dir\v8.ddup`"",'--no-compress','--lang','en','--log',"`"$Dir\v8.log`"")
    Check 'T23 bad health, backup (T26): no snapshot, volume locked, one line why, image holds the live data (live bitmap), exit 0' (((Run $a) -eq 0) -and (LogHas "$Dir\v8.log" 'health of the source disk is bad') -and -not (LogHas "$Dir\v8.log" 'Creating a snapshot') -and (LogHas "$Dir\v8.log" 'Volume T: is locked until the end of the job') -and ((Run @('restore',"`"$Dir\v8.ddup`"","`"$Dir\v8.out`"")) -eq 0) -and ((Hash "$Dir\v8.out") -eq $hLive))
    Remove-Item "$Dir\v8.out", "$Dir\v8.ddup" -ErrorAction SilentlyContinue
    $env:DDUP_TEST_HEALTH = 'caution'
    Check 'T23 caution is not bad: snapshot made as before (clone)' (((V23 'v9') -eq 0) -and (LogHas "$Dir\v9.log" 'Creating a snapshot of volume T:') -and -not (LogHas "$Dir\v9.log" 'health of the source disk is bad') -and ((Hash "$Dir\v9.out") -eq $hHealthy))
    Remove-Item "$Dir\v9.out"
    Remove-Item Env:\DDUP_TEST_HEALTH
    $a = @('backup',"`"$src`"","`"$Dir\v10.ddup`"",'--no-compress','--lang','en','--log',"`"$Dir\v10.log`"")
    Check 'T23 health unknown, backup: snapshot made as before' (((Run $a) -eq 0) -and (LogHas "$Dir\v10.log" 'Creating a snapshot of volume T:') -and ((Run @('restore',"`"$Dir\v10.ddup`"","`"$Dir\v10.out`"")) -eq 0) -and ((Hash "$Dir\v10.out") -eq $hHealthy))
    Remove-Item "$Dir\v10.out", "$Dir\v10.ddup"

    # E and G: a job cancelled in rescue mode keeps its map and releases the lock; resuming after the source "changed" is refused with the
    # reason; the resumed run makes no snapshot, locks the volume, and finishes with the right data.
    Remove-Item Env:\DDUP_TEST_VSS_SNAPFILE; Remove-Item Env:\DDUP_TEST_VSS_OLDFREE; Remove-Item Env:\DDUP_TEST_VSS_NEWFREE
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    Check 'T23 cancelled in rescue mode after the snapshot was dropped: exit 1, map kept' (((V23 'v11') -eq 1) -and (LogHas "$Dir\v11.log" 'run the same clone with --resume') -and ((Maps23).Count -eq 1))
    $d = LastDiag
    Check 'T23 cancelled: lock taken once, released once; map remembers the snapshots and (T26) the mixed volume' (((Count "$Dir\v11.log" 'is locked until the end of the job') -eq 1) -and $d.Contains('T: - unlocked') -and ([IO.File]::ReadAllText((Maps23)[0].FullName)).Contains('source-snapshots=yes') -and ([IO.File]::ReadAllText((Maps23)[0].FullName)).Contains('source-mixed=T:'))
    Remove-Item Env:\DDUP_TEST_CANCEL_AT; Remove-Item Env:\DDUP_TEST_SNAP_FAIL; Remove-Item Env:\DDUP_TEST_SNAP_FAIL_CODE
    $h11 = Hash "$Dir\v11.out"
    $env:DDUP_TEST_MARKER = 'B'
    Check 'T23 resume after snapshots: refused, the message says why, nothing written' (((V23 'v11' @('--resume')) -eq 1) -and (LogHas "$Dir\v11.log" 'The source was changed') -and (LogHas "$Dir\v11.log" 'through snapshots while Windows kept writing') -and ((Hash "$Dir\v11.out") -eq $h11))
    $env:DDUP_TEST_MARKER = 'A'
    Check 'T23 resume: no snapshot made, volume locked, exit 3 (lost area), data right' (((V23 'v11' @('--resume')) -eq 3) -and (LogHas "$Dir\v11.log" 'Resuming a copy of a failing disk: no snapshots') -and -not (LogHas "$Dir\v11.log" 'Creating a snapshot') -and (LogHas "$Dir\v11.log" 'is locked until the end of the job') -and ((Hash "$Dir\v11.out") -eq $hBad))
    $d = LastDiag
    # T26 (F3): the first run read the volume partly from its snapshot: the resumed copy ends with that warning too.
    Check 'T23 resume: lock released at the end; the mixed volume of the first run is warned again (T26)' ($d.Contains('T: - unlocked') -and ((Count "$Dir\v11.log" 'was read partly from a snapshot and partly directly') -eq 2) -and $d.Contains('the copy may be inconsistent (a volume was read partly from a snapshot and partly directly)'))
    Remove-Item "$Dir\v11.out"; ClearMaps
    # Without snapshots in the first run the message stays the one of release 2.4.
    Remove-Item Env:\DDUP_TEST_VSS; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    [void](V23 'v12'); Remove-Item Env:\DDUP_TEST_CANCEL_AT; $env:DDUP_TEST_MARKER = 'B'
    Check 'T23 resume refused without snapshots in the first run: no sentence about snapshots' (((V23 'v12' @('--resume')) -eq 1) -and (LogHas "$Dir\v12.log" 'The source was changed') -and -not (LogHas "$Dir\v12.log" 'through snapshots'))
    Remove-Item "$Dir\v12.out" -ErrorAction SilentlyContinue; ClearMaps

    # Unit checks: grades, plans, the re-queue (one lookup per range, linear time), locks and their release, volume bookkeeping.
    $stCode = Run @('vss-selftest',"`"$Dir`"",'--log',"`"$Dir\vst.log`"")
    Get-Content "$Dir\vst.log" | Where-Object { $_ -match '^(FAIL|      )' }
    Check 'T23 vss self-test: grades, plans, re-queue, lock release, mixed volumes, locked bitmap' (($stCode -eq 0) -and (LogHas "$Dir\vst.log" 'selftest OK'))
} finally {
    foreach ($v in $t23hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    Remove-Item $t23maps -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\v*.out","$Dir\v*.ddup","$snap" -Force -ErrorAction SilentlyContinue
}
"      T23 section: $($t23sw.ElapsedMilliseconds) ms"

# --- T24 backup rescue ---
# Backup of a failing disk. The file source stands in for a physical disk (DDUP_TEST_RESCUE=1, DDUP_TEST_BAD, DDUP_TEST_LOST,
# DDUP_TEST_CANCEL_AT as in T22). New hooks: DDUP_TEST_SIDE_FREE = bytes free on the drive of the image as rescue mode sees it
# (0: no room for the temporary file); DDUP_TEST_SIDE_NOSPARSE=1: the drive has no sparse files; DDUP_TEST_CLI_HEALTH =
# bad|caution|ok|none: what the command line reads as the health of the source before the job.
$t24sw = [Diagnostics.Stopwatch]::StartNew()
$t24hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_BAD','DDUP_TEST_LOST','DDUP_TEST_CANCEL_AT','DDUP_TEST_SIDE_FREE','DDUP_TEST_SIDE_NOSPARSE','DDUP_TEST_CLI_HEALTH','DDUP_TEST_IMAGE_FAIL','DDUP_TEST_IMAGE_FAIL_CODE','DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_MAPDIR'
function B24($name, [string[]]$more) { $a = @('backup',"`"$src`"","`"$Dir\$name.ddup`"",'--no-compress','--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function Restored24($name) { Remove-Item "$Dir\$name.out" -ErrorAction SilentlyContinue; if ((Run @('restore',"`"$Dir\$name.ddup`"","`"$Dir\$name.out`"")) -ne 0) { return 'restore failed' }; $x = Hash "$Dir\$name.out"; Remove-Item "$Dir\$name.out"; $x }
function Verify24($name) { (Run @('verify',"`"$Dir\$name.ddup`"")) -eq 0 }
function NoTemp24($name) { -not (Test-Path "$Dir\$name.ddup.partial") -and -not (Test-Path "$Dir\$name.ddup.partial.rescue.tmp") }
function Records($f) {      # the record layout of an unencrypted image: type, chunk index, payload length of every record after the metadata
    $b = [IO.File]::ReadAllBytes($f); $p = 128; $l = New-Object Text.StringBuilder
    while ($p + 13 -le $b.Length) { $t = $b[$p]; $len = [BitConverter]::ToInt32($b, $p + 9); if ($t -ne 0x10) { [void]$l.Append("$t/$([BitConverter]::ToInt64($b, $p + 1))/$len ") }; $p += 13 + $len + 16 }
    $l.ToString()
}
$snap24 = "$Dir\snap24.img"
try {
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = "$Dir\maps24"
    # A healthy source never enters rescue mode: the records are those of the backup made without rescue mode (b.ddup above), no temporary file.
    Check 'T24 healthy backup: exit 0, no rescue mode, no temporary file, restored identical' (((B24 'k1') -eq 0) -and -not (LogHas "$Dir\k1.log" 'Rescue mode') -and (NoTemp24 'k1') -and ((Restored24 'k1') -eq $h))
    Check 'T24 healthy backup: same records as an image made without rescue mode, same size' (((Records "$Dir\k1.ddup") -eq (Records "$Dir\b.ddup")) -and ((Get-Item "$Dir\k1.ddup").Length -eq (Get-Item "$Dir\b.ddup").Length))
    $d = LastDiag
    Check 'T24 healthy backup: no temporary file in the diag log, estimate unchanged (no rescue line), RESULT ok' (-not $d.Contains('temporary file') -and -not (LogHas "$Dir\k1.log" 'rescue mode needs') -and $d.Contains('RESULT: ok;'))
    Copy-Item "$Dir\k1.ddup" "$Dir\old24.ddup"
    $hOld = Hash "$Dir\old24.ddup"

    # A bad area: rescue mode with the temporary file; exit 3, warning with the ranges, the image verifies, zeros exactly there.
    $env:DDUP_TEST_BAD = $bad
    Check 'T24 bad area: exit 3, rescue mode, warning with the ranges, no restart advice' (((B24 'k2') -eq 3) -and (LogHas "$Dir\k2.log" 'Rescue mode') -and (LogHas "$Dir\k2.log" 'temporary file next to the image') -and (LogHas "$Dir\k2.log" 'These areas are zeros in the image') -and (LogHas "$Dir\k2.log" 'offset 5242880: 3') -and -not (LogHas "$Dir\k2.log" 'restart'))
    $d = LastDiag
    Check 'T24 bad area: passes 1-3 ran, temporary file made and gone, RESULT partial' ($d.Contains('pass 1 (fast copy) started') -and $d.Contains('pass 3 (scrape) started') -and $d.Contains('temporary file created') -and $d.Contains('RESULT: partial: 3584 bytes lost in 1 areas') -and (NoTemp24 'k2'))
    Check 'T24 bad area: image verifies, restore gives zeros exactly at the lost range' ((Verify24 'k2') -and ((Restored24 'k2') -eq $hBad))
    Check 'T24 bad area, compressed and encrypted: exit 3, verifies, same data' (((Run @('backup',"`"$src`"","`"$Dir\k3.ddup`"",'--password','p24','--lang','en','--log',"`"$Dir\k3.log`"")) -eq 3) -and ((Run @('verify',"`"$Dir\k3.ddup`"",'--password','p24')) -eq 0) -and ((Run @('restore',"`"$Dir\k3.ddup`"","`"$Dir\k3.out`"",'--password','p24')) -eq 0) -and ((Hash "$Dir\k3.out") -eq $hBad) -and (NoTemp24 'k3'))
    Remove-Item "$Dir\k3.out","$Dir\k3.ddup" -ErrorAction SilentlyContinue

    # Budget 0: pass 1 only; T26: the failure skips 64 MiB at once (here: to the end of the source).
    Check 'T24 --rescue-budget 0: exit 3, zeros from the failure to the end (64 MiB skip), no pass 2' (((B24 'k5' @('--rescue-budget','0')) -eq 3) -and ((Restored24 'k5') -eq (HashZeroed 5242880 ($srcLen - 5242880))) -and (LogHas "$Dir\k5.log" 'not read because of the time limit') -and -not (LastDiag).Contains('pass 2 (trim) started') -and (NoTemp24 'k5'))

    # No room for the temporary file: one pass in order straight into the image, a warning; the result is the same here.
    $env:DDUP_TEST_SIDE_FREE = '0'
    Check 'T24 no room for the temporary file: exit 3, warning, image verifies, same zeros' (((B24 'k6') -eq 3) -and (LogHas "$Dir\k6.log" 'no room for the temporary file') -and (Verify24 'k6') -and ((Restored24 'k6') -eq $hBad) -and -not (LastDiag).Contains('temporary file created') -and (NoTemp24 'k6'))
    Check 'T24 no room, budget 0: exit 3, the failed chunk and the 64 MiB skip after it are zeros' (((B24 'k7' @('--rescue-budget','0')) -eq 3) -and ((Restored24 'k7') -eq (HashZeroed 5242880 ($srcLen - 5242880))) -and (LogHas "$Dir\k7.log" 'no room for the temporary file'))
    Remove-Item Env:\DDUP_TEST_SIDE_FREE; $env:DDUP_TEST_SIDE_NOSPARSE = '1'
    Check 'T24 no sparse files: the full-size temporary file fits, exit 3, same zeros' (((B24 'k8') -eq 3) -and (LastDiag).Contains('no sparse files') -and ((Restored24 'k8') -eq $hBad) -and (NoTemp24 'k8'))
    Remove-Item Env:\DDUP_TEST_SIDE_NOSPARSE
    Remove-Item "$Dir\k2.ddup","$Dir\k5.ddup","$Dir\k6.ddup","$Dir\k7.ddup","$Dir\k8.ddup" -ErrorAction SilentlyContinue

    # Cancelled in pass 1 and failed (source gone in rescue mode): no image, no temporary file, the older image is kept and verifies.
    Copy-Item "$Dir\old24.ddup" "$Dir\k9.ddup"
    $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T24 cancelled in rescue mode: exit 1, older image kept, no temporary files' (((B24 'k9') -eq 1) -and ((Hash "$Dir\k9.ddup") -eq $hOld) -and (NoTemp24 'k9') -and (LastDiag).Contains('RESULT: cancelled'))
    Remove-Item Env:\DDUP_TEST_CANCEL_AT; $env:DDUP_TEST_LOST = '31457280'
    Check 'T24 source gone in rescue mode: exit 1, a source problem, not an image write error' (((B24 'k9') -eq 1) -and (LogHas "$Dir\k9.log" 'Could not read the source') -and (LogHas "$Dir\k9.log" $hint) -and -not (LogHas "$Dir\k9.log" 'Could not write the image') -and -not (LogHas "$Dir\k9.log" 'No space left'))
    Check 'T24 source gone in rescue mode: older image kept and verifies, no temporary files' (((Hash "$Dir\k9.ddup") -eq $hOld) -and (Verify24 'k9') -and (NoTemp24 'k9'))
    Remove-Item Env:\DDUP_TEST_BAD
    Check 'T24 source gone, no rescue mode yet: a source problem, older image kept' (((B24 'k9') -eq 1) -and (LogHas "$Dir\k9.log" 'Could not read the source') -and -not (LogHas "$Dir\k9.log" 'Could not write the image') -and ((Hash "$Dir\k9.ddup") -eq $hOld) -and (NoTemp24 'k9'))
    Remove-Item Env:\DDUP_TEST_LOST
    # A real write error of the image file is still reported as before.
    $env:DDUP_TEST_IMAGE_FAIL = '5000000'
    Check 'T24 drive full: still an image write error, older image kept' (((B24 'k9') -eq 1) -and (LogMatch "$Dir\k9.log" 'No space left on .* while writing the image .*k9\.ddup') -and ((Hash "$Dir\k9.ddup") -eq $hOld) -and (NoTemp24 'k9'))
    Remove-Item Env:\DDUP_TEST_IMAGE_FAIL

    # A temporary file left by a crashed run is removed at the next start of the same backup.
    [IO.File]::WriteAllBytes("$Dir\k9.ddup.partial.rescue.tmp", [byte[]](1..200))
    Check 'T24 leftover temporary file removed at the next backup, exit 0' (((B24 'k9') -eq 0) -and (NoTemp24 'k9') -and (LastDiag).Contains('left behind and is deleted') -and ((Restored24 'k9') -eq $h))
    Remove-Item "$Dir\k9.ddup" -ErrorAction SilentlyContinue

    # Snapshots: the error comes after a part was read from the snapshot; the program deletes it, locks the volume; rule C: warning, exit 3.
    [IO.File]::WriteAllBytes($snap24, (Patched @(,@($MiB, $MiB, 0xAA))))
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_SNAPFILE = $snap24; $env:DDUP_TEST_VSS_OLDFREE = "$(2 * $MiB):$(2 * $MiB)"; $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$MiB"
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'
    Check 'T24 mixed volume: exit 3, snapshot deleted, volume locked, one warning naming it' (((B24 'k10') -eq 3) -and (LogHas "$Dir\k10.log" 'is deleted') -and (LogHas "$Dir\k10.log" 'Volume T: is locked until the end of the job') -and ((Count "$Dir\k10.log" 'was read partly from a snapshot and partly directly') -eq 2))
    $d = LastDiag
    Check 'T24 mixed volume: RESULT partial, may be inconsistent; unlocked at the end' ($d.Contains('RESULT: partial: 0 bytes lost in 0 areas, the copy may be inconsistent (a volume was read partly from a snapshot and partly directly)') -and $d.Contains('T: - unlocked'))
    Check 'T24 mixed volume: image = the snapshot before the error (its free chunks), live data after it' ((Verify24 'k10') -and ((Restored24 'k10') -eq $hHealthy))
    Remove-Item "$Dir\k10.ddup" -ErrorAction SilentlyContinue
    foreach ($v in 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_VSS_NEWFREE') { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }

    # The command line reads the health of the source before the job: bad -> no snapshots for a backup, the estimate counts the temporary file.
    $env:DDUP_TEST_CLI_HEALTH = 'bad'
    Check 'T24 CLI health bad, backup: no snapshot, one line why, the estimate names the temporary file' (((B24 'k11') -eq 0) -and (LogHas "$Dir\k11.log" 'health of the source disk is bad') -and -not (LogHas "$Dir\k11.log" 'Creating a snapshot') -and (LogHas "$Dir\k11.log" 'rescue mode needs up to') -and (LastDiag).Contains('the command line read the health of the source: bad'))
    $env:DDUP_TEST_CLI_HEALTH = 'ok'
    Check 'T24 CLI health good, backup: snapshot as before, estimate unchanged' (((B24 'k11') -eq 0) -and (LogHas "$Dir\k11.log" 'Creating a snapshot of volume T:') -and -not (LogHas "$Dir\k11.log" 'rescue mode needs') -and -not (LogHas "$Dir\k11.log" 'health of the source disk is bad'))
    $env:DDUP_TEST_CLI_HEALTH = 'bad'
    Check 'T24 CLI health bad, clone: no snapshot, volume locked' (((Run @('clone',"`"$src`"","`"$Dir\k12.out`"",'--lang','en','--log',"`"$Dir\k12.log`"")) -eq 0) -and (LogHas "$Dir\k12.log" 'health of the source disk is bad') -and (LogHas "$Dir\k12.log" 'is locked until the end of the job') -and -not (LogHas "$Dir\k12.log" 'Creating a snapshot'))
    Remove-Item "$Dir\k11.ddup","$Dir\k12.out" -ErrorAction SilentlyContinue
    Remove-Item Env:\DDUP_TEST_CLI_HEALTH

    # Unit checks.
    $stCode = Run @('backuprescue-selftest',"`"$Dir`"",'--log',"`"$Dir\brst.log`"")
    Get-Content "$Dir\brst.log" | Where-Object { $_ -match '^(FAIL|      )' }
    Check 'T24 backup rescue self-test: source errors, zero windows, space, one-window passes, leftover' (($stCode -eq 0) -and (LogHas "$Dir\brst.log" 'selftest OK'))
} finally {
    foreach ($v in $t24hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    Remove-Item "$Dir\maps24" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\k*.ddup","$Dir\k*.out","$Dir\k*.tmp","$Dir\k*.partial","$Dir\old24.ddup",$snap24 -Force -ErrorAction SilentlyContinue
}
"      T24 section: $($t24sw.ElapsedMilliseconds) ms"

# --- T25 cli and ui ---
# Command line texts for data loss, usage lines, and the demo frames of the window (rescue mode, resume). Russian text is built from code points
# (this script stays ASCII-only).
$t25sw = [Diagnostics.Stopwatch]::StartNew()
$t25hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE'
function U8($f) { if (Test-Path $f) { [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) } else { '' } }
function Ru([string]$esc) { [regex]::Unescape($esc) }
$ruLoss = Ru '\u0417\u0430\u0432\u0435\u0440\u0448\u0435\u043d\u043e \u0441 \u043f\u043e\u0442\u0435\u0440\u044f\u043c\u0438 \u0434\u0430\u043d\u043d\u044b\u0445'      # finished with data loss
$ruExit3 = Ru '\u041a\u043e\u0434 \u0432\u044b\u0445\u043e\u0434\u0430 3'                                                                            # exit code 3
$ruRescue = Ru '\u0420\u0435\u0436\u0438\u043c \u0441\u043f\u0430\u0441\u0435\u043d\u0438\u044f'                                                       # rescue mode
function C25($name, $lang, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang',$lang,'--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
try {
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = "$Dir\maps25"
    New-Item -ItemType Directory -Force "$Dir\maps25" | Out-Null

    # Clean job: the plain OK line, exit 0, no data loss line.
    Check 'T25 clean clone: OK line, exit 0, no data loss line' (((C25 't25a' 'en') -eq 0) -and (LogMatch "$Dir\t25a.log" '(?m)^OK  \d') -and -not (LogHas "$Dir\t25a.log" 'Finished with data loss') -and -not (LogHas "$Dir\t25a.log" 'Warnings ('))

    # Warnings only (zeros for an unreadable sector, not rescue mode): as in 2.3.3, OK line and exit 0.
    Remove-Item Env:\DDUP_TEST_RESCUE
    $env:DDUP_TEST_FAIL_READ = '20971620'; $env:DDUP_TEST_FAIL_READ_CODE = '23'
    Check 'T25 backup with warnings only: summary and OK line, exit 0, no data loss line' (((Run @('backup',"`"$src`"","`"$Dir\t25w.ddup`"",'--lang','en','--log',"`"$Dir\t25w.log`"")) -eq 0) -and (LogMatch "$Dir\t25w.log" 'Warnings \(1\):') -and (LogMatch "$Dir\t25w.log" '(?m)^OK  \d') -and -not (LogHas "$Dir\t25w.log" 'Finished with data loss'))
    Remove-Item Env:\DDUP_TEST_FAIL_READ; Remove-Item Env:\DDUP_TEST_FAIL_READ_CODE
    Remove-Item "$Dir\t25w.ddup" -ErrorAction SilentlyContinue
    $env:DDUP_TEST_RESCUE = '1'

    # Data lost (rescue mode): exit 3, its own line before the warning summary, no OK line.
    $env:DDUP_TEST_BAD = '5243000:3000:5'
    $c = C25 't25b' 'en'; $t = U8 "$Dir\t25b.log"
    Check 'T25 data loss (en): exit 3, own line, no OK line' (($c -eq 3) -and $t.Contains('Finished with data loss') -and -not (LogMatch "$Dir\t25b.log" '(?m)^OK  '))
    Check 'T25 data loss (en): the line comes before the warning summary' (($t.IndexOf('Finished with data loss') -ge 0) -and ($t.IndexOf('Finished with data loss') -lt $t.IndexOf('Warnings (')))
    $c = C25 't25c' 'ru'; $t = U8 "$Dir\t25c.log"
    Check 'T25 data loss (ru): exit 3, own line, no OK line' (($c -eq 3) -and $t.Contains($ruLoss) -and -not (LogMatch "$Dir\t25c.log" '(?m)^OK  '))
    Remove-Item Env:\DDUP_TEST_BAD

    # Usage: the three options and exit code 3, both languages.
    $c = Run @('--lang','en','--log',"`"$Dir\t25u1.log`""); $t = U8 "$Dir\t25u1.log"
    Check 'T25 usage (en): exit 2, --resume, --resume-changed, --rescue-budget, exit code 3' (($c -eq 2) -and $t.Contains('--resume ') -and $t.Contains('--resume-changed') -and $t.Contains('--rescue-budget') -and $t.Contains('Exit code 3'))
    $c = Run @('--lang','ru','--log',"`"$Dir\t25u2.log`""); $t = U8 "$Dir\t25u2.log"
    Check 'T25 usage (ru): exit 2, --resume, --resume-changed, --rescue-budget, exit code 3' (($c -eq 2) -and $t.Contains('--resume ') -and $t.Contains('--resume-changed') -and $t.Contains('--rescue-budget') -and $t.Contains($ruExit3) -and $t.Contains($ruRescue))
} finally {
    foreach ($v in $t25hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    Remove-Item "$Dir\maps25" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\t25*.out","$Dir\t25*.ddup" -Force -ErrorAction SilentlyContinue
}

# Demo frames of the window: each renders a non-empty PNG without an exception, in both languages.
$shotDir = "$Dir\shots25"
New-Item -ItemType Directory -Force $shotDir | Out-Null
foreach ($lang in 'en','ru') {
    foreach ($frame in 'rescue','rescuedone','resume','resumechanged') {
        $png = "$shotDir\$frame-$lang.png"
        $code = Run @('--screenshot',"`"$png`"",'run',$lang,$frame)
        Check "T25 frame run $frame ($lang): exit 0, non-empty PNG" (($code -eq 0) -and (Test-Path $png) -and ((Get-Item $png).Length -gt 5000))
    }
}
Remove-Item $shotDir -Recurse -Force -ErrorAction SilentlyContinue
"      T25 section: $($t25sw.ElapsedMilliseconds) ms"

# --- T27 stats ---
# Anonymous usage statistics. A local receiver stands in for the server; the test build refuses every other address, and keeps its
# settings in files (DDUP_TEST_STATS_DIR), never in the registry. Nothing here leaves this computer.
$t27sw = [Diagnostics.Stopwatch]::StartNew()
$t27hooks = 'DDUP_TEST_STATS_URL','DDUP_TEST_STATS_DIR','DISKDUPLICATOR_NO_STATS','DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_FAIL_READ','DDUP_TEST_FAIL_READ_CODE','DDUP_TEST_TRANSIENT_READ','DDUP_TEST_TRANSIENT_READ_TIMES','DDUP_TEST_RETRY_MS'
$sx = "$Dir\sx27"; $st27 = "$Dir\st27"
New-Item -ItemType Directory -Force $sx, $st27 | Out-Null
$stcp = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $stcp.Start(); $sport = $stcp.LocalEndpoint.Port
$sxScript = {
    param($lst, $out)
    $n = 0
    while ($true) {
        try { $c = $lst.AcceptTcpClient() } catch { break }
        try {
            $ns = $c.GetStream(); $ms = New-Object IO.MemoryStream; $buf = New-Object byte[] 4096
            $hdrEnd = -1; $need = -1
            while ($true) {
                $r = $ns.Read($buf, 0, $buf.Length); if ($r -le 0) { break }
                $ms.Write($buf, 0, $r)
                $all = $ms.ToArray(); $txt = [Text.Encoding]::ASCII.GetString($all)
                if ($hdrEnd -lt 0) {
                    $hdrEnd = $txt.IndexOf("`r`n`r`n")
                    if ($hdrEnd -ge 0) { $m = [regex]::Match($txt.Substring(0, $hdrEnd), '(?im)^Content-Length:\s*(\d+)'); $need = $hdrEnd + 4 + [int]$m.Groups[1].Value }
                }
                if ($hdrEnd -ge 0 -and $all.Length -ge $need) { break }
            }
            $all = $ms.ToArray(); $n++
            $nm = '{0:D6}' -f $n
            [IO.File]::WriteAllBytes("$out\$nm.hdr", $all[0..($hdrEnd - 1)])
            [IO.File]::WriteAllBytes("$out\$nm.body", $all[($hdrEnd + 4)..($all.Length - 1)])
            $b = [Text.Encoding]::ASCII.GetBytes('{"ok":true}')
            $h = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: application/json`r`nContent-Length: $($b.Length)`r`nConnection: close`r`n`r`n")
            $ns.Write($h, 0, $h.Length); $ns.Write($b, 0, $b.Length); $ns.Flush()
        } catch { }
        try { $c.Close() } catch { }
    }
}
$srs = [runspacefactory]::CreateRunspace(); $srs.Open()
$sps = [powershell]::Create(); $sps.Runspace = $srs
[void]$sps.AddScript($sxScript).AddArgument($stcp).AddArgument($sx)
$sasync = $sps.BeginInvoke()
# a receiver that accepts and never answers
$ltcp = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $ltcp.Start(); $lport = $ltcp.LocalEndpoint.Port
$slowScript = { param($lst) $keep = @(); while ($true) { try { $keep += $lst.AcceptTcpClient() } catch { break } } }
$lrs = [runspacefactory]::CreateRunspace(); $lrs.Open()
$lps = [powershell]::Create(); $lps.Runspace = $lrs
[void]$lps.AddScript($slowScript).AddArgument($ltcp)
$lasync = $lps.BeginInvoke()

function S27Clear { Get-ChildItem $sx -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue }
function S27State([bool]$ack, [string]$on) {
    Remove-Item "$st27\*" -Force -ErrorAction SilentlyContinue
    if ($ack) { [IO.File]::WriteAllText("$st27\StatsNotice", '1') }
    if ($on) { [IO.File]::WriteAllText("$st27\StatsOn", $on) }
}
function S27Reqs {
    $o = @()
    foreach ($f in @(Get-ChildItem $sx -Filter '*.body' | Sort-Object Name)) {
        $h = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes(($f.FullName -replace '\.body$', '.hdr')))
        $t = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($f.FullName))
        $d = $null; try { $d = $jsr.DeserializeObject($t) } catch { }
        $o += ,@{ hdr = $h; text = $t; doc = $d; route = [regex]::Match($h, '^POST (\S+) HTTP').Groups[1].Value }
    }
    , $o
}
$s27kinds = 'job_ok','job_partial','job_failed','job_cancelled','device_lost','crash'; $s27modes = 'backup','restore','clone','verify'
# the server's validation rules (server/src/index.js), applied to what the program sent
function S27ValidPing($r) {
    $d = $r.doc
    ($r.route -eq '/v1/ping') -and ($d -ne $null) -and ($d.Count -eq 4) -and ($d['id'] -match '^[0-9a-f]{32}$') -and ($d['v'] -match '^\d{1,3}\.\d{1,3}\.\d{1,3}$') -and
        ($d['os'].Length -gt 0) -and ($d['os'].Length -le 80) -and ($d['lang'] -match '^[a-z]{2}$') -and ($r.hdr -match '(?im)^Content-Type:\s*application/json')
}
function S27ValidEvent($r) {
    $d = $r.doc
    if (-not (($r.route -eq '/v1/event') -and ($d -ne $null) -and ($d.Count -eq 6))) { return $false }
    ($d['id'] -match '^[0-9a-f]{32}$') -and ($d['v'] -match '^\d{1,3}\.\d{1,3}\.\d{1,3}$') -and ($s27kinds -contains $d['kind']) -and
        (($d['mode'] -eq $null) -or ($s27modes -contains $d['mode'])) -and (($d['code'] -eq $null) -or ($d['code'] -is [int])) -and
        ($d['detail'] -is [string]) -and ($d['detail'].Length -le 300) -and ($d['detail'] -cmatch '^[a-z0-9_.:<>=,+ -]*$') -and ($r.hdr -match '(?im)^Content-Type:\s*application/json')
}
function S27Ev($reqs) { , @($reqs | Where-Object { $_.route -eq '/v1/event' }) }
function S27Pg($reqs) { , @($reqs | Where-Object { $_.route -eq '/v1/ping' }) }
$s27all = @()      # every request of every scenario, for the leak check
function S27Job([string]$name, [string[]]$a) {
    S27Clear
    $code = Run $a
    $r = S27Reqs
    $script:s27all += $r
    @{ code = $code; reqs = $r }
}
try {
    $env:DDUP_TEST_STATS_URL = "http://127.0.0.1:$sport"
    $env:DDUP_TEST_STATS_DIR = $st27
    $s27img = "$Dir\Stats Image Name.ddup"

    # the self-test: id format, JSON escaping, the detail whitelist, the kind mapping, the on/off rules
    Check 'T27 stats-selftest' (((Run @('stats-selftest','--log',"`"$Dir\t27st.log`"")) -eq 0) -and (LogHas "$Dir\t27st.log" 'selftest OK'))

    # acknowledged, on by default: a good backup sends exactly one ping and one event
    S27State $true $null
    $r = S27Job 'ok' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27a.log`"")
    $pg = S27Pg $r.reqs; $ev = S27Ev $r.reqs
    Check 'T27 good backup: exit 0, exactly one ping and one event' (($r.code -eq 0) -and ($r.reqs.Count -eq 2) -and ($pg.Count -eq 1) -and ($ev.Count -eq 1))
    Check 'T27 ping: valid for the server (id, v, os, lang), JSON' ($pg.Count -eq 1 -and (S27ValidPing $pg[0]))
    Check 'T27 event: valid for the server, job_ok, backup, no code' ($ev.Count -eq 1 -and (S27ValidEvent $ev[0]) -and $ev[0].doc['kind'] -eq 'job_ok' -and $ev[0].doc['mode'] -eq 'backup' -and $ev[0].doc['code'] -eq $null)
    Check 'T27 ping and event carry the same stored id' (($pg.Count -eq 1) -and ($ev.Count -eq 1) -and ($pg[0].doc['id'] -eq $ev[0].doc['id']) -and ($pg[0].doc['id'] -eq ([IO.File]::ReadAllText("$st27\StatsId").Trim())))
    Check 'T27 user agent has only the program name and version' (($pg.Count -eq 1) -and ($pg[0].hdr -match '(?im)^User-Agent:\s*DiskDuplicator/\d+\.\d+\.\d+\s*$'))
    $s27id = if ($pg.Count -eq 1) { $pg[0].doc['id'] } else { '' }
    "      ping:  $(if ($pg.Count -eq 1) { $pg[0].text })"
    "      event: $(if ($ev.Count -eq 1) { $ev[0].text })"
    Remove-Item $s27img -ErrorAction SilentlyContinue
    # the same id the next time
    $r = S27Job 'ok2' @('verify',"`"$Dir\b.ddup`"",'--lang','ru','--log',"`"$Dir\t27b.log`"")
    $pg = S27Pg $r.reqs; $ev = S27Ev $r.reqs
    Check 'T27 verify (ru): ping lang ru, event job_ok/verify, same id as before' (($r.code -eq 0) -and ($pg.Count -eq 1) -and ($ev.Count -eq 1) -and $pg[0].doc['lang'] -eq 'ru' -and $ev[0].doc['kind'] -eq 'job_ok' -and $ev[0].doc['mode'] -eq 'verify' -and $pg[0].doc['id'] -eq $s27id -and (S27ValidEvent $ev[0]))

    # a failed job: job_failed with the Win32 code (error 1450 that never ends)
    $env:DDUP_TEST_RETRY_MS = '20'; $env:DDUP_TEST_TRANSIENT_READ = '20971620'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '1000000'
    $r = S27Job 'fail' @('clone',"`"$src`"","`"$Dir\t27c.out`"",'--lang','en','--log',"`"$Dir\t27c.log`"")
    $ev = S27Ev $r.reqs
    Check 'T27 failed clone: exit 1, one event job_failed with code 1450' (($r.code -eq 1) -and ($ev.Count -eq 1) -and (S27ValidEvent $ev[0]) -and $ev[0].doc['kind'] -eq 'job_failed' -and $ev[0].doc['mode'] -eq 'clone' -and $ev[0].doc['code'] -eq 1450)
    Check 'T27 failed clone: detail has the exception type, no message text' (($ev.Count -eq 1) -and $ev[0].doc['detail'].Contains('type:diskioexception') -and $ev[0].doc['detail'].Contains('src:file') -and -not $ev[0].doc['detail'].Contains('target'))
    Remove-Item Env:\DDUP_TEST_TRANSIENT_READ, Env:\DDUP_TEST_TRANSIENT_READ_TIMES, Env:\DDUP_TEST_RETRY_MS
    # a missing source: job_failed without a code
    $r = S27Job 'missing' @('backup',"`"$Dir\no such source.img`"","`"$Dir\t27d.ddup`"",'--lang','en','--log',"`"$Dir\t27d.log`"")
    $ev = S27Ev $r.reqs
    Check 'T27 missing source: exit 1, job_failed, valid' (($r.code -eq 1) -and ($ev.Count -eq 1) -and (S27ValidEvent $ev[0]) -and $ev[0].doc['kind'] -eq 'job_failed' -and $ev[0].doc['mode'] -eq 'backup')

    # a disk that vanished: device_lost with error 433
    $env:DDUP_TEST_FAIL_READ = '20971620'
    $r = S27Job 'lost' @('clone',"`"$src`"","`"$Dir\t27e.out`"",'--lang','en','--log',"`"$Dir\t27e.log`"")
    $ev = S27Ev $r.reqs
    Check 'T27 source lost: exit 1, one event device_lost with code 433' (($r.code -eq 1) -and ($ev.Count -eq 1) -and (S27ValidEvent $ev[0]) -and $ev[0].doc['kind'] -eq 'device_lost' -and $ev[0].doc['code'] -eq 433)
    Remove-Item Env:\DDUP_TEST_FAIL_READ

    # data lost (rescue mode): exit 3, job_partial with the order of magnitude of what was lost
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = "$Dir\maps27"; $env:DDUP_TEST_BAD = '5243000:3000:5'
    New-Item -ItemType Directory -Force "$Dir\maps27" | Out-Null
    $r = S27Job 'partial' @('clone',"`"$src`"","`"$Dir\t27f.out`"",'--lang','en','--log',"`"$Dir\t27f.log`"")
    $ev = S27Ev $r.reqs
    Check 'T27 data loss: exit 3, one event job_partial, lost<1mb, rescue' (($r.code -eq 3) -and ($ev.Count -eq 1) -and (S27ValidEvent $ev[0]) -and $ev[0].doc['kind'] -eq 'job_partial' -and $ev[0].doc['detail'].Contains('lost<1mb') -and $ev[0].doc['detail'].Contains('rescue') -and $ev[0].doc['code'] -eq $null)
    "      event: $(if ($ev.Count -eq 1) { $ev[0].text })"

    # switched off: nothing is sent, the job is not affected
    Remove-Item Env:\DDUP_TEST_RESCUE, Env:\DDUP_TEST_MAPDIR, Env:\DDUP_TEST_BAD
    $r = S27Job 'nostats' @('backup',"`"$src`"","`"$s27img`"",'--no-stats','--lang','en','--log',"`"$Dir\t27g.log`"")
    Check '--no-stats: job ok, nothing sent' (($r.code -eq 0) -and ($r.reqs.Count -eq 0))
    Remove-Item $s27img -ErrorAction SilentlyContinue
    $env:DISKDUPLICATOR_NO_STATS = '1'
    $r = S27Job 'envoff' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27h.log`"")
    Check 'T27 DISKDUPLICATOR_NO_STATS=1: job ok, nothing sent' (($r.code -eq 0) -and ($r.reqs.Count -eq 0))
    Remove-Item $s27img -ErrorAction SilentlyContinue
    Remove-Item Env:\DISKDUPLICATOR_NO_STATS
    S27State $false $null     # nothing stored: the first start of a new installation
    $r = S27Job 'noack' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27i.log`"")
    Check 'T27 fresh state, no notice exists: job ok, ping and event sent, id made' (($r.code -eq 0) -and ($r.reqs.Count -eq 2) -and (Test-Path "$st27\StatsId"))
    Remove-Item $s27img -ErrorAction SilentlyContinue
    S27State $true 'off'
    $r = S27Job 'setoff' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27j.log`"")
    Check 'T27 setting turned off in Options: job ok, nothing sent' (($r.code -eq 0) -and ($r.reqs.Count -eq 0))
    Remove-Item $s27img -ErrorAction SilentlyContinue
    S27State $true $null
    # no ping for commands that are not jobs, nor for wrong arguments
    $r = S27Job 'usage' @('--lang','en','--log',"`"$Dir\t27k.log`"")
    Check 'T27 usage text: exit 2, mentions --no-stats, nothing sent' (($r.code -eq 2) -and (LogHas "$Dir\t27k.log" '--no-stats') -and ($r.reqs.Count -eq 0))
    $r = S27Job 'list' @('stats-selftest','--log',"`"$Dir\t27l.log`"")
    Check 'T27 self-test command sends nothing' ($r.reqs.Count -eq 0)

    # the test build never talks to anything but the loopback address in DDUP_TEST_STATS_URL
    $env:DDUP_TEST_STATS_URL = 'http://example.com'
    $r = S27Job 'refuse1' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27m.log`"")
    Check 'T27 test build: a non-loopback override is refused (job ok, nothing received)' (($r.code -eq 0) -and ($r.reqs.Count -eq 0))
    Remove-Item $s27img -ErrorAction SilentlyContinue
    Remove-Item Env:\DDUP_TEST_STATS_URL
    $r = S27Job 'refuse2' @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27n.log`"")
    Check 'T27 test build: no override address means no sending at all' (($r.code -eq 0) -and ($r.reqs.Count -eq 0))
    Remove-Item $s27img -ErrorAction SilentlyContinue

    # a server that is down, or that never answers: the exit code is the same, little time is added
    $swBase = [Diagnostics.Stopwatch]::StartNew()
    $env:DISKDUPLICATOR_NO_STATS = '1'
    $c0 = Run @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27o.log`"")
    $baseMs = $swBase.ElapsedMilliseconds
    Remove-Item Env:\DISKDUPLICATOR_NO_STATS; Remove-Item $s27img -ErrorAction SilentlyContinue
    $env:DDUP_TEST_STATS_URL = "http://127.0.0.1:$lport"
    $swSlow = [Diagnostics.Stopwatch]::StartNew()
    $c1 = Run @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27p.log`"")
    $slowMs = $swSlow.ElapsedMilliseconds
    Remove-Item $s27img -ErrorAction SilentlyContinue
    "      job without stats $baseMs ms, with a server that never answers $slowMs ms"
    Check 'T27 server never answers: same exit code, less than 3 s added' (($c0 -eq 0) -and ($c1 -eq 0) -and ($slowMs -lt $baseMs + 3000))
    $stcp2 = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $stcp2.Start(); $deadPort = $stcp2.LocalEndpoint.Port; $stcp2.Stop()
    $env:DDUP_TEST_STATS_URL = "http://127.0.0.1:$deadPort"
    $swDead = [Diagnostics.Stopwatch]::StartNew()
    $c2 = Run @('backup',"`"$src`"","`"$s27img`"",'--lang','en','--log',"`"$Dir\t27q.log`"")
    $deadMs = $swDead.ElapsedMilliseconds
    Remove-Item $s27img -ErrorAction SilentlyContinue
    "      with nobody listening $deadMs ms"
    Check 'T27 nobody listens: same exit code, less than 3 s added' (($c2 -eq 0) -and ($deadMs -lt $baseMs + 3000))
    $env:DDUP_TEST_STATS_URL = "http://127.0.0.1:$lport"
    $env:DDUP_TEST_TRANSIENT_READ = '20971620'; $env:DDUP_TEST_TRANSIENT_READ_TIMES = '1000000'; $env:DDUP_TEST_RETRY_MS = '20'
    $c3 = Run @('clone',"`"$src`"","`"$Dir\t27r.out`"",'--lang','en','--log',"`"$Dir\t27r.log`"")
    Check 'T27 server never answers, failed job: still exit 1' ($c3 -eq 1)

    # privacy: nothing of this computer in any request
    $leak = @()
    $needles = @($Dir, 'Stats Image Name', 'no such source', 'src.img', 'a.ddup', 'b.ddup', 'target', 'Ivan')
    $leaf = Split-Path $Dir -Leaf; if ($leaf.Length -ge 4) { $needles += $leaf }
    foreach ($q in $s27all) {
        foreach ($n in $needles) { if ($q.text.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $q.hdr.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $leak += $n } }
        foreach ($n in @($env:USERNAME, $env:COMPUTERNAME)) {
            if ($n -and $n.Length -ge 2 -and ($q.text + $q.hdr) -match ('(?i)(?<![\p{L}\p{N}])' + [regex]::Escape($n) + '(?![\p{L}\p{N}])')) { $leak += $n }
        }
    }
    Check "T27 privacy: no folder, file name, user or computer name in $($s27all.Count) requests" (($s27all.Count -ge 12) -and ($leak.Count -eq 0))
    if ($leak.Count -gt 0) { "      leaked: $($leak -join ', ')" }
    Check 'T27 every request is plain ASCII with the six or four fields only' (@($s27all | Where-Object { $_.text -match '[^\x20-\x7E]' -or $_.doc -eq $null -or ($_.doc.Count -ne 4 -and $_.doc.Count -ne 6) }).Count -eq 0)

    # the release exe knows the statistics host
    $relExe = Join-Path $PSScriptRoot '..\dist\DiskDuplicator.exe'
    if (Test-Path $relExe) {
        $rb = [IO.File]::ReadAllBytes($relExe)
        # T29: a UTF-16 string of the #US heap may start at an odd offset: both alignments.
        $ru16 = [Text.Encoding]::Unicode.GetString($rb) + "`n" + [Text.Encoding]::Unicode.GetString($rb, 1, $rb.Length - 1)
        Check 'T27 release exe has the statistics host' ($ru16.Contains('disk-duplicator-stats.webstep-677.workers.dev'))
    }
} finally {
    foreach ($v in $t27hooks) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue }
    try { $stcp.Stop() } catch { }
    try { $ltcp.Stop() } catch { }
    try { $stcp2.Stop() } catch { }
    Remove-Item $sx, $st27, "$Dir\maps27" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\t27*.out", "$Dir\t27*.ddup", $s27img -Force -ErrorAction SilentlyContinue
}

# Demo frames: the Options with the statistics switch, both languages.
$shotDir27 = "$Dir\shots27"
New-Item -ItemType Directory -Force $shotDir27 | Out-Null
foreach ($lang in 'en','ru') {
    foreach ($fr in @(@('backup','options'), @('clone','options'))) {
        $png = "$shotDir27\$($fr[0])-$($fr[1])-$lang.png"
        $code = Run @('--screenshot',"`"$png`"",$fr[0],$lang,$fr[1])
        Check "T27 frame $($fr[0]) $($fr[1]) ($lang): exit 0, non-empty PNG" (($code -eq 0) -and (Test-Path $png) -and ((Get-Item $png).Length -gt 5000))
    }
}
Remove-Item $shotDir27 -Recurse -Force -ErrorAction SilentlyContinue
"      T27 section: $($t27sw.ElapsedMilliseconds) ms"
# --- T26 audit fixes ---
# Audit A2 of rescue mode. New hooks: DDUP_TEST_VSS_SNAPFAIL=1: the snapshot of the pretend volume cannot be made;
# DDUP_TEST_VSS_LABEL = a label of the pretend volume, which then has no letter; DDUP_TEST_ANSWER_MS: asking the device after a
# media error "takes" this long; DDUP_TEST_BUDGET_MS: the time budget in ms; DDUP_TEST_MARKER_SWAP=1: another program overwrites
# sector 0 of the target between the resume check and the open.
$t26sw = [Diagnostics.Stopwatch]::StartNew()
$t26hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER','DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE','DDUP_TEST_VSS_LOCK','DDUP_TEST_VSS_SNAPFAIL','DDUP_TEST_VSS_LABEL','DDUP_TEST_HEALTH','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_ANSWER_MS','DDUP_TEST_BUDGET_MS','DDUP_TEST_MARKER_SWAP','DDUP_TEST_FAIL_WRITE','DDUP_TEST_FAIL_REOPEN','DDUP_TEST_WAIT_MS','DDUP_TEST_CLI_HEALTH'
$maps26 = "$Dir\maps26"
function Maps26 { @(Get-ChildItem $maps26 -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
function C26($name, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function B26($name, [string[]]$more) { $a = @('backup',"`"$src`"","`"$Dir\$name.ddup`"",'--no-compress','--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function Restored26($name) { Remove-Item "$Dir\$name.rout" -ErrorAction SilentlyContinue; if ((Run @('restore',"`"$Dir\$name.ddup`"","`"$Dir\$name.rout`"")) -ne 0) { return 'restore failed' }; $x = Hash "$Dir\$name.rout"; Remove-Item "$Dir\$name.rout"; $x }
function Unset26([string[]]$names) { foreach ($v in $names) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
$snap26 = "$Dir\snap26.img"
[IO.File]::WriteAllBytes($snap26, (Patched @(,@($MiB, $MiB, 0xAA))))
try {
    New-Item -ItemType Directory -Force $maps26 | Out-Null
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $maps26
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_SNAPFILE = $snap26; $env:DDUP_TEST_VSS_OLDFREE = "$(2 * $MiB):$(2 * $MiB)"; $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$(2 * $MiB)"

    # F1/F6, rule D for a backup: bad health, the lock holds: no snapshot, no warning, exit 0, the image holds the live data.
    $env:DDUP_TEST_HEALTH = 'bad'
    Check 'T26 bad health, backup, lock OK: locked, no snapshot, no warning, exit 0' (((B26 'w1') -eq 0) -and (LogHas "$Dir\w1.log" 'Volume T: is locked until the end of the job') -and -not (LogHas "$Dir\w1.log" 'Creating a snapshot') -and (LastDiag).Contains('RESULT: ok;') -and ((Restored26 'w1') -eq $hLive))
    # The lock fails: a snapshot instead, consistent, exit 0, one log line.
    $env:DDUP_TEST_VSS_LOCK = 'fail'
    Check 'T26 bad health, backup, lock fails: snapshot instead, one line, no warning, exit 0' (((B26 'w2') -eq 0) -and (LogHas "$Dir\w2.log" 'cannot be locked (it is in use): a snapshot of it is made instead') -and (LogHas "$Dir\w2.log" 'Creating a snapshot of volume T:') -and (LastDiag).Contains('RESULT: ok;') -and ((Restored26 'w2') -eq $hHealthy))
    # The lock fails and the snapshot fails too: the 2.3.3 warning and the result may be inconsistent (exit 3), backup and clone.
    $env:DDUP_TEST_VSS_SNAPFAIL = '1'
    $why26 = 'the copy may be inconsistent (volume T: read live with neither a lock nor a snapshot)'
    Check 'T26 bad health, backup, lock and snapshot fail: warning, exit 3, may be inconsistent' (((B26 'w3') -eq 3) -and (LogHas "$Dir\w3.log" 'Snapshot of T: failed') -and (LastDiag).Contains($why26) -and (LastDiag).Contains('RESULT: partial: 0 bytes lost in 0 areas') -and ((Restored26 'w3') -eq $h))
    Check 'T26 bad health, clone, lock and snapshot fail: warning, exit 3, may be inconsistent, live data in full' (((C26 'w3c') -eq 3) -and (LogHas "$Dir\w3c.log" 'Snapshot of T: failed') -and (LastDiag).Contains($why26) -and ((Hash "$Dir\w3c.out") -eq $h))
    # The 2.3.3 case keeps its outcome: health unknown, the snapshot fails, no rescue mode: warning, exit 0.
    Remove-Item Env:\DDUP_TEST_HEALTH
    Check 'T26 healthy, snapshot fails, no rescue mode: as 2.3.3 (warning, exit 0)' (((C26 'w4') -eq 0) -and (LogHas "$Dir\w4.log" 'Snapshot of T: failed') -and (LastDiag).Contains('RESULT: ok with warnings (1)') -and ((Hash "$Dir\w4.out") -eq $h))
    Unset26 'DDUP_TEST_VSS_SNAPFAIL','DDUP_TEST_VSS_LOCK'
    Remove-Item "$Dir\w1.ddup","$Dir\w2.ddup","$Dir\w3.ddup","$Dir\w3c.out","$Dir\w4.out" -ErrorAction SilentlyContinue

    # F2: a resumed clone whose volume cannot be locked: the warning is in the summary, the result may be inconsistent (exit 3).
    Unset26 'DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE'
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    [void](C26 'w5')
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_LOCK = 'fail'
    Check 'T26 resume, lock fails: warning remembered, exit 3, may be inconsistent, data right' (((C26 'w5' @('--resume')) -eq 3) -and (LogHas "$Dir\w5.log" 'could not be locked') -and (LastDiag).Contains('warnings 1;') -and (LastDiag).Contains($why26) -and ((Hash "$Dir\w5.out") -eq $h))
    Unset26 'DDUP_TEST_VSS_LOCK'
    Remove-Item "$Dir\w5.out" -ErrorAction SilentlyContinue; Remove-Item "$maps26\*" -Force -ErrorAction SilentlyContinue

    # F3: the first run read the volume partly from its snapshot and was cancelled; the resumed run (source unchanged, nothing lost)
    # ends with the mixed warning and exit 3.
    $env:DDUP_TEST_VSS_SNAPFILE = $snap26; $env:DDUP_TEST_VSS_OLDFREE = "$(2 * $MiB):$(2 * $MiB)"; $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$MiB"
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'; $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T26 mixed first run cancelled: exit 1, the map names the mixed volume' (((C26 'w6') -eq 1) -and ((Maps26).Count -eq 1) -and ([IO.File]::ReadAllText((Maps26)[0].FullName)).Contains('source-mixed=T:'))
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT'
    Check 'T26 resume after a mixed run, nothing lost: mixed warning, exit 3' (((C26 'w6' @('--resume')) -eq 3) -and (LogHas "$Dir\w6.log" 'Volume T: was read partly from a snapshot and partly directly') -and (LastDiag).Contains('RESULT: partial: 0 bytes lost in 0 areas, the copy may be inconsistent (a volume was read partly from a snapshot and partly directly)'))
    # A map written before the names were kept: the first run used snapshots, so it counts as mixed.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'; $env:DDUP_TEST_CANCEL_AT = '31457280'
    [void](C26 'w6b')
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT'
    $m6 = (Maps26)[0].FullName; [IO.File]::WriteAllText($m6, ([IO.File]::ReadAllText($m6) -replace "source-mixed=[^\n]*\n", ''))
    Check 'T26 resume with an older map that used snapshots: mixed warning, exit 3' (((C26 'w6b' @('--resume')) -eq 3) -and (LogHas "$Dir\w6b.log" 'Volume of the source disk was read partly from a snapshot'))
    Unset26 'DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE'
    Remove-Item "$Dir\w6.out","$Dir\w6b.out" -ErrorAction SilentlyContinue; Remove-Item "$maps26\*" -Force -ErrorAction SilentlyContinue

    # F4: a rescue clone stopped; a restore to the same target fails early: the map of the clone is gone, the marker in sector 0 is
    # gone, and --resume of the old clone is refused without writing anything.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    Check 'T26 rescue clone stopped: marker in sector 0, map kept, CLI names --resume' (((C26 'w7') -eq 1) -and (HasMarker "$Dir\w7.out") -and ((Maps26).Count -eq 1) -and (LogHas "$Dir\w7.log" 'run the same clone with --resume'))
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    $env:DDUP_TEST_FAIL_WRITE = '3145828'; $env:DDUP_TEST_FAIL_REOPEN = '1'; $env:DDUP_TEST_WAIT_MS = '10'
    Check 'T26 restore to the same target fails early: the clone map is deleted, the marker is gone' (((Run @('restore',"`"$Dir\b.ddup`"","`"$Dir\w7.out`"",'--lang','en','--log',"`"$Dir\w7r.log`"")) -eq 1) -and ((Maps26).Count -eq 0) -and -not (HasMarker "$Dir\w7.out") -and (LastDiag).Contains('target: sector 0 zeroed before the first write') -and (LastDiag).Contains('deleted: its target is written by this job'))
    Unset26 'DDUP_TEST_FAIL_WRITE','DDUP_TEST_FAIL_REOPEN','DDUP_TEST_WAIT_MS'
    $h7 = Hash "$Dir\w7.out"
    Check 'T26 --resume of the old clone afterwards: refused, nothing written' (((C26 'w7' @('--resume')) -eq 1) -and ((Hash "$Dir\w7.out") -eq $h7) -and (LogHas "$Dir\w7.log" 'no interrupted copy'))
    # A healthy clone to a target that held a stopped rescue copy: the map is deleted too, the copy is identical.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    [void](C26 'w7')
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    Check 'T26 a new clone over a stopped rescue copy: map deleted, identical, exit 0' (((C26 'w7') -eq 0) -and ((Maps26).Count -eq 0) -and ((Hash "$Dir\w7.out") -eq $h))
    Remove-Item "$Dir\w7.out" -ErrorAction SilentlyContinue

    # F7: the time to ask the device after a failed read counts into the budget; once it is used up pass 1 skips 64 MiB at once.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_ANSWER_MS = '2000'; $env:DDUP_TEST_BUDGET_MS = '3000'
    Check 'T26 slow answers use up the budget: exit 3, areas left as time-limit loss' (((C26 'w8') -eq 3) -and (LogHas "$Dir\w8.log" 'not read because of the time limit') -and ((Hash "$Dir\w8.out") -ne $hBad) -and (LastDiag).Contains('2000 ms more to ask the device'))
    Remove-Item Env:\DDUP_TEST_ANSWER_MS
    Check 'T26 the same budget without slow answers: everything but the bad sectors read' (((C26 'w8') -eq 3) -and ((Hash "$Dir\w8.out") -eq $hBad))
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_BUDGET_MS'
    Remove-Item "$Dir\w8.out" -ErrorAction SilentlyContinue; Remove-Item "$maps26\*" -Force -ErrorAction SilentlyContinue

    # F8: sector 0 of the target changes between the resume check and the open for writing: refused, nothing written.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_MARKER = 'A'
    [void](C26 'w9')
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    $b9 = [IO.File]::ReadAllBytes("$Dir\w9.out"); [Array]::Clear($b9, 0, 512); $h9 = HashOf $b9
    $env:DDUP_TEST_MARKER_SWAP = '1'
    Check 'T26 marker changed after the check: refused, nothing written, map kept' (((C26 'w9' @('--resume')) -eq 1) -and ((Hash "$Dir\w9.out") -eq $h9) -and ((Maps26).Count -eq 1) -and (LogHas "$Dir\w9.log" 'cannot be resumed') -and (LastDiag).Contains('refused after the target was opened for writing'))
    Unset26 'DDUP_TEST_MARKER_SWAP'
    Remove-Item "$Dir\w9.out" -ErrorAction SilentlyContinue; Remove-Item "$maps26\*" -Force -ErrorAction SilentlyContinue

    # F10: the diagnostic log of a rescue job holds neither the change markers nor the label of a volume.
    $before26 = @(Get-ChildItem "$Dir\diag" -Filter '*.log' | ForEach-Object { $_.FullName })
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_HEALTH = 'bad'; $env:DDUP_TEST_VSS_LABEL = 'Lbl-Q7Z'; $env:DDUP_TEST_MARKER = 'Mk-58213'
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    $c10 = C26 'w10'
    Unset26 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    $r10 = C26 'w10' @('--resume')
    $new26 = @(Get-ChildItem "$Dir\diag" -Filter '*.log' | Where-Object { $before26 -notcontains $_.FullName })
    $text26 = ($new26 | ForEach-Object { [IO.File]::ReadAllText($_.FullName, [Text.Encoding]::UTF8) }) -join "`n"
    Check 'T26 privacy: rescue job and its resume ran (exit 1, then 0), two diag logs' (($c10 -eq 1) -and ($r10 -eq 0) -and ($new26.Count -eq 2) -and $text26.Contains('change markers of the source volumes unchanged'))
    Check 'T26 privacy: no marker value, no label, no volume GUID in the diag logs' (-not $text26.Contains('58213') -and -not $text26.Contains('Lbl-Q7Z') -and -not $text26.Contains('Volume{'))
    Unset26 'DDUP_TEST_VSS','DDUP_TEST_HEALTH','DDUP_TEST_VSS_LABEL','DDUP_TEST_MARKER'
    Remove-Item "$Dir\w10.out" -ErrorAction SilentlyContinue; Remove-Item "$maps26\*" -Force -ErrorAction SilentlyContinue

    # F11: the command line reads the health only when snapshots would be made.
    $env:DDUP_TEST_CLI_HEALTH = 'bad'
    Check 'T26 --no-vss: the health is not read' (((B26 'w11' @('--no-vss')) -eq 0) -and -not (LastDiag).Contains('the command line read the health') -and (LastDiag).Contains('not read for the command line (snapshots are off)'))
    Unset26 'DDUP_TEST_CLI_HEALTH'
    Remove-Item "$Dir\w11.ddup" -ErrorAction SilentlyContinue
} finally {
    Unset26 $t26hooks
    Remove-Item $maps26 -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\w*.out","$Dir\w*.ddup","$Dir\w*.rout",$snap26 -Force -ErrorAction SilentlyContinue
}
"      T26 section: $($t26sw.ElapsedMilliseconds) ms"

# --- T29 audit A3 fixes ---
# Audit A3 of rescue mode. New hooks: DDUP_TEST_VSS_VOLLEN = bytes: the pretend volume T: covers only the start of the file
# (the rest lies outside any volume); DDUP_TEST_VSS_TARGETVOL=1: the image of a backup counts as stored on the pretend volume.
# The unit checks (map keys, warnings, markers, maps of a disk without a serial number, read-only probe) run in rescue-selftest.
$t29sw = [Diagnostics.Stopwatch]::StartNew()
$t29hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER','DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE','DDUP_TEST_VSS_LOCK','DDUP_TEST_VSS_SNAPFAIL','DDUP_TEST_VSS_VOLLEN','DDUP_TEST_VSS_TARGETVOL','DDUP_TEST_HEALTH','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE'
$maps29 = "$Dir\maps29"
function Maps29 { @(Get-ChildItem $maps29 -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
function Map29 { if ((Maps29).Count -ne 1) { return '' }; [IO.File]::ReadAllText((Maps29)[0].FullName) }
function C29($name, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function B29($name) { Run @('backup',"`"$src`"","`"$Dir\$name.ddup`"",'--no-compress','--lang','en','--log',"`"$Dir\$name.log`"") }
function Restored29($name) { Remove-Item "$Dir\$name.rout" -ErrorAction SilentlyContinue; if ((Run @('restore',"`"$Dir\$name.ddup`"","`"$Dir\$name.rout`"")) -ne 0) { return 'restore failed' }; $x = Hash "$Dir\$name.rout"; Remove-Item "$Dir\$name.rout"; $x }
function Unset29([string[]]$names) { foreach ($v in $names) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
function First29 { $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'; $env:DDUP_TEST_CANCEL_AT = '31457280'; $env:DDUP_TEST_VSS_LOCK = 'fail' }
$across29 = 'a volume was copied partly in an earlier run (from a snapshot or unguarded) and partly in this run'
$snap29 = "$Dir\snap29.img"
[IO.File]::WriteAllBytes($snap29, (Patched @(,@($MiB, $MiB, 0xAA))))
try {
    New-Item -ItemType Directory -Force $maps29 | Out-Null
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $maps29; $env:DDUP_TEST_MARKER = 'A'
    $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_SNAPFILE = $snap29

    # Finding 1, scenario A: the first run reads T: from its snapshot; at the rescue switch T: cannot be locked, so it keeps the
    # snapshot (not mixed). Cancelled. The resume locks T: and reads the rest live: two moments in time, so exit 3 with a warning.
    First29
    Check 'T29 A: first run cancelled, snapshot kept: exit 1, not mixed, the map names T: as read from a snapshot' (((C29 'y1') -eq 1) -and (LogHas "$Dir\y1.log" 'its snapshot is kept') -and (Map29).Contains("source-mixed=`n") -and ((Map29) -match "source-snapread=0\+$((Get-Item $src).Length):T:`n") -and (Map29).Contains("source-unguarded=`n"))
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT','DDUP_TEST_VSS_LOCK'
    Check 'T29 A: resume (T: locked, read live): one warning naming T:, exit 3, may be inconsistent' (((C29 'y1' @('--resume')) -eq 3) -and ((Count "$Dir\y1.log" 'Volume T: was copied partly in an earlier run of this copy, from a snapshot, and partly now') -eq 2) -and (LastDiag).Contains($across29) -and (LastDiag).Contains('RESULT: partial: 0 bytes lost in 0 areas'))
    Remove-Item "$Dir\y1.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # The same first run, its map without the new keys (an older map): source-snapshots=yes counts as mixed, exit 3.
    First29
    [void](C29 'y2')
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT','DDUP_TEST_VSS_LOCK'
    $m2 = (Maps29)[0].FullName; [IO.File]::WriteAllText($m2, ([IO.File]::ReadAllText($m2) -replace "source-snapread=[^\n]*\n", '' -replace "source-unguarded=[^\n]*\n", ''))
    Check 'T29 older map without the new keys, first run with snapshots: counts as mixed, exit 3' (((C29 'y2' @('--resume')) -eq 3) -and (LogHas "$Dir\y2.log" 'Volume of the source disk was read partly from a snapshot') -and -not (LogHas "$Dir\y2.log" 'in an earlier run'))
    Remove-Item "$Dir\y2.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # The volume is named by its extent, not by its name: a volume without a letter (its name "at offset 0 B" is translated),
    # the first run in Russian, the resume in English: still caught. The label never goes into the map.
    First29; $env:DDUP_TEST_VSS_LABEL = 'Lbl-T29'
    $a29 = @('clone',"`"$src`"","`"$Dir\y10.out`"",'--lang','ru','--log',"`"$Dir\y10.log`"")
    Check 'T29 letterless volume, first run in Russian: exit 1, the map holds its extent, not its label' (((Run $a29) -eq 1) -and ((Map29) -match "source-snapread=0\+\d+:[^\n]+`n") -and -not (Map29).Contains('Lbl-T29'))
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT','DDUP_TEST_VSS_LOCK'
    Check 'T29 letterless volume, resume in English: warning, exit 3' (((C29 'y10' @('--resume')) -eq 3) -and (LogHas "$Dir\y10.log" 'was copied partly in an earlier run of this copy, from a snapshot') -and (LastDiag).Contains($across29))
    Unset29 'DDUP_TEST_VSS_LABEL'
    Remove-Item "$Dir\y10.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # A resume with no snapshots and no volumes at all (--no-vss, the pretend volume gone): every read is still counted.
    First29
    [void](C29 'y11')
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT','DDUP_TEST_VSS_LOCK','DDUP_TEST_VSS'
    Check 'T29 resume with --no-vss after a run that read from a snapshot: warning, exit 3' (((C29 'y11' @('--resume','--no-vss')) -eq 3) -and (LogHas "$Dir\y11.log" 'was copied partly in an earlier run of this copy, from a snapshot') -and (LastDiag).Contains($across29))
    $env:DDUP_TEST_VSS = '1'
    Remove-Item "$Dir\y11.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # An entry that cannot be read: mixed, the safe side.
    First29
    [void](C29 'y12')
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_CANCEL_AT','DDUP_TEST_VSS_LOCK'
    $m12 = (Maps29)[0].FullName; [IO.File]::WriteAllText($m12, ([IO.File]::ReadAllText($m12) -replace "source-snapread=[^\n]*\n", "source-snapread=garbage`n"))
    Check 'T29 unreadable entry in the map: counts as mixed, exit 3' (((C29 'y12' @('--resume')) -eq 3) -and (LogHas "$Dir\y12.log" 'Volume of the source disk was read partly from a snapshot'))
    Remove-Item "$Dir\y12.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # Scenario B: the first run reads T: live with neither a lock nor a snapshot (the snapshot fails); the resume locks T:.
    $env:DDUP_TEST_VSS_SNAPFAIL = '1'; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T29 B: first run unguarded, cancelled: exit 1, the map names T: as read unguarded' (((C29 'y3') -eq 1) -and ((Map29) -match "source-unguarded=0\+\d+:T:`n") -and (Map29).Contains("source-snapread=`n"))
    Unset29 'DDUP_TEST_VSS_SNAPFAIL','DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    Check 'T29 B: resume (T: locked): warning naming T: (without protection), exit 3, data right' (((C29 'y3' @('--resume')) -eq 3) -and (LogHas "$Dir\y3.log" 'Volume T: was copied partly in an earlier run of this copy, without protection') -and (LastDiag).Contains($across29) -and ((Hash "$Dir\y3.out") -eq $h))
    Remove-Item "$Dir\y3.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # A volume copied completely before the stop and not read by the resume stays clean: T: is [0, 4) MiB, the error at 5 MiB.
    Unset29 'DDUP_TEST_VSS_SNAPFILE'
    $env:DDUP_TEST_VSS_VOLLEN = "$(4 * $MiB)"; $env:DDUP_TEST_VSS_LOCK = 'fail'; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T29 volume copied before the stop: first run exit 1, the map names T: as read from a snapshot' (((C29 'y4') -eq 1) -and (Map29).Contains("source-snapread=0+4194304:T:`n"))
    Unset29 'DDUP_TEST_VSS_LOCK','DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    Check 'T29 volume copied before the stop, not read by the resume: no warning, exit 0, identical' (((C29 'y4' @('--resume')) -eq 0) -and -not (LogHas "$Dir\y4.log" 'earlier run') -and (LastDiag).Contains('RESULT: ok') -and ((Hash "$Dir\y4.out") -eq $h))
    Unset29 'DDUP_TEST_VSS_VOLLEN'
    Remove-Item "$Dir\y4.out" -ErrorAction SilentlyContinue; Remove-Item "$maps29\*" -Force -ErrorAction SilentlyContinue

    # Finding 2: a backup of a disk in bad health whose image is on a volume of the source: that volume is never locked; it gets
    # a snapshot, and keeps it when rescue mode starts.
    $env:DDUP_TEST_VSS_SNAPFILE = $snap29; $env:DDUP_TEST_VSS_OLDFREE = "$(2 * $MiB):$(2 * $MiB)"; $env:DDUP_TEST_VSS_NEWFREE = "$(2 * $MiB):$(2 * $MiB)"
    $env:DDUP_TEST_HEALTH = 'bad'; $env:DDUP_TEST_VSS_TARGETVOL = '1'
    Check 'T29 image on a volume of the source, bad health: not locked, snapshot instead, exit 0, image = snapshot' (((B29 'y5') -eq 0) -and (LogHas "$Dir\y5.log" 'Volume T: holds the image of this backup, so it is not locked: a snapshot of it is made instead') -and (LogHas "$Dir\y5.log" 'Creating a snapshot of volume T:') -and -not (LogHas "$Dir\y5.log" 'is locked until') -and (LastDiag).Contains('RESULT: ok;') -and ((Restored29 'y5') -eq $hHealthy))
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'
    Check 'T29 image on a volume of the source, rescue mode: the volume keeps its snapshot, never locked, not mixed' (((B29 'y6') -eq 3) -and (LogHas "$Dir\y6.log" 'Rescue mode') -and (LogHas "$Dir\y6.log" 'holds the image of this backup, so it is not locked: its snapshot is kept') -and -not (LogHas "$Dir\y6.log" 'is locked until') -and -not (LogHas "$Dir\y6.log" 'the snapshot of volume T: is deleted') -and -not (LogHas "$Dir\y6.log" 'partly'))
    Unset29 'DDUP_TEST_BAD','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE','DDUP_TEST_VSS_TARGETVOL'
    Check 'T29 image elsewhere, bad health: the volume is still locked (as before)' (((B29 'y7') -eq 0) -and (LogHas "$Dir\y7.log" 'Volume T: is locked until the end of the job') -and -not (LogHas "$Dir\y7.log" 'holds the image'))
    Unset29 'DDUP_TEST_HEALTH','DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_OLDFREE','DDUP_TEST_VSS_NEWFREE'
    Remove-Item "$Dir\y5.ddup","$Dir\y6.ddup","$Dir\y7.ddup" -ErrorAction SilentlyContinue

    # Finding 4: --resume without a map creates no folder of rescue maps and no target.
    $none29 = "$Dir\maps29none"; $exeMaps29 = Join-Path $PSScriptRoot 'DiskDuplicator-rescue'; $exeHad29 = Test-Path $exeMaps29
    $env:DDUP_TEST_MAPDIR = $none29
    Check 'T29 --resume without a map: refused, no folder created, no target' (((C29 'y9' @('--resume')) -eq 1) -and -not (Test-Path $none29) -and ((Test-Path $exeMaps29) -eq $exeHad29) -and -not (Test-Path "$Dir\y9.out"))
} finally {
    Unset29 $t29hooks
    Remove-Item $maps29, "$Dir\maps29none" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\y*.out","$Dir\y*.ddup","$Dir\y*.rout",$snap29 -Force -ErrorAction SilentlyContinue
}
"      T29 section: $($t29sw.ElapsedMilliseconds) ms"

# --- T30 audit A4 fixes ---
# Audit A4 of rescue mode: a copy resumed more than once, free space inside a watched volume, map names of targets without a
# serial number. New hooks: DDUP_TEST_VSS_VOLSTART = bytes: the pretend volume T: starts there (DDUP_TEST_VSS_SNAPFILE then holds
# the volume only); DDUP_TEST_TARGET_NOSERIAL=1: a file target counts as a disk without a serial number. Unit checks (source-across,
# warnings, free decisions, names, the choice among several maps) run in rescue-selftest.
$t30sw = [Diagnostics.Stopwatch]::StartNew()
$t30hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER','DDUP_TEST_VSS','DDUP_TEST_VSS_SNAPFILE','DDUP_TEST_VSS_NEWFREE','DDUP_TEST_VSS_LOCK','DDUP_TEST_VSS_VOLLEN','DDUP_TEST_VSS_VOLSTART','DDUP_TEST_TARGET_NOSERIAL','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE'
$maps30 = "$Dir\maps30"
function Maps30 { @(Get-ChildItem $maps30 -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
function Map30 { if ((Maps30).Count -ne 1) { return '' }; [IO.File]::ReadAllText((Maps30)[0].FullName) }
function C30($name, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$name.out`"",'--lang','en','--log',"`"$Dir\$name.log`""); if ($more) { $a += $more }; Run $a }
function Unset30([string[]]$names) { foreach ($v in $names) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
$slice30 = "$Dir\slice30.img"
$sb30 = New-Object byte[] (30 * $MiB); [Buffer]::BlockCopy($srcBytes, 10 * $MiB, $sb30, 0, 30 * $MiB); [IO.File]::WriteAllBytes($slice30, $sb30); $sb30 = $null
try {
    New-Item -ItemType Directory -Force $maps30 | Out-Null
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $maps30; $env:DDUP_TEST_MARKER = 'A'; $env:DDUP_TEST_VSS = '1'

    # Finding 1: three runs. T: is [10, 40) MiB, the media error at 5 MiB lies before it. Run 1 reads [10, 30) MiB of T: from its
    # snapshot (kept: T: cannot be locked) and is cancelled at 30 MiB. Run 2 locks T:, reads the rest of it live and is cancelled at
    # 50 MiB. Run 3 reads nothing of T: (only the area at 5 MiB and what lies after 50 MiB) and must still warn.
    $env:DDUP_TEST_VSS_VOLSTART = "$(10 * $MiB)"; $env:DDUP_TEST_VSS_VOLLEN = "$(30 * $MiB)"; $env:DDUP_TEST_VSS_SNAPFILE = $slice30
    $env:DDUP_TEST_VSS_LOCK = 'fail'; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T30 three runs, run 1: exit 1, the map holds T: as read from a snapshot' (((C30 'z1') -eq 1) -and (Map30).Contains("source-snapread=10485760+31457280:T:`n") -and (Map30).Contains("source-across=`n"))
    Unset30 'DDUP_TEST_VSS_LOCK','DDUP_TEST_BAD'; $env:DDUP_TEST_CANCEL_AT = '52428800'
    Check 'T30 three runs, run 2 (reads the rest of T: live, cancelled): exit 1, the map keeps T: in source-across' (((C30 'z1' @('--resume')) -eq 1) -and (Map30).Contains("source-across=10485760+31457280:T:`n"))
    Unset30 'DDUP_TEST_CANCEL_AT'
    Check 'T30 three runs, run 3 (reads nothing of T:): warning naming T:, exit 3, data right' (((C30 'z1' @('--resume')) -eq 3) -and (LogHas "$Dir\z1.log" 'Volume T: was copied partly from a snapshot in an earlier run of this copy and partly in a later run') -and ((Hash "$Dir\z1.out") -eq $h))
    Unset30 'DDUP_TEST_VSS_VOLSTART','DDUP_TEST_VSS_SNAPFILE'
    Remove-Item "$Dir\z1.out" -ErrorAction SilentlyContinue; Remove-Item "$maps30\*" -Force -ErrorAction SilentlyContinue

    # Finding 2: T: is [0, 40) MiB. Run 1 reads part of it from its snapshot and is cancelled at 30 MiB; the resume finds every
    # area of T: still to do free in the live bitmap and reads nothing of it. The copy still holds run 1's view of T:: exit 3.
    $env:DDUP_TEST_VSS_VOLLEN = "$(40 * $MiB)"; $env:DDUP_TEST_VSS_LOCK = 'fail'; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    $env:DDUP_TEST_SNAP_FAIL = '5243000'; $env:DDUP_TEST_SNAP_FAIL_CODE = '23'
    Check 'T30 free space: run 1 exit 1, the map holds T: as read from a snapshot' (((C30 'z2') -eq 1) -and (Map30).Contains("source-snapread=0+41943040:T:`n"))
    Unset30 'DDUP_TEST_VSS_LOCK','DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT','DDUP_TEST_SNAP_FAIL','DDUP_TEST_SNAP_FAIL_CODE'; $env:DDUP_TEST_VSS_NEWFREE = "5242880:$(35 * $MiB)"
    Check 'T30 free space: resume where all of T: left to do is free: warning naming T:, exit 3' (((C30 'z2' @('--resume')) -eq 3) -and (LogHas "$Dir\z2.log" 'Volume T: was copied partly in an earlier run of this copy, from a snapshot, and partly now'))
    Unset30 'DDUP_TEST_VSS_VOLLEN','DDUP_TEST_VSS_NEWFREE'
    Remove-Item "$Dir\z2.out" -ErrorAction SilentlyContinue; Remove-Item "$maps30\*" -Force -ErrorAction SilentlyContinue

    # Finding 3: a target without a serial number: the map name carries part of the copy's random token; resume finds it.
    Unset30 'DDUP_TEST_VSS'
    $env:DDUP_TEST_TARGET_NOSERIAL = '1'; $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    Check 'T30 target without a serial number: exit 1, map named rescue-<id>-<token16>.map' (((C30 'z3') -eq 1) -and ((Maps30).Count -eq 1) -and ((Maps30)[0].Name -match '^rescue-[0-9a-f]{16}-[0-9a-f]{16}\.map$') -and (Test-Path ([IO.Path]::ChangeExtension((Maps30)[0].FullName, '.head'))))
    Unset30 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'
    Check 'T30 target without a serial number: resume finds the map, exit 0, identical, map deleted' (((C30 'z3' @('--resume')) -eq 0) -and ((Hash "$Dir\z3.out") -eq $h) -and ((Maps30).Count -eq 0))
    Remove-Item "$Dir\z3.out" -ErrorAction SilentlyContinue
} finally {
    Unset30 $t30hooks
    Remove-Item $maps30 -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\z*.out",$slice30 -Force -ErrorAction SilentlyContinue
}
"      T30 section: $($t30sw.ElapsedMilliseconds) ms"

# --- T31 resume with --no-vss ---
# Snapshots off means no snapshot, not no protection: a resumed clone locks its NTFS volumes all the same; an ordinary clone stays as
# in 2.3.3 (no lock) until rescue mode starts, and locks them then. The pretend volume T: (DDUP_TEST_VSS=1) is the whole file.
$t31sw = [Diagnostics.Stopwatch]::StartNew()
$t31hooks = 'DDUP_TEST_RESCUE','DDUP_TEST_MAPDIR','DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE','DDUP_TEST_CANCEL_AT','DDUP_TEST_MARKER','DDUP_TEST_VSS','DDUP_TEST_VSS_LOCK'
$maps31 = "$Dir\maps31"
function Maps31 { @(Get-ChildItem $maps31 -Filter 'rescue-*.map' -ErrorAction SilentlyContinue) }
function Map31 { if ((Maps31).Count -ne 1) { return '' }; [IO.File]::ReadAllText((Maps31)[0].FullName) }
function C31($out, $log, [string[]]$more) { $a = @('clone',"`"$src`"","`"$Dir\$out.out`"",'--lang','en','--log',"`"$Dir\$log.log`""); if ($more) { $a += $more }; Run $a }
function Unset31([string[]]$names) { foreach ($v in $names) { Remove-Item "Env:\$v" -ErrorAction SilentlyContinue } }
$snapMade31 = 'test hook: snapshot of volume T: created'
try {
    New-Item -ItemType Directory -Force $maps31 | Out-Null
    $env:DDUP_TEST_RESCUE = '1'; $env:DDUP_TEST_MAPDIR = $maps31; $env:DDUP_TEST_MARKER = 'A'

    # A first run without volumes, cancelled in rescue mode; the resume with --no-vss locks T: and reads it: consistent, exit 0.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    [void](C31 'v1' 'v1a')
    Unset31 'DDUP_TEST_BAD','DDUP_TEST_CANCEL_AT'; $env:DDUP_TEST_VSS = '1'
    $r1 = C31 'v1' 'v1b' @('--resume','--no-vss'); $d1 = LastDiag
    Check 'T31 resume with --no-vss, lock succeeds: T: locked, no snapshot, exit 0, identical' (($r1 -eq 0) -and (LogHas "$Dir\v1b.log" 'Volume T: is locked until the end of the job') -and -not (LogHas "$Dir\v1b.log" 'could not be locked') -and
        $d1.Contains('snapshots are off (--no-vss), but this is a resumed copy') -and -not $d1.Contains($snapMade31) -and ((Hash "$Dir\v1.out") -eq $h) -and ((Maps31).Count -eq 0))
    Unset31 'DDUP_TEST_VSS'
    Remove-Item "$Dir\v1.out" -ErrorAction SilentlyContinue; Remove-Item "$maps31\*" -Force -ErrorAction SilentlyContinue

    # The same, but T: cannot be locked: read live with the warning, recorded unguarded in the map; the run after that warns, exit 3.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_CANCEL_AT = '31457280'
    [void](C31 'v2' 'v2a')
    Unset31 'DDUP_TEST_BAD'; $env:DDUP_TEST_VSS = '1'; $env:DDUP_TEST_VSS_LOCK = 'fail'; $env:DDUP_TEST_CANCEL_AT = '52428800'
    $r2 = C31 'v2' 'v2b' @('--resume','--no-vss'); $d2 = LastDiag
    Check 'T31 resume with --no-vss, lock fails: warning, no snapshot, exit 1 (cancelled), the map has T: in source-unguarded' (($r2 -eq 1) -and (LogHas "$Dir\v2b.log" 'Volume T: could not be locked (it is in use)') -and
        -not $d2.Contains($snapMade31) -and ((Map31) -match "source-unguarded=0\+\d+:T:`n"))
    Unset31 'DDUP_TEST_CANCEL_AT'
    Check 'T31 resume with --no-vss, lock fails: the finishing run warns, exit 3, identical' (((C31 'v2' 'v2c' @('--resume','--no-vss')) -eq 3) -and (LogHas "$Dir\v2c.log" 'could not be locked (it is in use)') -and
        (LogHas "$Dir\v2c.log" 'Volume T: was copied partly in an earlier run of this copy, without protection') -and ((Hash "$Dir\v2.out") -eq $h))
    Unset31 'DDUP_TEST_VSS','DDUP_TEST_VSS_LOCK'
    Remove-Item "$Dir\v2.out" -ErrorAction SilentlyContinue; Remove-Item "$maps31\*" -Force -ErrorAction SilentlyContinue

    # An ordinary clone with --no-vss of a healthy source: as 2.3.3, no lock attempted, no snapshot, exit 0.
    $env:DDUP_TEST_VSS = '1'
    $r3 = C31 'v3' 'v3' @('--no-vss'); $d3 = LastDiag
    Check 'T31 ordinary clone with --no-vss, healthy: no lock attempted, no snapshot, exit 0, identical' (($r3 -eq 0) -and -not $d3.Contains('test hook: volume T:') -and -not $d3.Contains($snapMade31) -and
        -not (LogHas "$Dir\v3.log" 'is locked until the end') -and ((Hash "$Dir\v3.out") -eq $h))
    Remove-Item "$Dir\v3.out" -ErrorAction SilentlyContinue

    # An ordinary clone with --no-vss that enters rescue mode: T: is locked then, but part of it was read live before: exit 3.
    $env:DDUP_TEST_BAD = $bad; $env:DDUP_TEST_BAD_ONCE = '1'
    $r4 = C31 'v4' 'v4' @('--no-vss'); $d4 = LastDiag
    Check 'T31 clone with --no-vss entering rescue mode: T: locked then, read live before: warning, exit 3, identical' (($r4 -eq 3) -and (LogHas "$Dir\v4.log" 'Volume T: is locked until the end of the job') -and
        (LogHas "$Dir\v4.log" 'part of it was read before without protection') -and $d4.Contains('rescue: snapshots are off (--no-vss), but the NTFS volumes') -and -not $d4.Contains($snapMade31) -and ((Hash "$Dir\v4.out") -eq $h))
    Unset31 'DDUP_TEST_BAD','DDUP_TEST_BAD_ONCE'
    Remove-Item "$Dir\v4.out" -ErrorAction SilentlyContinue; Remove-Item "$maps31\*" -Force -ErrorAction SilentlyContinue
} finally {
    Unset31 $t31hooks
    Remove-Item $maps31 -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "$Dir\v*.out" -Force -ErrorAction SilentlyContinue
}
"      T31 section: $($t31sw.ElapsedMilliseconds) ms"

# T15
# Partition layout parser (read-only model) on synthetic MBR/GPT images in memory: CRCs, EBR chains, overlaps, overflow, FS signatures, free space, fuzz.
$sw = [Diagnostics.Stopwatch]::StartNew()
$rc = Run @('part-selftest','--log',"`"$Dir\pl.log`"")
Check "T15 partition layout self-test ($($sw.ElapsedMilliseconds) ms)" (($rc -eq 0) -and (LogHas "$Dir\pl.log" 'selftest OK'))
if ($rc -ne 0) { Get-Content "$Dir\pl.log" | Where-Object { $_ -notmatch '^ok ' } }

# T16
# Partition planner on synthetic layouts: capabilities, virtual model with undo/redo, Dry Run, Safety (nothing may pass to execution).
$sw = [Diagnostics.Stopwatch]::StartNew()
$rc = Run @('plan-selftest','--log',"`"$Dir\pp.log`"")
Check "T16 partition planner self-test ($($sw.ElapsedMilliseconds) ms)" (($rc -eq 0) -and (LogHas "$Dir\pp.log" 'selftest OK'))
if ($rc -ne 0) { Get-Content "$Dir\pp.log" | Where-Object { $_ -notmatch '^ok ' } }

# T-U13
# Boot stick system image: manifest rules, pinned hash, resume across drops, corruption, cancel, temp folder cleanup, offline variant, gzip raw check. No network.
$sw = [Diagnostics.Stopwatch]::StartNew()
New-Item -ItemType Directory -Force "$Dir\usbf" | Out-Null
$rc = Run @('usb-fetch-selftest',"`"$Dir\usbf`"",'--log',"`"$Dir\uf.log`"")
Check "T-U13 usb fetch self-test ($($sw.ElapsedMilliseconds) ms)" (($rc -eq 0) -and (LogHas "$Dir\uf.log" 'selftest OK'))
if ($rc -ne 0) { Get-Content "$Dir\uf.log" | Where-Object { $_ -notmatch '^ok ' } }

# T-U12: boot stick planner (no disk opened): eligibility, sector 0 byte for byte, recognition of our stick, write plans and their invariants.
Check 'T-U12 usb-selftest: eligibility, sector 0, our stick, write plans' (((Run @('usb-selftest','--log',"`"$Dir\usb.log`"")) -eq 0) -and (LogHas "$Dir\usb.log" 'selftest OK'))

# T-U14: boot stick writer and one-button job on an 8 GiB sparse file (one 2 GiB pass): bytes, write order, update, cancel points, refusals, temp cleanup.
Check 'T-U14 usb-write-selftest: create, update, cancel, refusals, cleanup on a sparse file' (((Run @('usb-write-selftest',"`"$Dir\usbw`"",'--log',"`"$Dir\uw.log`"")) -eq 0) -and (LogHas "$Dir\uw.log" 'selftest OK'))

# T-U17: the hooks of build\test-usb.ps1 (usb-run command, VHD allowance, pin override): their own checks, and none of their names in the release exe.
Check 'T-U17 usb-run-selftest: VHD allowance keeps every other rule, pin from the environment, cancel rule' (((Run @('usb-run-selftest','--log',"`"$Dir\ur.log`"")) -eq 0) -and (LogHas "$Dir\ur.log" 'selftest OK'))
# T-U32: the no-progress watchdog of usb-run on a read that never ends: STALL lines with the stack, the request cancelled, exit 4.
Check 'T-U32 usb-run-stalltest: watchdog reports the stuck operation and its stack, cancels it, exits with 4' (((Run @('usb-run-stalltest','--log',"`"$Dir\us.log`"")) -eq 4) -and (LogHas "$Dir\us.log" 'STALL last disk or file operation: stalltest') -and (LogHas "$Dir\us.log" 'StallTest') -and (LogHas "$Dir\us.log" 'RESULT Outcome=Stalled'))

# T-S01
# Clone and restore to a smaller disk. Unit checks: planner (the 477 -> 466 GB case, boundaries, margins, GPT/MBR, blockers, case 4/5),
# rebuilt tables, NTFS runlists and record fixups. Then a disk without a partition table is refused for a smaller target.
$sw = [Diagnostics.Stopwatch]::StartNew()
$rc = Run @('shrink-selftest','--lang','en','--log',"`"$Dir\shr.log`"")
Check "T-S01 shrink self-test ($($sw.ElapsedMilliseconds) ms)" (($rc -eq 0) -and (LogHas "$Dir\shr.log" 'selftest OK'))
if ($rc -ne 0) { Get-Content "$Dir\shr.log" | Where-Object { $_ -notmatch '^ok ' } }
$env:DDUP_TEST_TARGET_SIZE = [string](32MB)
Remove-Item "$Dir\s01.out" -ErrorAction SilentlyContinue
$rc = Run @('clone',"`"$src`"","`"$Dir\s01.out`"",'--yes','--lang','en','--log',"`"$Dir\s01.log`"")
$env:DDUP_TEST_TARGET_SIZE = ''
Check 'T-S01 a smaller target for a disk without a partition table is refused before anything is written' (($rc -ne 0) -and -not (Test-Path "$Dir\s01.out") -and (LogHas "$Dir\s01.log" 'is smaller than the source disk'))

# Real NTFS volumes, made and checked by ntfs-3g in a Debian container (skipped without Docker, or while another dd-* container runs).
# make-ntfs.sh builds the disks, the engine clones and restores them to smaller files, check-ntfs.sh checks every result with
# ntfsfix -n, ntfsinfo, ntfsresize --info, the backup boot sector, the table and sha256 of every file read back with ntfscat.
$docker = $null
try { $docker = (Get-Command docker -ErrorAction Stop).Source; $null = & $docker info --format '{{.ServerVersion}}' 2>$null; if ($LASTEXITCODE -ne 0) { $docker = $null } } catch { $docker = $null }
$busy = $false
if ($docker) { $busy = @(& $docker ps -q --filter name=dd-).Count -gt 0 }
if (-not $docker) { "SKIP  T-S01 NTFS images: Docker is not available" }
elseif ($busy) { "SKIP  T-S01 NTFS images: another dd-* container is running (one at a time)" }
else {
    $nt = "$Dir\ntfs"
    New-Item -ItemType Directory $nt -Force | Out-Null
    foreach ($f in 'make-ntfs.sh', 'check-ntfs.sh') {
        $t = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $f)).Replace("`r`n", "`n")
        [IO.File]::WriteAllText("$nt\$f", $t, (New-Object Text.UTF8Encoding $false))
    }
    function Dock([string]$cmd) {
        # no double quotes in $cmd: Windows PowerShell 5.1 passes them to docker unescaped; stderr of docker is not an error here
        $ErrorActionPreference = 'Continue'
        $out = & $docker run --rm --name dd-shrink-test --cpus=3 --memory=6g --memory-swap=6g -v "${nt}:/w" debian:trixie sh -c "apt-get update -qq > /dev/null && apt-get install -y -qq ntfs-3g fdisk dosfstools > /dev/null 2>&1 && $cmd" 2>&1
        $script:dockOut = ($out | Out-String)
        $LASTEXITCODE
    }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $made = Dock 'sh /w/make-ntfs.sh /w gpt && sh /w/make-ntfs.sh /w mbr && sh /w/make-ntfs.sh /w tail && sh /w/make-ntfs.sh /w gap'
    Check "T-S01 NTFS images made ($($sw.ElapsedMilliseconds) ms)" (($made -eq 0) -and (Test-Path "$nt\gpt.img") -and (Test-Path "$nt\mbr.img") -and (Test-Path "$nt\tail.img") -and (Test-Path "$nt\gap.img"))
    if ($made -ne 0) { $dockOut }
    else {
        $env:DDUP_TEST_SHRINK_MARGIN = [string](4MB)
        function S01([long]$size, [string[]]$a, $name) {
            Remove-Item "$nt\$name.img" -ErrorAction SilentlyContinue
            if ($size -gt 0) { $env:DDUP_TEST_TARGET_SIZE = [string]$size } else { $env:DDUP_TEST_TARGET_SIZE = '' }
            $r = Run ($a + @('--lang','en','--log',"`"$nt\$name.log`""))
            $env:DDUP_TEST_TARGET_SIZE = ''
            $r
        }
        $g = S01 (175MB) @('clone',"`"$nt\gpt.img`"","`"$nt\o-gpt.img`"",'--yes','--verify-write') 'o-gpt'
        Check 'T-S01 GPT disk 202 MB cloned to 175 MB: C: shrinks, recovery moves, write verified' (($g -eq 0) -and ((Get-Item "$nt\o-gpt.img").Length -eq 175MB) -and (LogHas "$nt\o-gpt.log" 'Volume #3 will be smaller') -and (LogHas "$nt\o-gpt.log" 'Write verified'))
        $m = S01 (120MB) @('clone',"`"$nt\mbr.img`"","`"$nt\o-mbr.img`"",'--yes') 'o-mbr'
        Check 'T-S01 MBR disk 154 MB cloned to 120 MB' (($m -eq 0) -and ((Get-Item "$nt\o-mbr.img").Length -eq 120MB))
        $b = S01 0 @('backup',"`"$nt\gpt.img`"","`"$nt\g.ddup`"",'--password','pw') 'b-gpt'
        $r = S01 (172MB) @('restore',"`"$nt\g.ddup`"","`"$nt\o-res.img`"",'--password','pw','--yes','--verify-write') 'o-res'
        Check 'T-S01 encrypted image restored to a smaller disk (172 MB)' (($b -eq 0) -and ($r -eq 0) -and ((Get-Item "$nt\o-res.img").Length -eq 172MB) -and (LogHas "$nt\o-res.log" 'will be smaller'))
        $t = S01 (150MB) @('clone',"`"$nt\tail.img`"","`"$nt\o-tail.img`"",'--yes') 'o-tail'
        Check 'T-S01 data at the end of C:: refused, asks to shrink volume #3 by an exact size first, nothing written' (($t -ne 0) -and -not (Test-Path "$nt\o-tail.img") -and (LogMatch "$nt\o-tail.log" 'Shrink volume #3 in Windows \(Disk Management .+\) by at least \d+ MB'))
        $d = S01 (90MB) @('clone',"`"$nt\gpt.img`"","`"$nt\o-small.img`"",'--yes') 'o-small'
        Check 'T-S01 target below the data: refused with data and target size' (($d -ne 0) -and -not (Test-Path "$nt\o-small.img") -and (LogHas "$nt\o-small.log" 'The data does not fit: the source disk holds'))
        $f = S01 (205MB) @('clone',"`"$nt\gpt.img`"","`"$nt\o-big.img`"",'--yes') 'o-big'
        Check 'T-S01 a target at least as big as the source: the copy of today (nothing shrunk)' (($f -eq 0) -and -not (LogHas "$nt\o-big.log" 'will be smaller'))
        # T-S03: C: is 80 MiB of its 128 MiB slot, the 48 MiB behind it unallocated and full of junk, then the recovery partition.
        # To 160 MB: the recovery partition moves right behind C:; the gap (source 129-177 MiB) reaches past the target's end and
        # must not be copied: the target file keeps exactly its size. Clone (verified) and restore from an image.
        $gc = S01 (160MB) @('clone',"`"$nt\gap.img`"","`"$nt\o-gap.img`"",'--yes','--verify-write') 'o-gap'
        Check 'T-S03 gap before the recovery partition: cloned to 160 MB, target exactly 160 MB, write verified' (($gc -eq 0) -and ((Get-Item "$nt\o-gap.img").Length -eq 160MB) -and (LogHas "$nt\o-gap.log" 'Write verified'))
        $gb = S01 0 @('backup',"`"$nt\gap.img`"","`"$nt\gap.ddup`"") 'b-gap'
        $gr = S01 (160MB) @('restore',"`"$nt\gap.ddup`"","`"$nt\o-gapr.img`"",'--yes','--verify-write') 'o-gapr'
        Check 'T-S03 gap: image restored to 160 MB, target exactly 160 MB' (($gb -eq 0) -and ($gr -eq 0) -and ((Get-Item "$nt\o-gapr.img").Length -eq 160MB))
        Remove-Item Env:\DDUP_TEST_SHRINK_MARGIN
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $ck = Dock 'for x in o-gpt:gpt o-mbr:mbr o-res:gpt o-gap:gap o-gapr:gap; do echo == ${x%%:*}; sh /w/check-ntfs.sh /w/${x%%:*}.img /w/${x##*:}.sha; done'
        $okCount = ([regex]::Matches($dockOut, '(?m)^CHECK OK')).Count
        Check "T-S01 ntfs-3g: shrunk and moved volumes consistent, files identical, tables valid ($($sw.ElapsedMilliseconds) ms)" (($ck -eq 0) -and ($okCount -eq 5) -and -not $dockOut.Contains('CHECK FAILED'))
        # The recovery partition of the gap copies starts right behind C: (49 + 80 MiB = sector 264192).
        $gapMoved = ([regex]::Matches($dockOut, '(?m)^--- partition 4: start 264192,')).Count
        Check 'T-S03 ntfs-3g: gap copies have the recovery partition directly after C:, files identical' (($okCount -eq 5) -and ($gapMoved -eq 2))
        if ($okCount -ne 5 -or $gapMoved -ne 2) { $dockOut }
    }
    Remove-Item "$nt\*.img", "$nt\*.ddup", "$nt\*.vol" -Force -ErrorAction SilentlyContinue
}

# The release exe has no test hooks. Every hook of the test build is an environment variable named DDUP_TEST_<something> (the prefix
# covers all of them), and the strings of a .NET assembly are stored as UTF-16 (ASCII is checked as well, for names in resources).
$relPath = Join-Path (Split-Path $PSScriptRoot) 'dist\DiskDuplicator.exe'
if (-not (Test-Path $relPath)) { $relPath = Join-Path $PSScriptRoot 'DiskDuplicator.exe' }
$relBytes = [IO.File]::ReadAllBytes($relPath)
Check 'release exe (dist\DiskDuplicator.exe) contains no DDUP_TEST string, neither ASCII nor UTF-16' (-not ([Text.Encoding]::ASCII.GetString($relBytes).Contains('DDUP_TEST')) -and -not ([Text.Encoding]::Unicode.GetString($relBytes).Contains('DDUP_TEST')) -and -not ([Text.Encoding]::Unicode.GetString($relBytes, 1, $relBytes.Length - 1 - (($relBytes.Length - 1) % 2)).Contains('DDUP_TEST')))

$relText = [Text.Encoding]::ASCII.GetString($relBytes) + [Text.Encoding]::Unicode.GetString($relBytes) + [Text.Encoding]::Unicode.GetString($relBytes, 1, $relBytes.Length - 1 - (($relBytes.Length - 1) % 2))
Check 'T-U17 release exe has no usb-run command, no DDUP_TEST_USB hook name' (-not $relText.Contains('usb-run') -and -not $relText.Contains('DDUP_TEST_USB') -and -not $relText.Contains('ALLOW_VHD'))
$testBytes = [IO.File]::ReadAllBytes($exe)
$testText = [Text.Encoding]::Unicode.GetString($testBytes) + [Text.Encoding]::Unicode.GetString($testBytes, 1, $testBytes.Length - 1 - (($testBytes.Length - 1) % 2))
Check 'T-U17 test exe has the usb hooks (so the check above means something)' ($testText.Contains('DDUP_TEST_USB_ALLOW_VHD') -and $testText.Contains('usb-run'))

"--- log of first backup ---"; Get-Content "$Dir\a.log"
"FAILED: $fail"
