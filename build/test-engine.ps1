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

# --- rescue copy of a damaged source ---
# The test build simulates faults on a file source (VERIFYTEST only):
#   DDUP_TEST_BAD=none | offset:length[:ms],...  reads overlapping a range fail with ERROR_CRC, reported as taking ms
#   DDUP_TEST_LOST=offset                        from the first read reaching it the device is gone
# With either variable set, a file source goes through the same rescue code as a disk.
$size = (Get-Item $src).Length
$srcBytes = [IO.File]::ReadAllBytes($src)
$B1 = 3158016; $L1 = 4096          # 4 KiB at 3 MiB + 12 KiB (inside one 64 KiB piece)
$B2 = 6291456; $L2 = 3145728       # 3 MiB at 6 MiB
$badSpec = "${B1}:${L1},${B2}:${L2}"
function Expect($name, $ranges) {
    $e = [byte[]]$srcBytes.Clone()
    foreach ($r in $ranges) { [Array]::Clear($e, [int]$r[0], [int]$r[1]) }
    [IO.File]::WriteAllBytes("$Dir\$name", $e); Hash "$Dir\$name"
}
function NewestDiag($d) { $f = DiagFiles $d; if ($f.Count -gt 0) { Get-Content $f[-1].FullName -Raw -Encoding UTF8 } else { '' } }
function Maps($d) { @(Get-ChildItem $d -Filter 'rescue-*.map' -File -ErrorAction SilentlyContinue) }
function MapText($d) { $m = Maps $d; if ($m.Count -eq 1) { [IO.File]::ReadAllText($m[0].FullName) } else { '' } }
function Faults($bad, $lost) {
    if ($bad) { $env:DDUP_TEST_BAD = $bad } else { Remove-Item Env:\DDUP_TEST_BAD -ErrorAction SilentlyContinue }
    if ($lost) { $env:DDUP_TEST_LOST = "$lost" } else { Remove-Item Env:\DDUP_TEST_LOST -ErrorAction SilentlyContinue }
}
function LowestRead($diag) { if ($diag -match 'test hook: source reads: \d+ calls, (\d+) bytes, lowest offset read (-?\d+)') { [long]$Matches[2] } else { -2 } }
function FileText($f) { if (Test-Path $f) { Get-Content $f -Raw -Encoding UTF8 } else { '' } }
$expHash = Expect 'exp-bad.img' @(@($B1, $L1), @($B2, $L2))
try {
    # 1. two bad areas
    $env:DDUP_TEST_LOGDIR = "$Dir\r1"; Faults $badSpec $null
    Check 'rescue clone, two bad areas: exit code 2' ((Run @('clone',"`"$src`"","`"$Dir\r1.out`"",'--lang','en','--log',"`"$Dir\r1.log`"")) -eq 2)
    Check 'rescue clone: target equals the source except the bad areas, which are zeros' ((Hash "$Dir\r1.out") -eq $expHash)
    $t1 = FileText "$Dir\r1.log"
    Check 'rescue clone: summary numbers exact' ($t1 -match 'Unreadable: 3[.,]0 MB \(3149824 bytes\) in 2 areas, the largest 3[.,]0 MB' -and $t1.Contains("offset $B1, 4") -and $t1.Contains("offset $B2, 3"))
    Check 'rescue clone: status line says completed with unreadable areas' ($t1.Contains('Completed with unreadable areas') -and -not $t1.Contains('OK  '))
    $mt = MapText "$Dir\r1"
    Check 'rescue clone: the map is kept and lists exactly the bad areas' ($mt.Contains("`n$B1 $L1 bad`n") -and $mt.Contains("`n$B2 $L2 bad`n") -and $mt.Contains('status=finished') -and ([regex]::Matches($mt, ' bad\n')).Count -eq 2)
    Check 'rescue clone: the map path is shown' ($t1.Contains('Map of the damaged areas: ') -and $t1.Contains('rescue-'))
    # 3. order of work: the area after the damage is copied in pass 1, before any sector-level read
    $d1 = NewestDiag "$Dir\r1"; $rescueDiag = $d1
    $p1 = $d1.IndexOf('pass 1 finished'); $s1 = $d1.IndexOf('sector by sector')
    $copied1 = if ($d1 -match 'pass 1 finished in [0-9.]+ s: copied (\d+) bytes') { [long]$Matches[1] } else { 0 }
    Check 'rescue order: pass 1 copied past the damage before any sector-level read' ($p1 -gt 0 -and $s1 -gt $p1 -and $copied1 -ge ($size - 5MB) -and $d1.IndexOf('pass 2 (trim) started') -gt $p1)
    Check 'rescue diag: skip decisions, passes and the final map summary logged' ($d1.Contains('pass 1: skipping 1048576 bytes ahead') -and $d1.Contains('pass 3 finished') -and $d1.Contains('rescue result: unreadable 3149824 bytes') -and $d1 -match 'WARN  RESULT: completed with unreadable areas')

    # 2. the same source without faults, through the same code
    $env:DDUP_TEST_LOGDIR = "$Dir\r2"; Faults 'none' $null
    Check 'rescue clone without faults: exit 0' ((Run @('clone',"`"$src`"","`"$Dir\r2.out`"",'--lang','en','--log',"`"$Dir\r2.log`"")) -eq 0)
    Check 'rescue clone without faults: identical, no map left, nothing reported unreadable' (((Hash "$Dir\r2.out") -eq $h) -and (Maps "$Dir\r2").Count -eq 0 -and -not (FileText "$Dir\r2.log").Contains('nreadable'))

    # 4. the source vanishes at 40 %, then the copy is continued
    $lostAt = [long][math]::Floor($size * 0.4)
    $env:DDUP_TEST_LOGDIR = "$Dir\r4"; Faults $null $lostAt
    Check 'device lost at 40%: exit 1' ((Run @('clone',"`"$src`"","`"$Dir\r4.out`"",'--lang','en','--log',"`"$Dir\r4a.log`"")) -eq 1)
    $t4 = FileText "$Dir\r4a.log"
    Check 'device lost: source stopped responding, progress saved' ($t4.Contains('The source disk stopped responding') -and $t4.Contains('Progress is saved'))
    $mt = MapText "$Dir\r4"
    $mc = if ($mt -match 'summary=copied (\d+),') { [long]$Matches[1] } else { 0 }
    Check 'device lost: the map exists with about 40% copied' ($mt.Contains('status=stopped') -and $mc -ge ($size * 0.35) -and $mc -le $lostAt)
    $lostDiag1 = NewestDiag "$Dir\r4"
    Faults 'none' $null
    Check 'resume: exit 0' ((Run @('clone',"`"$src`"","`"$Dir\r4.out`"",'--resume','--lang','en','--log',"`"$Dir\r4b.log`"")) -eq 0)
    Check 'resume: target identical to the source, map deleted' (((Hash "$Dir\r4.out") -eq $h) -and (Maps "$Dir\r4").Count -eq 0 -and (FileText "$Dir\r4b.log").Contains('Continuing an unfinished copy'))
    $lostDiag2 = NewestDiag "$Dir\r4"
    $low = LowestRead $lostDiag2
    Check 'resume: the part copied before was not read again' ($low -ge $mc -and $lostDiag2.Contains('resume: continuing the copy'))

    # 5. no resume when the target changed, the options differ, or resume was not asked for
    $env:DDUP_TEST_LOGDIR = "$Dir\r5"
    Faults $null $lostAt; $null = Run @('clone',"`"$src`"","`"$Dir\r5.out`"")
    $fx = [IO.File]::Open("$Dir\r5.out", 'Open', 'ReadWrite'); $fx.Position = 100; $bx = $fx.ReadByte(); $fx.Position = 100; $fx.WriteByte(($bx -bxor 0x5A)); $fx.Close()
    Faults 'none' $null
    Check 'resume refused when the target changed: starts over and completes' (((Run @('clone',"`"$src`"","`"$Dir\r5.out`"",'--resume','--lang','en','--log',"`"$Dir\r5a.log`"")) -eq 0) -and (FileText "$Dir\r5a.log").Contains('cannot be continued: the target disk was changed') -and (LowestRead (NewestDiag "$Dir\r5")) -eq 0 -and (Hash "$Dir\r5.out") -eq $h)
    Faults $null $lostAt; $null = Run @('clone',"`"$src`"","`"$Dir\r5.out`"")
    Faults 'none' $null
    Check 'resume refused when the options differ: starts over' (((Run @('clone',"`"$src`"","`"$Dir\r5.out`"",'--resume','--no-grow','--lang','en','--log',"`"$Dir\r5b.log`"")) -eq 0) -and (FileText "$Dir\r5b.log").Contains('cannot be continued: the options') -and (LowestRead (NewestDiag "$Dir\r5")) -eq 0)
    Faults $null $lostAt; $null = Run @('clone',"`"$src`"","`"$Dir\r5.out`"")
    Faults 'none' $null
    Check 'without --resume an unfinished copy is started over, and says so' (((Run @('clone',"`"$src`"","`"$Dir\r5.out`"",'--lang','en','--log',"`"$Dir\r5c.log`"")) -eq 0) -and (FileText "$Dir\r5c.log").Contains('this job starts from the beginning') -and (LowestRead (NewestDiag "$Dir\r5")) -eq 0 -and (Maps "$Dir\r5").Count -eq 0)

    # 6. time budget: a large area whose reads fail after 20 s each (simulated)
    $env:DDUP_TEST_LOGDIR = "$Dir\r6"; Faults '10485760:20971520:20000' $null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $c6 = Run @('clone',"`"$src`"","`"$Dir\r6.out`"",'--rescue-budget','0','--lang','en','--log',"`"$Dir\r6.log`"")
    $t6 = FileText "$Dir\r6.log"
    $nb = if ($t6 -match 'not read because of the time limit: .*\((\d+) bytes\)') { [long]$Matches[1] } else { 0 }
    Check '--rescue-budget 0: exit 2, finishes quickly, the area counted as not read because of the limit' ($c6 -eq 2 -and $sw.Elapsed.TotalSeconds -lt 60 -and $nb -ge 20971520 -and -not (NewestDiag "$Dir\r6").Contains('pass 2 (trim) started'))
    $env:DDUP_TEST_LOGDIR = "$Dir\r6b"
    $c6 = Run @('clone',"`"$src`"","`"$Dir\r6b.out`"",'--rescue-budget','1','--lang','en','--log',"`"$Dir\r6b.log`"")
    Check '--rescue-budget 1: passes 2-3 stop once 1 min was spent in failed reads' ($c6 -eq 2 -and (FileText "$Dir\r6b.log").Contains('The time limit for damaged areas (1 min) is used up') -and (NewestDiag "$Dir\r6b").Contains('time budget used up: 60000 ms'))

    # 7. image backup of a damaged source: restores and verifies with the unchanged reader
    $env:DDUP_TEST_LOGDIR = "$Dir\r7"; Faults $badSpec $null
    Check 'rescue backup: exit 2, side file used and removed' (((Run @('backup',"`"$src`"","`"$Dir\r7.ddup`"",'--password','x','--lang','en','--log',"`"$Dir\r7.log`"")) -eq 2) -and (FileText "$Dir\r7.log").Contains('side file next to the image') -and -not (Test-Path "$Dir\r7.ddup.rescue.tmp"))
    $env:DDUP_TEST_NOSPACE = '1'
    Check 'rescue backup without room for a side file: exit 2, damaged chunks rescued in place' (((Run @('backup',"`"$src`"","`"$Dir\r7n.ddup`"",'--lang','en','--log',"`"$Dir\r7n.log`"")) -eq 2) -and (FileText "$Dir\r7n.log").Contains('No room for a side file') -and (FileText "$Dir\r7n.log") -match '\(3149824 bytes\) in 2 areas')
    Remove-Item Env:\DDUP_TEST_NOSPACE
    Faults $null $null
    Check 'rescue backup: the image verifies' (((Run @('verify',"`"$Dir\r7.ddup`"",'--password','x')) -eq 0) -and ((Run @('verify',"`"$Dir\r7n.ddup`"")) -eq 0))
    Check 'rescue backup: restored data equals the source with zeros in the bad areas' (((Run @('restore',"`"$Dir\r7.ddup`"","`"$Dir\r7.out`"",'--password','x')) -eq 0) -and ((Run @('restore',"`"$Dir\r7n.ddup`"","`"$Dir\r7n.out`"")) -eq 0) -and (Hash "$Dir\r7.out") -eq $expHash -and (Hash "$Dir\r7n.out") -eq $expHash)

    # 8. a target with old contents (0xFF): the bad areas become zeros, not old data
    $env:DDUP_TEST_LOGDIR = "$Dir\r8"; Faults $badSpec $null
    $ff = New-Object byte[] (1MB); for ($i = 0; $i -lt $ff.Length; $i++) { $ff[$i] = 0xFF }
    $fo = [IO.File]::Create("$Dir\r8.out"); $left = $size
    while ($left -gt 0) { $n = [math]::Min($left, $ff.Length); $fo.Write($ff, 0, $n); $left -= $n }
    $fo.Close()
    Check 'stale data: bad areas on a 0xFF target are zeros' (((Run @('clone',"`"$src`"","`"$Dir\r8.out`"")) -eq 2) -and (Hash "$Dir\r8.out") -eq $expHash)

    # 9. read-back verification together with bad areas
    $env:DDUP_TEST_LOGDIR = "$Dir\r9"
    Check 'verify-write with bad areas: exit 2, write verified' (((Run @('clone',"`"$src`"","`"$Dir\r9.out`"",'--verify-write','--lang','en','--log',"`"$Dir\r9.log`"")) -eq 2) -and (FileText "$Dir\r9.log").Contains('Write verified:') -and (Hash "$Dir\r9.out") -eq $expHash)
} finally {
    Faults $null $null
    Remove-Item Env:\DDUP_TEST_NOSPACE -ErrorAction SilentlyContinue
    Remove-Item Env:\DDUP_TEST_LOGDIR -ErrorAction SilentlyContinue
}

"--- log of first backup ---"; Get-Content "$Dir\a.log"
"--- io self-test ---"; Get-Content "$Dir\io.log"
"--- diagnostic log of a successful job ---"; $okLog
"--- diagnostic log of a failed job ---"; $failLog
"--- command line log of the rescue clone with two bad areas ---"; FileText "$Dir\r1.log"
"--- diagnostic log of the rescue clone with two bad areas ---"; $rescueDiag
"--- diagnostic log: the source vanishes at 40% ---"; $lostDiag1
"--- diagnostic log: the copy is continued ---"; $lostDiag2
"FAILED: $fail"
