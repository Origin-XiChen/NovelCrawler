# 组装 C# 宿主 + web/（静态站点）+ icon/ 并编译 NSIS 安装包。
# 用法：powershell -File pack.ps1 [-Version 1.7.12] [-Smoke] [-FrameworkDependent] [-ReuseStage] [-KeepStage]
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Smoke,
    [switch]$FrameworkDependent,
    [switch]$ReuseStage,
    [switch]$KeepStage
)

$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$spikeDir = Split-Path -Parent $installerDir
$repoRoot = (Resolve-Path (Join-Path $spikeDir '..\..')).Path

if (-not $Version) {
    $Version = (Get-Content (Join-Path $repoRoot 'package.json') -Raw | ConvertFrom-Json).version
}
$numeric = ($Version -replace '-.*$', '').Split('.')
while ($numeric.Count -lt 4) { $numeric += '0' }
$version4 = ($numeric[0..3] -join '.')

$stage = Join-Path $installerDir '_stage'
$appOut = Join-Path $stage 'app'
$payload = Join-Path $stage 'payload'
$outDir = Join-Path $installerDir 'out'

if (-not $ReuseStage) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $appOut, $payload -Force | Out-Null

    $dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

    $selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
    Write-Host "dotnet publish（self-contained=$selfContained, version=$Version）…"
    & $dotnet publish (Join-Path $spikeDir 'NovelCrawler.Host\NovelCrawler.Host.csproj') `
        -c Release -r win-x64 --self-contained $selfContained `
        "-p:Version=$Version" -p:DebugType=None -p:DebugSymbols=false `
        -o $appOut
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败：$LASTEXITCODE" }

    Copy-Item (Join-Path $appOut '*') $payload -Recurse -Force

    $webSrc = Join-Path $repoRoot 'static'
    if (-not (Test-Path (Join-Path $webSrc 'app\index.html'))) {
        throw '缺少 static/app，请先在仓库根目录运行 npm run build:web'
    }
    if (-not (Test-Path (Join-Path $webSrc 'mobile-app\index.html'))) {
        throw '缺少 static/mobile-app，请先在仓库根目录运行 npm run build:mobile'
    }
    Copy-Item $webSrc (Join-Path $payload 'web') -Recurse -Force

    $iconSrc = Join-Path $repoRoot 'icon'
    if (Test-Path $iconSrc) {
        Copy-Item $iconSrc (Join-Path $payload 'icon') -Recurse -Force
    }
}

$makensisCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'tauri\NSIS\Bin\makensis.exe'),
    (Join-Path $env:LOCALAPPDATA 'tauri\NSIS\makensis.exe')
)
if (${env:ProgramFiles(x86)}) {
    $makensisCandidates += Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'
}
if ($env:ProgramFiles) {
    $makensisCandidates += Join-Path $env:ProgramFiles 'NSIS\makensis.exe'
}
$makensisCandidates += Get-ChildItem (Join-Path $env:LOCALAPPDATA 'electron-builder\Cache') -Filter 'makensis.exe' -Recurse -ErrorAction SilentlyContinue |
    ForEach-Object { $_.FullName }
$makensisCandidates += (Get-Command makensis -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
$makensis = $makensisCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $makensis) { throw '未找到 makensis.exe（已检查 Tauri / electron-builder 缓存 / PATH）' }

New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$defines = @('/V2', "/DVERSION=$Version", "/DVERSION4=$version4")
if ($Smoke) { $defines += '/DSMOKE' }

Push-Location $installerDir
try {
    & $makensis @defines 'NovelCrawler.nsi'
    if ($LASTEXITCODE -ne 0) { throw "makensis 失败：$LASTEXITCODE" }
}
finally {
    Pop-Location
}

$outName = if ($Smoke) { "NovelCrawlerSmoke-Setup-$Version.exe" } else { "NovelCrawler-Setup-$Version.exe" }
$outFile = Join-Path $outDir $outName
if (-not (Test-Path $outFile)) { throw "未生成安装包：$outFile" }

if (-not ($KeepStage -or $ReuseStage)) {
    Remove-Item $stage -Recurse -Force
}

Get-Item $outFile | Select-Object FullName, @{ n = 'SizeMB'; e = { [math]::Round($_.Length / 1MB, 1) } }
