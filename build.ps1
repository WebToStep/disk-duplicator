# Builds dist\DiskDuplicator.exe with the C# compiler that ships with Windows. Nothing to install.
#   .\build.ps1          release build (asks for administrator rights when started)
#   .\build.ps1 -Test    also builds build\DiskDuplicator.test.exe, which runs without elevation (for tests on plain files)
param([switch]$Test)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$fw  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) { throw ".NET Framework 4.x compiler not found: $csc" }
New-Item -ItemType Directory -Force build, dist | Out-Null

# --- icon: drawn here, so the repository holds no binary assets ---
Add-Type -AssemblyName System.Drawing
function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    function RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $d = $r * 2
        $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
        $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
        $p.CloseFigure(); $p
    }
    $bg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 31, 30, 29))
    $ac = [System.Drawing.Color]::FromArgb(255, 217, 119, 87)
    $g.FillPath($bg, (RoundRect 0 0 $s $s ($s * 0.22)))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(150, 217, 119, 87)), ([single]($s * 0.07))
    $g.DrawPath($pen, (RoundRect ($s * 0.20) ($s * 0.20) ($s * 0.40) ($s * 0.40) ($s * 0.09)))
    $g.FillPath((New-Object System.Drawing.SolidBrush $ac), (RoundRect ($s * 0.40) ($s * 0.40) ($s * 0.42) ($s * 0.42) ($s * 0.09)))
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}
$sizes = 256, 64, 48, 32, 16
$pngs = $sizes | ForEach-Object { , (New-IconPng $_) }
[System.IO.File]::WriteAllBytes("$PSScriptRoot\build\icon.png", $pngs[0])
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $bw.Write([byte]($sizes[$i] % 256)); $bw.Write([byte]($sizes[$i] % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
[System.IO.File]::WriteAllBytes("$PSScriptRoot\build\app.ico", $ico.ToArray())

# --- compile ---
function Invoke-Csc([string]$out, [string]$manifest, [string]$define) {
    $a = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/unsafe', '/utf8output', '/codepage:65001', '/warn:3',
        "/out:$out", "/win32manifest:$manifest", '/win32icon:build\app.ico',
        '/resource:src\MainWindow.xaml,MainWindow.xaml', '/resource:build\icon.png,icon.png', '/resource:build\donate-qr.png,donate-qr.png',
        '/r:System.dll', '/r:System.Core.dll', '/r:System.Management.dll', '/r:System.Xaml.dll', '/r:System.Web.Extensions.dll',
        "/r:$fw\WPF\WindowsBase.dll", "/r:$fw\WPF\PresentationCore.dll", "/r:$fw\WPF\PresentationFramework.dll")
    if ($define) { $a += "/define:$define" }
    $a += Get-ChildItem src\*.cs | ForEach-Object { $_.FullName }
    & $csc $a
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
}

# Compile next to the other build files first, so a running copy in dist\ never breaks the build.
Invoke-Csc 'build\DiskDuplicator.exe' 'src\app.manifest'
try { Copy-Item build\DiskDuplicator.exe dist\DiskDuplicator.exe -Force }
catch { Write-Warning 'dist\DiskDuplicator.exe is in use. Close the program and build again; the new build is in build\DiskDuplicator.exe.' }
if ($Test) {
    (Get-Content src\app.manifest -Raw).Replace('requireAdministrator', 'asInvoker') | Set-Content build\test.manifest -Encoding utf8
    # VERIFYTEST: a hook that damages a file target before it is read back (build\test-engine.ps1). Never in the release exe.
    Invoke-Csc 'build\DiskDuplicator.test.exe' 'build\test.manifest' 'VERIFYTEST'
    # Reports itself as version 1.9.0, so build\test-update.ps1 can try the updater against a real release.
    Invoke-Csc 'build\DiskDuplicator.old.exe' 'build\test.manifest' 'OLDVERSION'
}
Get-Item dist\DiskDuplicator.exe | ForEach-Object { "{0}  {1:N0} bytes" -f $_.FullName, $_.Length }
