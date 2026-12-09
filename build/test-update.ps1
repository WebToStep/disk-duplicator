# Tries the self-update against the real latest release on GitHub. Needs internet, no administrator rights.
# Uses build\DiskDuplicator.old.exe (a build that calls itself 1.9.0), copied into -Dir.
param([string]$Dir)
$ErrorActionPreference = 'Stop'
$fail = 0
function Check($name, $cond) { if ($cond) { "PASS  $name" } else { "FAIL  $name"; $script:fail++ } }
New-Item -ItemType Directory -Force $Dir | Out-Null
$exe = Join-Path $Dir 'DiskDuplicator.exe'
Copy-Item (Join-Path $PSScriptRoot 'DiskDuplicator.old.exe') $exe -Force
$before = (Get-FileHash $exe).Hash
function Run([string[]]$a) { $p = Start-Process $exe -ArgumentList $a -Wait -PassThru -WindowStyle Hidden; $p.ExitCode }

$rel = Invoke-RestMethod 'https://api.github.com/repos/WebToStep/disk-duplicator/releases/latest' -Headers @{ 'User-Agent' = 'DiskDuplicator-test' }
$asset = $rel.assets | Where-Object { $_.name -eq 'DiskDuplicator.exe' }
"latest release: $($rel.tag_name), $($asset.size) bytes"

Check 'check finds the newer release' ((Run @('update', 'check', '--lang', 'en', '--log', "`"$Dir\check.log`"")) -eq 0 -and (Get-Content "$Dir\check.log" -Raw) -match 'is available')
Check 'check alone changes nothing' ((Get-FileHash $exe).Hash -eq $before)
Check 'update succeeds' ((Run @('update', '--lang', 'en', '--log', "`"$Dir\update.log`"")) -eq 0)
Get-Content "$Dir\update.log" | ForEach-Object { "      $_" }
Check 'file replaced, size matches the release' ((Get-Item $exe).Length -eq $asset.size)
if ($asset.digest) { Check 'file matches the release SHA-256' (('sha256:' + (Get-FileHash $exe).Hash.ToLower()) -eq $asset.digest) }
Check 'previous version kept as .old' ((Test-Path "$exe.old") -and (Get-FileHash "$exe.old").Hash -eq $before)
Check 'no temporary file left' (-not (Test-Path "$exe.new"))
Check 'updated program runs' ((Run @('list', '--log', "`"$Dir\list.log`"")) -eq 0)
"FAILED: $fail"
