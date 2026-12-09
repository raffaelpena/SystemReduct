param(
    [switch]$SkipBuild,
    [string]$Filter = ""
)

$ErrorActionPreference = "Stop"

$testsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $testsDir
$appExe = Join-Path $root "bin\SystemReduct.exe"
$testOutDir = Join-Path $testsDir "bin"
$testExe = Join-Path $testOutDir "SystemReduct.Tests.exe"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

if (-not (Test-Path $csc)) {
    throw "Compilador csc.exe nao encontrado em $csc"
}

if (-not $SkipBuild) {
    & (Join-Path $root "build.ps1") -Configuration Release
    if ($LASTEXITCODE -ne 0) {
        throw "Falha no build do SystemReduct (codigo $LASTEXITCODE)."
    }
}

if (-not (Test-Path $appExe)) {
    throw "Executavel de referencia nao encontrado em $appExe. Rode sem -SkipBuild."
}

if (-not (Test-Path $testOutDir)) {
    New-Item -ItemType Directory -Path $testOutDir | Out-Null
}

# Copia SystemReduct.exe para o diretorio de testes para resolucao limpa de assembly pelo CLR
$copiedAppExe = Join-Path $testOutDir "SystemReduct.exe"
Copy-Item -Path $appExe -Destination $copiedAppExe -Force

$testSources = Get-ChildItem -Path $testsDir -Filter "*.cs" -File | ForEach-Object { $_.FullName }

$cscArgs = @(
    "/nologo",
    "/target:exe",
    "/platform:x64",
    "/warnaserror+",
    "/utf8output",
    "/out:$testExe",
    "/r:$copiedAppExe",
    "/r:$fw\WPF\PresentationFramework.dll",
    "/r:$fw\WPF\PresentationCore.dll",
    "/r:$fw\WPF\WindowsBase.dll",
    "/r:$fw\System.Xaml.dll",
    "/r:$fw\System.Core.dll",
    "/r:$fw\System.Runtime.Serialization.dll",
    "/r:$fw\System.Xml.dll",
    "/r:$fw\System.Drawing.dll"
) + $testSources

Write-Host "Compilando suite de testes ($($testSources.Count) arquivos C#)..." -ForegroundColor Cyan
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilacao da suite de testes (codigo $LASTEXITCODE)."
}

$runArgs = @("--exe", $appExe)
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $runArgs += @("--filter", $Filter)
}

& $testExe @runArgs
exit $LASTEXITCODE
