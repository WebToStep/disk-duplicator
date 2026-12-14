# T-U04 probe: compile the non-UI sources with the .NET Framework 4 csc.exe, without WPF references, and list what still binds
# the engine to WPF or to Windows. Nothing in src\ is changed; sources are only read.
#   .\probes\mono\compile-engine.ps1 -Out <scratch folder> [-Src <copy of src with probe patches>] [-NoManagement] [-Exclude "a.cs;b.cs"] [-Extra "shim.cs;..."] [-Name pass1]
param([Parameter(Mandatory = $true)][string]$Out, [string]$Src = "", [switch]$NoManagement, [string]$Exclude = "", [string]$Extra = "", [string]$Name = 'engine', [string]$Define = 'VERIFYTEST')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
New-Item -ItemType Directory -Force $Out | Out-Null
$ui = @("Ui.cs", "UiPartitions.cs", "UpdateGlow.cs") + ($Exclude -split ";")
if (-not $Src) { $Src = Join-Path $root "src" }
$files = Get-ChildItem (Join-Path $Src "*.cs") | Where-Object { $ui -notcontains $_.Name } | ForEach-Object { $_.FullName }
# /noconfig: csc.rsp next to csc.exe silently adds ~40 references (System.Management, System.Windows.Forms, System.Drawing, ...);
# without it, every reference the engine really needs has to be named here.
$a = @('/nologo', '/noconfig', '/preferreduilang:en-US', '/target:exe', '/platform:anycpu', '/unsafe', '/utf8output', '/codepage:65001', '/warn:3',
    "/out:$Out\$Name.exe", '/r:System.dll', '/r:System.Core.dll', '/r:System.Web.Extensions.dll')
if (-not $NoManagement) { $a += '/r:System.Management.dll' }
if ($Define) { $a += "/define:$Define" }
$a += $files
$a += @($Extra -split ";" | Where-Object { $_ })
& $csc $a 2>&1 | Out-File -Encoding ascii "$Out\$Name.txt"
"exit $LASTEXITCODE; errors: " + @(Select-String -Path "$Out\$Name.txt" -Pattern "error CS").Count + "; warnings: " + @(Select-String -Path "$Out\$Name.txt" -Pattern ': warning ').Count
exit $LASTEXITCODE
