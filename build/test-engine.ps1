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
"--- log of first backup ---"; Get-Content "$Dir\a.log"
"FAILED: $fail"
