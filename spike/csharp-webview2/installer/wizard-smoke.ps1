# 隔离冒烟：验证自绘向导的静默直通（/S）、/D= 带空格解析、环境变量跳过快捷方式、
# 内嵌 NSIS 退出码与临时目录清理。使用独立 Smoke GUID，不触碰真实安装。
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $installerDir '..\..\..')).Path
$version = (Get-Content (Join-Path $repoRoot 'package.json') -Raw | ConvertFrom-Json).version
$numericVersion = ($version -replace '-.*$', '')

$guid = '51d5281e-8853-5f8a-b570-000000000001'
$uninstKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$guid"
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'NovelCrawler Smoke.lnk'
$startMenuDir = Join-Path ([Environment]::GetFolderPath('Programs')) 'NovelCrawler Smoke'
$uninstExeName = 'Uninstall NovelCrawler.exe'
$smokeRoot = Join-Path $env:TEMP 'NovelCrawlerWizardSmoke'
$setupSource = Join-Path $installerDir "out\NovelCrawlerSmoke-Setup-$version.exe"

$script:failures = New-Object System.Collections.Generic.List[string]

function Check([bool]$condition, [string]$name) {
    if ($condition) {
        Write-Host "  [ok] $name"
    }
    else {
        Write-Warning "  [FAIL] $name"
        $script:failures.Add($name)
    }
}

function Wait-Until([scriptblock]$Condition, [int]$TimeoutSec = 25) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds 300
    }
    return [bool](& $Condition)
}

function Get-RegValue([string]$Key, [string]$Name) {
    if (-not (Test-Path $Key)) { return $null }
    return (Get-ItemProperty -Path $Key -Name $Name -ErrorAction SilentlyContinue).$Name
}

function Start-ProcessDirect {
    param(
        [string]$FilePath,
        [string]$Arguments = ''
    )
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $FilePath
    $info.Arguments = $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = Split-Path -Parent $FilePath
    $process = [System.Diagnostics.Process]::Start($info)
    $process.WaitForExit()
    return $process.ExitCode
}

function Invoke-SilentUninstall([string]$Directory) {
    $uninstaller = Join-Path $Directory $uninstExeName
    if (Test-Path $uninstaller) {
        [void](Start-ProcessDirect $uninstaller '/S')
    }
}

function Remove-SmokeState {
    if (Test-Path $uninstKey) {
        $location = Get-RegValue $uninstKey 'InstallLocation'
        if ($location) { Invoke-SilentUninstall $location }
        Start-Sleep -Milliseconds 300
        Remove-Item $uninstKey -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $desktopLnk -Force -ErrorAction SilentlyContinue
    if (Test-Path $startMenuDir) { Remove-Item $startMenuDir -Recurse -Force -ErrorAction SilentlyContinue }
}

function Get-TempWorkspaces {
    return @(Get-ChildItem $env:TEMP -Directory -Filter 'NovelCrawlerSetup-*' -ErrorAction SilentlyContinue |
        ForEach-Object { $_.FullName })
}

# 预检：真实应用在跑就中止，安装器会 taskkill 同名进程。
$running = Get-Process -Name 'NovelCrawler' -ErrorAction SilentlyContinue
if ($running) {
    throw '检测到 NovelCrawler.exe 正在运行；冒烟会 taskkill 同名进程，已中止。请先关闭应用。'
}

if (-not (Test-Path $setupSource)) { $SkipBuild = $false }
if (-not $SkipBuild) {
    & (Join-Path $installerDir 'build-installer.ps1') -Smoke -FrameworkDependent:$FrameworkDependent
    if (-not (Test-Path $setupSource)) { throw '向导构建失败' }
}

$tempBefore = Get-TempWorkspaces

try {
    if (Test-Path $smokeRoot) { Remove-Item $smokeRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $smokeRoot -Force | Out-Null
    Remove-SmokeState

    $setup = Join-Path $smokeRoot "NovelCrawlerSmoke-Setup-$version.exe"
    Copy-Item $setupSource $setup -Force
    # %TEMP% 若带低完整性标签，复制出的 exe 会被降权，安装器写不了 HKCU/LOCALAPPDATA。
    icacls $setup /setintegritylevel M | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "重置完整性标签失败（可忽略）：$setup" }

    $fileVersion = (Get-Item $setup).VersionInfo.FileVersion
    Check ($fileVersion -and $fileVersion.StartsWith($numericVersion)) '向导文件版本与 tag 一致'

    # ------------------------------------------------------------------
    # 阶段 A：/S + /D=（路径含中文与空格），默认创建快捷方式
    # ------------------------------------------------------------------
    Write-Host '== 阶段 A：向导静默直通 + /D= 解析 =='
    $targetA = Join-Path $smokeRoot '向导 安装'
    $exitCode = Start-ProcessDirect $setup ('/S /D="' + $targetA + '"')
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path (Join-Path $targetA 'NovelCrawler.exe')) '安装到 /D= 指定目录'
    Check (Test-Path (Join-Path $targetA 'web\app\index.html')) 'web/app 已安装'
    Check (Test-Path (Join-Path $targetA '.novelcrawler')) '安装标记存在'
    Check ((Get-RegValue $uninstKey 'InstallLocation') -eq $targetA) 'InstallLocation 正确'
    Check ((Get-RegValue $uninstKey 'DisplayVersion') -eq $version) 'DisplayVersion 正确'
    Check (Test-Path $desktopLnk) '默认创建桌面快捷方式'
    Check (Test-Path (Join-Path $startMenuDir 'NovelCrawler Smoke.lnk')) '默认创建开始菜单快捷方式'

    Invoke-SilentUninstall $targetA
    Check (Wait-Until { -not (Test-Path $targetA) } 25) '卸载后安装目录已移除'
    Check (Wait-Until { -not (Test-Path $desktopLnk) } 15) '桌面快捷方式已移除'
    Check (Wait-Until { -not (Test-Path $uninstKey) } 15) '卸载注册项已移除'

    # ------------------------------------------------------------------
    # 阶段 B：环境变量传目录 + 跳过两种快捷方式
    # ------------------------------------------------------------------
    Write-Host '== 阶段 B：环境变量目录 + 跳过快捷方式 =='
    $targetB = Join-Path $smokeRoot '静默 无快捷方式'
    $env:NOVELCRAWLER_INSTALL_DIR = $targetB
    $env:NOVELCRAWLER_SKIP_DESKTOP = '1'
    $env:NOVELCRAWLER_SKIP_STARTMENU = '1'
    try {
        $exitCode = Start-ProcessDirect $setup '/S'
    }
    finally {
        Remove-Item Env:NOVELCRAWLER_INSTALL_DIR -ErrorAction SilentlyContinue
        Remove-Item Env:NOVELCRAWLER_SKIP_DESKTOP -ErrorAction SilentlyContinue
        Remove-Item Env:NOVELCRAWLER_SKIP_STARTMENU -ErrorAction SilentlyContinue
    }
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path (Join-Path $targetB 'NovelCrawler.exe')) '环境变量目录生效'
    Check ((Get-RegValue $uninstKey 'InstallLocation') -eq $targetB) 'InstallLocation 指向环境变量目录'
    Check (-not (Test-Path $desktopLnk)) '按选项跳过桌面快捷方式'
    Check (-not (Test-Path $startMenuDir)) '按选项跳过开始菜单快捷方式'

    Invoke-SilentUninstall $targetB
    Check (Wait-Until { -not (Test-Path $targetB) } 25) '卸载后安装目录已移除'
    Check (Wait-Until { -not (Test-Path $uninstKey) } 15) '卸载注册项已移除'

    # ------------------------------------------------------------------
    # 阶段 C：拒绝系统目录（/D= 与环境变量两条静默入口）
    # ------------------------------------------------------------------
    Write-Host '== 阶段 C：拒绝不安全的静默目录 =='
    $protected = Join-Path $env:SystemRoot 'Temp\NovelCrawlerWizardReject'
    if (Test-Path $protected) { Remove-Item $protected -Recurse -Force }
    $exitCode = Start-ProcessDirect $setup ('/S /D="' + $protected + '"')
    Check ($exitCode -ne 0) '/D= 指向系统目录时安装失败'
    Check (-not (Test-Path $protected)) '/D= 指向系统目录时未写入文件'

    $env:NOVELCRAWLER_INSTALL_DIR = $protected
    try {
        $exitCode = Start-ProcessDirect $setup '/S'
    }
    finally {
        Remove-Item Env:NOVELCRAWLER_INSTALL_DIR -ErrorAction SilentlyContinue
    }
    Check ($exitCode -ne 0) '环境变量指向系统目录时安装失败'
    Check (-not (Test-Path $protected)) '环境变量指向系统目录时未写入文件'

    $tempAfter = Get-TempWorkspaces
    $leftovers = @($tempAfter | Where-Object { $tempBefore -notcontains $_ })
    Check ($leftovers.Count -eq 0) '临时释放目录已清理'
    if ($leftovers.Count -gt 0) {
        $leftovers | ForEach-Object { Write-Warning " 遗留：$_" }
    }
}
finally {
    Remove-Item Env:NOVELCRAWLER_INSTALL_DIR -ErrorAction SilentlyContinue
    Remove-Item Env:NOVELCRAWLER_SKIP_DESKTOP -ErrorAction SilentlyContinue
    Remove-Item Env:NOVELCRAWLER_SKIP_STARTMENU -ErrorAction SilentlyContinue
    Remove-SmokeState
}

if ($script:failures.Count -gt 0) {
    Write-Warning "向导冒烟失败 $($script:failures.Count) 项，保留现场：$smokeRoot"
    $script:failures | ForEach-Object { Write-Warning " - $_" }
    exit 1
}

Remove-SmokeState
Remove-Item $smokeRoot -Recurse -Force -ErrorAction SilentlyContinue
Write-Host '向导冒烟全部通过，现场已清理。'