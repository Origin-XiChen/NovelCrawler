# 构建自绘安装向导：先编译内层经典安装包，再把它嵌入 Tauri 外壳。
# 用法：powershell -File build-installer.ps1 [-Version 1.7.12] [-Smoke] [-FrameworkDependent] [-ReuseStage] [-SkipInner]
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Smoke,
    [switch]$FrameworkDependent,
    [switch]$ReuseStage,
    [switch]$SkipInner
)

$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$spikeDir = Split-Path -Parent $installerDir
$repoRoot = (Resolve-Path (Join-Path $spikeDir '..\..')).Path
$wizardDir = Join-Path $installerDir 'wizard'
$tauriDir = Join-Path $wizardDir 'src-tauri'
$outDir = Join-Path $installerDir 'out'

if (-not $Version) {
    $Version = (Get-Content (Join-Path $repoRoot 'package.json') -Raw | ConvertFrom-Json).version
}
# Tauri 的 Windows 文件版本只接受数字，Dev 后缀只用于文件名与界面展示。
$numericVersion = ($Version -replace '-.*$', '')

$setupName = if ($Smoke) { "NovelCrawlerSmoke-Setup-$Version.exe" } else { "NovelCrawler-Setup-$Version.exe" }
$innerPath = Join-Path $outDir "inner\$setupName"

if (-not $SkipInner) {
    & (Join-Path $installerDir 'pack.ps1') -Version $Version -Inner -Smoke:$Smoke -FrameworkDependent:$FrameworkDependent -ReuseStage:$ReuseStage
    if ($LASTEXITCODE -ne 0) { throw "内层安装包构建失败：$LASTEXITCODE" }
}
if (-not (Test-Path $innerPath)) { throw "缺少内层安装包：$innerPath" }

New-Item -ItemType Directory -Path (Join-Path $tauriDir 'resources') -Force | Out-Null
Copy-Item $innerPath (Join-Path $tauriDir 'resources\setup-embedded.exe') -Force
Copy-Item (Join-Path $repoRoot 'icon\app.png') (Join-Path $wizardDir 'ui\icon.png') -Force

$tauri = Join-Path $wizardDir 'node_modules\.bin\tauri.cmd'
if (-not (Test-Path $tauri)) {
    Push-Location $wizardDir
    try {
        npm ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "npm ci 失败：$LASTEXITCODE" }
    }
    finally {
        Pop-Location
    }
}
if (-not (Test-Path $tauri)) { throw "缺少 Tauri CLI：$tauri" }

$buildDir = Join-Path $wizardDir '.build'
New-Item -ItemType Directory -Path $buildDir -Force | Out-Null
$configPath = Join-Path $buildDir 'tauri.override.json'
$overrideJson = @{ version = $numericVersion } | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($configPath, $overrideJson, (New-Object System.Text.UTF8Encoding($false)))

$oldSmoke = $env:NC_WIZARD_SMOKE
$oldVersion = $env:NC_WIZARD_VERSION
$env:NC_WIZARD_VERSION = $Version
if ($Smoke) { $env:NC_WIZARD_SMOKE = '1' } else { Remove-Item Env:NC_WIZARD_SMOKE -ErrorAction SilentlyContinue }

Push-Location $wizardDir
try {
    & $tauri build --no-bundle --ci --config $configPath
    if ($LASTEXITCODE -ne 0) { throw "Tauri 向导构建失败：$LASTEXITCODE" }
}
finally {
    Pop-Location
    $env:NC_WIZARD_SMOKE = $oldSmoke
    $env:NC_WIZARD_VERSION = $oldVersion
}

$bin = Join-Path $tauriDir 'target\release\novelcrawler-installer.exe'
if (-not (Test-Path $bin)) { throw "未生成向导：$bin" }

New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$outFile = Join-Path $outDir $setupName
Copy-Item $bin $outFile -Force

# 沙箱里构建的 exe 会继承「低完整性」标签，运行后被系统降权，WebView2 写不了用户数据目录；
# 统一把产物提到 Medium（CI 上本来就是 Medium，此步无副作用）。
foreach ($artifact in @($bin, $outFile)) {
    icacls $artifact /setintegritylevel M | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "重置完整性标签失败（可忽略）：$artifact" }
}

$fileVersion = (Get-Item $outFile).VersionInfo.FileVersion
if (-not $fileVersion -or -not $fileVersion.StartsWith($numericVersion)) {
    throw "向导文件版本未写入（期望 $numericVersion，实际 $fileVersion）"
}

Get-Item $outFile | Select-Object FullName, @{ n = 'SizeMB'; e = { [math]::Round($_.Length / 1MB, 1) } }, @{ n = 'FileVersion'; e = { $_.VersionInfo.FileVersion } }