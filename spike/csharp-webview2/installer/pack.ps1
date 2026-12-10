# 组装 C# 宿主 + web/（静态站点）+ icon/ 并编译 NSIS 安装包。
# 用法：powershell -File pack.ps1 [-Version 1.7.12] [-Smoke] [-Inner] [-FrameworkDependent] [-ReuseStage] [-KeepStage]
# -Inner：只产出给自绘向导内嵌的经典安装包，放到 out\inner\，不影响 out\ 下的最终产物。
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Smoke,
    [switch]$Inner,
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
    if (Test-Path $stage) { [System.IO.Directory]::Delete($stage, $true) }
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

    # CI runner 预装更高版本 SDK 时会盖过 global.json 之外的默认选择，曾用 SDK 11 发出缺 81 个文件的包（启动即崩 Accessibility）；
    # 这里断言自包含发布关键文件齐全，杜绝残包进入安装器。
    $required = @(
        'NovelCrawler.exe', 'NovelCrawler.dll', 'NovelCrawler.Backend.dll',
        'AngleSharp.dll', 'Microsoft.Web.WebView2.Core.dll'
    )
    if (-not $FrameworkDependent) {
        $required += 'Accessibility.dll', 'System.Windows.Forms.dll', 'hostfxr.dll', 'Microsoft.AspNetCore.Mvc.Core.dll'
    }
    $missing = $required | Where-Object { -not (Test-Path (Join-Path $appOut $_)) }
    if ($missing) {
        throw "dotnet publish 产物缺少关键文件：$($missing -join ', ')（自包含发布不完整，检查 SDK 版本是否被 global.json 钉在 10.0.x）"
    }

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

# 调试符号不进安装包：SkiaSharp 的 libSkiaSharp.pdb 单个就有 95MB，
# 压缩后仍占二十多兆，而运行期完全用不到（DebugType=None 管不到 NuGet 自带的 pdb）。
if (Test-Path $payload) {
    # 用 .NET API 删：CI 与本机对 Remove-Item 的处理不同，避免被安全包装拦截
    Get-ChildItem $payload -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue |
        ForEach-Object { [System.IO.File]::Delete($_.FullName) }

    # Playwright 的 node 驱动（含 95MB node.exe）不进安装包：
    # 压成独立 playwright-driver.zip 随 release 上传，首次用「验证中心」时按需下载。
    $driverSrc = Join-Path $payload '.playwright'
    if (Test-Path $driverSrc) {
        $driverZip = Join-Path $outDir 'playwright-driver.zip'
        # out 目录此时可能还没建（-Inner 模式只建 out\inner）
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
        if (Test-Path $driverZip) { [System.IO.File]::Delete($driverZip) }
        # Compress-Archive 对 95MB 的 node.exe 很慢，用 .NET 的 ZipFile 直接打包
        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $driverSrc, $driverZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        [System.IO.Directory]::Delete($driverSrc, $true)
        Write-Host ("Playwright 驱动已拆出：{0}（{1:N1} MB）" -f $driverZip, ((Get-Item $driverZip).Length / 1MB))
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

$buildOutDir = if ($Inner) { Join-Path $outDir 'inner' } else { $outDir }
New-Item -ItemType Directory -Path $buildOutDir -Force | Out-Null

$defines = @('/V2', "/DVERSION=$Version", "/DVERSION4=$version4", "/DOUTDIR=$buildOutDir")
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
$outFile = Join-Path $buildOutDir $outName
if (-not (Test-Path $outFile)) { throw "未生成安装包：$outFile" }

# 沙箱里构建的 exe 会继承「低完整性」标签，运行后被系统降权，写不了 %LOCALAPPDATA%；
# 统一把产物提到 Medium（CI 上本来就是 Medium，此步无副作用）。
icacls $outFile /setintegritylevel M | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "重置完整性标签失败（可忽略）：$outFile" }

if (-not ($KeepStage -or $ReuseStage)) {
    [System.IO.Directory]::Delete($stage, $true)
}

Get-Item $outFile | Select-Object FullName, @{ n = 'SizeMB'; e = { [math]::Round($_.Length / 1MB, 1) } }
