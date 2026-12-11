# Speed benchmark of the copy engine on plain files (no administrator rights, no disks touched).
#   build\bench.ps1 -Dir <empty folder> [-SizeMB 768] [-Keep]
# Uses build\DiskDuplicator.test.exe (asInvoker manifest; the release exe asks for elevation). The engine code is the same.
# The source file is a third random bytes, a third compressible text and a third zeros, in 1 MiB pieces, fixed seed.
param([Parameter(Mandatory = $true)][string]$Dir, [int]$SizeMB = 768, [switch]$Keep)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'DiskDuplicator.test.exe'
if (-not (Test-Path $exe)) { throw "Build first: build.ps1 -Test ($exe not found)" }
New-Item -ItemType Directory -Force $Dir | Out-Null
if (@(Get-ChildItem $Dir -Force).Count -gt 0) { throw "The folder must be empty: $Dir" }
$env:DDUP_TEST_LOGDIR = "$Dir\diag"
$env:BENCH_PW = 'bench password'

# --- source file: written in 1 MiB chunks, never a big array ---
$src = "$Dir\src.bin"
$rnd = New-Object Random 12345
$b = New-Object byte[] (1MB)
$txt = [Text.Encoding]::ASCII.GetBytes(('The quick brown fox jumps over the lazy dog. Pack my box with five dozen liquor jugs. ' * 13000).Substring(0, 1MB))
$zero = New-Object byte[] (1MB)
$fs = [IO.File]::Create($src)
for ($i = 0; $i -lt $SizeMB; $i++) {
    switch ($i % 3) {
        0 { $rnd.NextBytes($b); $fs.Write($b, 0, $b.Length) }
        1 { $txt[0] = [byte]($i % 251); $txt[1] = [byte]($i % 241); $fs.Write($txt, 0, $txt.Length) }
        2 { $fs.Write($zero, 0, $zero.Length) }
    }
}
$fs.Close()
$srcHash = (Get-FileHash $src -Algorithm SHA256).Hash
$bytes = (Get-Item $src).Length

$rows = @()
function Step($name, [string[]]$a, $outFile) {
    $log = "$Dir\$($name -replace '[^a-z0-9]', '_').log"
    $a += @('--lang', 'en', '--log', "`"$log`"")
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden
    $sw.Stop()
    $sec = $sw.Elapsed.TotalSeconds
    $line = ''
    if (Test-Path $log) { $m = [regex]::Match((Get-Content $log -Raw), 'Time by stage:[^\r\n]*'); if ($m.Success) { $line = $m.Value } }
    $mbs = if ($sec -gt 0) { $bytes / 1MB / $sec } else { 0 }
    $size = if ($outFile -and (Test-Path $outFile)) { (Get-Item $outFile).Length } else { 0 }
    "{0,-34} exit {1}  {2,7:N1} s  {3,7:N0} MB/s" -f $name, $p.ExitCode, $sec, $mbs
    "    $line"
    if ($p.ExitCode -ne 0) { throw "$name failed with exit code $($p.ExitCode)" }
    $script:rows += New-Object PSObject -Property @{ Step = $name; Seconds = [math]::Round($sec, 1); MBs = [math]::Round($mbs); Out = $size }
}

try {
    "Source: $SizeMB MiB, sha256 $srcHash"
    Step 'backup, compression'            @('backup', "`"$src`"", "`"$Dir\c.ddup`"") "$Dir\c.ddup"
    Step 'backup, compression + password' @('backup', "`"$src`"", "`"$Dir\e.ddup`"", '--password-env', 'BENCH_PW') "$Dir\e.ddup"
    Step 'backup, no compression'         @('backup', "`"$src`"", "`"$Dir\n.ddup`"", '--no-compress') "$Dir\n.ddup"
    Step 'verify (compressed image)'      @('verify', "`"$Dir\c.ddup`"") $null
    Step 'verify (encrypted image)'       @('verify', "`"$Dir\e.ddup`"", '--password-env', 'BENCH_PW') $null
    Step 'restore (compressed image)'     @('restore', "`"$Dir\c.ddup`"", "`"$Dir\r1.out`"") "$Dir\r1.out"
    Step 'restore (encrypted image)'      @('restore', "`"$Dir\e.ddup`"", "`"$Dir\r2.out`"", '--password-env', 'BENCH_PW') "$Dir\r2.out"
    Step 'restore (uncompressed image)'   @('restore', "`"$Dir\n.ddup`"", "`"$Dir\r3.out`"") "$Dir\r3.out"
    Step 'clone file to file'             @('clone', "`"$src`"", "`"$Dir\k.out`"") "$Dir\k.out"
    $ok = $true
    foreach ($f in 'r1.out', 'r2.out', 'r3.out', 'k.out') {
        $h = (Get-FileHash "$Dir\$f" -Algorithm SHA256).Hash
        if ($h -ne $srcHash) { "MISMATCH: $f differs from the source"; $ok = $false }
    }
    ""
    "{0,-34} {1,9} {2,8} {3,12}" -f 'Step', 'seconds', 'MB/s', 'output MiB'
    foreach ($r in $rows) { "{0,-34} {1,9:N1} {2,8:N0} {3,12:N0}" -f $r.Step, $r.Seconds, $r.MBs, ($r.Out / 1MB) }
    if ($ok) { "Restored and cloned files are identical to the source (sha256)." } else { throw 'Data mismatch' }
} finally {
    Remove-Item Env:\BENCH_PW -ErrorAction SilentlyContinue
    if (-not $Keep) { Remove-Item $Dir\* -Recurse -Force -ErrorAction SilentlyContinue }
}
