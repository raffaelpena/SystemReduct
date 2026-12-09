param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDir = Join-Path $root "bin"
$outExe = Join-Path $outDir "SystemReduct.exe"
$manifest = Join-Path $root "app.manifest"
$iconPath = Join-Path $root "assets\SystemReduct.ico"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

if (-not (Test-Path $csc)) {
    throw "Compilador csc.exe nao encontrado em $csc"
}

if (-not (Test-Path $iconPath)) {
    & (Join-Path $root "scripts\generate-icon.ps1")
}

if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir | Out-Null
}

$sources = Get-ChildItem -Path (Join-Path $root "src") -Filter "*.cs" -Recurse | ForEach-Object { $_.FullName }

$modeFlags = if ($Configuration -eq "Debug") {
    @("/debug:full", "/define:DEBUG")
} else {
    @("/optimize+")
}

$args = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/warnaserror+",
    "/utf8output",
    "/win32manifest:$manifest",
    "/win32icon:$iconPath",
    "/out:$outExe",
    "/r:$fw\WPF\PresentationFramework.dll",
    "/r:$fw\WPF\PresentationCore.dll",
    "/r:$fw\WPF\WindowsBase.dll",
    "/r:$fw\System.Xaml.dll",
    "/r:$fw\System.Core.dll",
    "/r:$fw\System.Management.dll",
    "/r:$fw\System.Runtime.Serialization.dll",
    "/r:$fw\System.Xml.dll",
    "/r:$fw\System.Windows.Forms.dll",
    "/r:$fw\System.Drawing.dll"
) + $modeFlags + $sources

Write-Host "Compilando SystemReduct [$Configuration] ($($sources.Count) arquivos C#)..." -ForegroundColor Cyan
& $csc @args

if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilacao (codigo $LASTEXITCODE)."
}

Write-Host "Build concluido com sucesso: $outExe" -ForegroundColor Green
