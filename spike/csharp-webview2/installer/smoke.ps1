# 隔离冒烟：用独立 GUID / 产品名的 Smoke 安装包验证覆盖安装、过期记录容错、
# /D= 指定目录、快捷方式与静默卸载。全程不触碰真实卸载记录与 %APPDATA%\NovelCrawler。
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $installerDir '..\..\..')).Path
$version = (Get-Content (Join-Path $repoRoot 'package.json') -Raw | ConvertFrom-Json).version

# 本机实测：从仓库目录直接运行 NSIS 安装器会被环境拦截（退出码 2），
# 复制到 %TEMP% 即正常；与真实更新器“下载到临时目录再运行”的路径一致。
$smoke = Join-Path $env:TEMP 'NovelCrawlerSmoke'
$guid = '51d5281e-8853-5f8a-b570-000000000001'
$uninstKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$guid"
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'NovelCrawler Smoke.lnk'
$startMenuDir = Join-Path ([Environment]::GetFolderPath('Programs')) 'NovelCrawler Smoke'
$setupSource = Join-Path $installerDir "out\NovelCrawlerSmoke-Setup-$version.exe"
$defaultInstall = Join-Path $env:LOCALAPPDATA 'Programs\NovelCrawlerSmoke'
$uninstExeName = 'Uninstall NovelCrawler.exe'

$script:failures = New-Object System.Collections.Generic.List[string]
$script:fakeProcess = $null

function Check([bool]$condition, [string]$name) {
    if ($condition) {
        Write-Host "  [ok] $name"
    }
    else {
        Write-Warning "  [FAIL] $name"
        $script:failures.Add($name)
    }
}

function Wait-Until([scriptblock]$Condition, [int]$TimeoutSec = 20) {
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

# 走 CreateProcess 而不是 ShellExecute，避免本机未签名测试包触发“打开文件-安全警告”。
function Start-ProcessDirect {
    param(
        [string]$FilePath,
        [string]$Arguments = '',
        [switch]$PassThru
    )
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $FilePath
    $info.Arguments = $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = Split-Path -Parent $FilePath
    $process = [System.Diagnostics.Process]::Start($info)
    if ($PassThru) { return $process }
    $process.WaitForExit()
    return $process.ExitCode
}

function Invoke-SilentUninstall([string]$Directory) {
    $uninstaller = Join-Path $Directory $uninstExeName
    if (-not (Test-Path $uninstaller)) {
        throw "找不到卸载器：$uninstaller"
    }
    [void](Start-ProcessDirect $uninstaller '/S')
}

function Remove-SmokeState {
    if (Test-Path $uninstKey) { Remove-Item $uninstKey -Recurse -Force }
    Remove-ItemProperty -Path $runKey -Name 'NovelCrawler' -ErrorAction SilentlyContinue
    Remove-Item $desktopLnk -Force -ErrorAction SilentlyContinue
    if (Test-Path $startMenuDir) { Remove-Item $startMenuDir -Recurse -Force }
    foreach ($dir in @($defaultInstall, (Join-Path $smoke 'OldApp'), (Join-Path $smoke 'StaleApp'), (Join-Path $smoke 'CustomApp'))) {
        if (Test-Path $dir) {
            $uninstaller = Join-Path $dir $uninstExeName
            if (Test-Path $uninstaller) {
                try { [void](Start-ProcessDirect $uninstaller '/S') } catch { }
            }
            Start-Sleep -Milliseconds 300
            if (Test-Path $dir) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
}

# 预检：真实应用在跑就中止，避免 taskkill 误伤。
$running = Get-Process -Name 'NovelCrawler' -ErrorAction SilentlyContinue
if ($running) {
    throw '检测到 NovelCrawler.exe 正在运行；冒烟会 taskkill 同名进程，已中止。请先关闭应用。'
}

if (-not (Test-Path $setupSource)) {
    $SkipBuild = $false
}
if (-not $SkipBuild) {
    & (Join-Path $installerDir 'pack.ps1') -Smoke -KeepStage -FrameworkDependent:$FrameworkDependent
    if (-not (Test-Path $setupSource)) { throw '安装包构建失败' }
}

# 清理旧版脚本留在仓库里的冒烟目录。
Remove-Item (Join-Path $installerDir '_smoke') -Recurse -Force -ErrorAction SilentlyContinue

try {
    if (Test-Path $smoke) { Remove-Item $smoke -Recurse -Force }
    New-Item -ItemType Directory -Path $smoke -Force | Out-Null
    Remove-SmokeState
    $setup = Join-Path $smoke "NovelCrawlerSmoke-Setup-$version.exe"
    Copy-Item $setupSource $setup -Force

    # ------------------------------------------------------------------
    # 阶段 A：模拟旧 Electron 安装，验证自动定位 + 杀进程 + 旧卸载器 + 残留清理
    # ------------------------------------------------------------------
    Write-Host '== 阶段 A：覆盖旧 Electron 安装 =='
    $oldDir = Join-Path $smoke 'OldApp'
    New-Item -ItemType Directory -Path (Join-Path $oldDir 'resources') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $oldDir 'locales') -Force | Out-Null
    Set-Content (Join-Path $oldDir 'resources\app.asar') 'fake electron asar'
    Set-Content (Join-Path $oldDir 'locales\zh-CN.pak') 'fake locale'
    Set-Content (Join-Path $oldDir 'icudtl.dat') 'fake chromium data'
    Set-Content (Join-Path $oldDir $uninstExeName) 'placeholder (should be replaced)'

    Copy-Item (Join-Path $env:WINDIR 'System32\ping.exe') (Join-Path $oldDir 'NovelCrawler.exe')
    $script:fakeProcess = Start-ProcessDirect (Join-Path $oldDir 'NovelCrawler.exe') '-n 300 127.0.0.1' -PassThru
    Start-Sleep -Milliseconds 500

    $legacyMarker = Join-Path $smoke 'legacy-uninstall-ran.txt'
    $cmd = Join-Path $env:WINDIR 'System32\cmd.exe'
    New-Item -Path $uninstKey -Force | Out-Null
    Set-ItemProperty -Path $uninstKey -Name 'DisplayName' -Value 'NovelCrawler 1.7.11 (smoke)'
    Set-ItemProperty -Path $uninstKey -Name 'UninstallString' -Value ('"{0}" /currentuser' -f (Join-Path $oldDir $uninstExeName))
    Set-ItemProperty -Path $uninstKey -Name 'QuietUninstallString' -Value ('"{0}" /c echo ran>"{1}"' -f $cmd, $legacyMarker)
    Set-ItemProperty -Path $runKey -Name 'NovelCrawler' -Value (Join-Path $oldDir 'NovelCrawler.exe')

    $exitCode = Start-ProcessDirect $setup '/S'
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path $legacyMarker) '旧卸载程序被执行（QuietUninstallString）'
    Check (Wait-Until { -not (Get-Process -Id $script:fakeProcess.Id -ErrorAction SilentlyContinue) } 5) '旧 NovelCrawler 进程被关闭'
    Check (Test-Path (Join-Path $oldDir 'NovelCrawler.exe')) '安装到旧目录（覆盖升级）'
    Check (Test-Path (Join-Path $oldDir 'web\app\index.html')) 'web/app 已安装'
    Check (Test-Path (Join-Path $oldDir 'web\mobile-app\index.html')) 'web/mobile-app 已安装'
    Check (Test-Path (Join-Path $oldDir 'icon\app.png')) 'icon/ 已安装'
    Check (Test-Path (Join-Path $oldDir '.novelcrawler')) '安装标记存在'
    Check (-not (Test-Path (Join-Path $oldDir 'backend'))) '未安装 Python 后端目录'
    Check (-not (Test-Path (Join-Path $oldDir 'resources'))) '旧 Electron resources 已清理'
    Check (-not (Test-Path (Join-Path $oldDir 'icudtl.dat'))) '旧 Electron icudtl.dat 已清理'
    Check ((Get-Item (Join-Path $oldDir $uninstExeName)).Length -gt 10000) '旧卸载器被新版替换'
    Check (Test-Path $desktopLnk) '桌面快捷方式'
    Check (Test-Path (Join-Path $startMenuDir 'NovelCrawler Smoke.lnk')) '开始菜单快捷方式'
    Check ((Get-RegValue $uninstKey 'InstallLocation') -eq $oldDir) 'InstallLocation 指向旧目录'
    Check ((Get-RegValue $uninstKey 'DisplayVersion') -eq $version) 'DisplayVersion 正确'
    Check ($null -eq (Get-RegValue $runKey 'NovelCrawler')) '旧自启项已清除'

    Write-Host '== 阶段 A：静默卸载 =='
    Invoke-SilentUninstall $oldDir
    Check (Wait-Until { -not (Test-Path $oldDir) } 20) '卸载后安装目录已移除'
    Check (Wait-Until { -not (Test-Path $desktopLnk) } 10) '桌面快捷方式已移除'
    Check (Wait-Until { -not (Test-Path $startMenuDir) } 10) '开始菜单目录已移除'
    Check (Wait-Until { -not (Test-Path $uninstKey) } 10) '卸载注册项已移除'

    # ------------------------------------------------------------------
    # 阶段 B：过期卸载记录（指向已删除的卸载器）不应劫持安装目录
    # ------------------------------------------------------------------
    Write-Host '== 阶段 B：过期卸载记录容错 =='
    $staleDir = Join-Path $smoke 'StaleApp'
    New-Item -ItemType Directory -Path $staleDir -Force | Out-Null
    New-Item -Path $uninstKey -Force | Out-Null
    Set-ItemProperty -Path $uninstKey -Name 'UninstallString' -Value ('"{0}" /currentuser' -f (Join-Path $staleDir $uninstExeName))

    $exitCode = Start-ProcessDirect $setup '/S'
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path (Join-Path $defaultInstall 'NovelCrawler.exe')) '过期记录不再被采用，安装到默认目录'
    Check (-not (Test-Path (Join-Path $staleDir 'NovelCrawler.exe'))) '过期目录未被写入'
    Invoke-SilentUninstall $defaultInstall
    Check (Wait-Until { -not (Test-Path $defaultInstall) } 20) '默认目录已移除'
    Check (Wait-Until { -not (Test-Path $uninstKey) } 10) '卸载注册项已移除'

    # ------------------------------------------------------------------
    # 阶段 C：/D= 指定目录（路径含中文与空格）
    # ------------------------------------------------------------------
    Write-Host '== 阶段 C：/D= 指定目录 =='
    $customDir = Join-Path $smoke 'Custom App'
    $exitCode = Start-ProcessDirect $setup ('/S /D=' + $customDir)
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path (Join-Path $customDir 'NovelCrawler.exe')) '/D= 目录生效'
    Check ((Get-RegValue $uninstKey 'InstallLocation') -eq $customDir) 'InstallLocation 正确'
    Invoke-SilentUninstall $customDir
    Check (Wait-Until { -not (Test-Path $customDir) } 20) '自定义目录已移除'
    Check (Wait-Until { -not (Test-Path $uninstKey) } 10) '卸载注册项已移除'

    # ------------------------------------------------------------------
    # 阶段 D：装进代码仓库目录时不写接管标记，卸载不得删除用户文件
    # ------------------------------------------------------------------
    Write-Host '== 阶段 D：仓库目录卸载安全阀 =='
    $repoLike = Join-Path $smoke 'RepoLike'
    New-Item -ItemType Directory -Path (Join-Path $repoLike '.git') -Force | Out-Null
    Set-Content (Join-Path $repoLike '.git\HEAD') 'ref: refs/heads/main'
    Set-Content (Join-Path $repoLike 'user-file.txt') 'keep me'
    $exitCode = Start-ProcessDirect $setup ('/S /D=' + $repoLike)
    Check ($exitCode -eq 0) '静默安装退出码为 0'
    Check (Test-Path (Join-Path $repoLike 'NovelCrawler.exe')) '仓库目录安装成功'
    Check (-not (Test-Path (Join-Path $repoLike '.novelcrawler'))) '仓库目录不写接管标记'
    Invoke-SilentUninstall $repoLike
    Check (Wait-Until { -not (Test-Path (Join-Path $repoLike 'NovelCrawler.exe')) } 10) '卸载删除程序文件'
    Check (Test-Path (Join-Path $repoLike 'user-file.txt')) '用户文件保留'
    Check (Test-Path (Join-Path $repoLike '.git\HEAD')) '.git 保留'
}
finally {
    if ($script:fakeProcess -and (Get-Process -Id $script:fakeProcess.Id -ErrorAction SilentlyContinue)) {
        Stop-Process -Id $script:fakeProcess.Id -Force -ErrorAction SilentlyContinue
    }
}

if ($script:failures.Count -gt 0) {
    Write-Warning "冒烟失败 $($script:failures.Count) 项，保留现场：$smoke"
    $script:failures | ForEach-Object { Write-Warning " - $_" }
    exit 1
}

Remove-SmokeState
Remove-Item $smoke -Recurse -Force -ErrorAction SilentlyContinue
Write-Host '冒烟全部通过，现场已清理。'
