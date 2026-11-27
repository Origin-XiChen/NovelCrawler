param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)

$ErrorActionPreference = 'Stop'
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not (Test-Path (Join-Path $repo 'static\app\index.html'))) {
    throw 'static/app 不存在，请先在仓库根目录运行 npm run build:web'
}
& $dotnet run --project (Join-Path $PSScriptRoot 'NovelCrawler.Host\NovelCrawler.Host.csproj') -c Debug -- @Rest
exit $LASTEXITCODE
