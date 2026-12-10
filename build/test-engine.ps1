param([string]$Dir)
$ErrorActionPreference='Stop'
$exe = Join-Path $PSScriptRoot 'DiskDuplicator.test.exe'
function Run([string[]]$a) { $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
function Hash($f) { (Get-FileHash $f -Algorithm SHA256).Hash }
$fail = 0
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
[IO.File]::WriteAllBytes("$Dir\c.ddup", $img[0..($img.Length-200)])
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
Check 'health score self-test' (((Run @('health-selftest','--log',"`"$Dir\hs.log`"")) -eq 0) -and (LogHas "$Dir\hs.log" 'selftest OK'))
Check 'disk target without --yes refused' ((Run @('restore',"`"$Dir\b.ddup`"",'disk:0')) -eq 2)
Check 'failed backup leaves no file' ((Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e.ddup`"")) -eq 1 -and -not (Test-Path "$Dir\e.ddup"))
"--- log of first backup ---"; Get-Content "$Dir\a.log"
"FAILED: $fail"
