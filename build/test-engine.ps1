param([string]$Dir)
$ErrorActionPreference='Stop'
$exe = Join-Path $PSScriptRoot 'DiskDuplicator.test.exe'
function Run([string[]]$a) { $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }
function Hash($f) { (Get-FileHash $f -Algorithm SHA256).Hash }
$fail = 0
function Check($name, $cond) { if ($cond) { "PASS  $name" } else { "FAIL  $name"; $script:fail++ } }
# The test build writes its diagnostic logs here instead of next to the exe (DDUP_TEST_LOGDIR, VERIFYTEST only).
$env:DDUP_TEST_LOGDIR = "$Dir\diag"
$diagName = '^\d{8}-\d{6}-[a-z]+(-\d{1,2})?\.log$'
function DiagFiles($d) { @(Get-ChildItem $d -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match $diagName } | Sort-Object Name) }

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
Check 'health score self-test' (((Run @('health-selftest','--log',"`"$Dir\hs.log`"")) -eq 0) -and (LogHas "$Dir\hs.log" 'selftest OK'))
Check 'disk target without --yes refused' ((Run @('restore',"`"$Dir\b.ddup`"",'disk:0')) -eq 2)
Check 'failed backup leaves no file' ((Run @('backup',"`"$Dir\missing.img`"","`"$Dir\e.ddup`"")) -eq 1 -and -not (Test-Path "$Dir\e.ddup"))

# diagnostic log of a successful job
$env:DDUP_TEST_LOGDIR = "$Dir\diag1"
Check 'diag: backup with password' ((Run @('backup',"`"$src`"","`"$Dir\g.ddup`"",'--password','"s3cret pass"','--lang','en')) -eq 0)
$dl = DiagFiles "$Dir\diag1"
$dt = if ($dl.Count -eq 1) { Get-Content $dl[0].FullName -Raw -Encoding UTF8 } else { '' }
Check 'diag: one log file named yyyyMMdd-HHmmss-backup.log' ($dl.Count -eq 1 -and $dl[0].Name -match '^\d{8}-\d{6}-backup\.log$')
Check 'diag: header (version, os, elevated, language)' ($dt.Contains('diagnostic log') -and $dt.Contains('os: ') -and $dt.Contains('elevated: ') -and $dt.Contains('ui language: en'))
Check 'diag: options line, password only as yes/no' ($dt.Contains('options: compress yes, vss yes') -and $dt.Contains('password: yes') -and -not $dt.Contains('s3cret'))
Check 'diag: shown log lines mirrored' ($dt.Contains('[shown] Encryption: AES-256-GCM'))
Check 'diag: final success line' (($dt.TrimEnd() -split "`n")[-1] -match 'INFO  RESULT: success; total time')
$okLog = $dt

# diagnostic log of a failed job; the command line prints its path last
$env:DDUP_TEST_LOGDIR = "$Dir\diag2"
Check 'diag: failed clone exits 1' ((Run @('clone',"`"$Dir\missing.img`"","`"$Dir\h.out`"",'--lang','en','--log',"`"$Dir\h.log`"")) -eq 1)
$dl = DiagFiles "$Dir\diag2"
$dt = if ($dl.Count -eq 1) { Get-Content $dl[0].FullName -Raw -Encoding UTF8 } else { '' }
Check 'diag: failed job has an ERROR line with the exception' ($dt -match 'ERROR exception: System\.IO\.')
Check 'diag: final failed line' (($dt.TrimEnd() -split "`n")[-1] -match 'ERROR RESULT: failed: ')
$hl = if (Test-Path "$Dir\h.log") { @(Get-Content "$Dir\h.log" -Encoding UTF8 | Where-Object { $_ -ne '' }) } else { @() }
Check 'diag: CLI prints the log path as the last line' ($dl.Count -eq 1 -and $hl.Count -gt 0 -and $hl[-1] -eq ('Diagnostic log: ' + $dl[0].FullName))
$failLog = $dt

# rotation: the newest 20 log files stay; other files are never touched
New-Item -ItemType Directory -Force "$Dir\diag3" | Out-Null
for ($i = 10; $i -lt 35; $i++) { Set-Content "$Dir\diag3\20000101-0000$i-backup.log" 'old' }
Set-Content "$Dir\diag3\notes.txt" 'x'; Set-Content "$Dir\diag3\keep-me.log" 'x'
$env:DDUP_TEST_LOGDIR = "$Dir\diag3"
Check 'diag rotation: job runs' ((Run @('verify',"`"$Dir\b.ddup`"")) -eq 0)
$dl = DiagFiles "$Dir\diag3"
Check 'diag rotation: 20 newest kept' ($dl.Count -eq 20 -and $dl[0].Name -eq '20000101-000016-backup.log' -and $dl[-1].Name -match 'verify\.log$')
Check 'diag rotation: other files untouched' ((Test-Path "$Dir\diag3\notes.txt") -and (Test-Path "$Dir\diag3\keep-me.log"))

# without the test override the log goes to DiskDuplicator-logs next to the exe
Remove-Item Env:\DDUP_TEST_LOGDIR
$exeLogs = Join-Path $PSScriptRoot 'DiskDuplicator-logs'
$before = @(DiagFiles $exeLogs | ForEach-Object { $_.Name })
Check 'diag: default folder next to the exe' (((Run @('verify',"`"$Dir\b.ddup`"")) -eq 0) -and @(DiagFiles $exeLogs | Where-Object { $before -notcontains $_.Name }).Count -eq 1)
DiagFiles $exeLogs | Where-Object { $before -notcontains $_.Name } | Remove-Item

# error classification and the tolerant-read rules on a simulated disk
Check 'I/O self-test: error classifier' (((Run @('io-selftest','--log',"`"$Dir\io.log`"")) -eq 0) -and (LogHas "$Dir\io.log" 'ok    classify: device gone'))
Check 'I/O self-test: tolerant read rules' ((LogHas "$Dir\io.log" 'selftest OK') -and -not (LogHas "$Dir\io.log" 'FAIL'))

"--- log of first backup ---"; Get-Content "$Dir\a.log"
"--- io self-test ---"; Get-Content "$Dir\io.log"
"--- diagnostic log of a successful job ---"; $okLog
"--- diagnostic log of a failed job ---"; $failLog
"FAILED: $fail"
