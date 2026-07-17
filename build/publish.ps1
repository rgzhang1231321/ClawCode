<#
.SYNOPSIS
    ClawCode CLI 三平台单文件发布脚本(Phase 7)。

.DESCRIPTION
    为 win-x64 / linux-x64 / osx-x64 / osx-arm64 四个 RID 分别跑 dotnet publish,
    生成单文件自包含二进制(PublishSingleFile=true + IncludeNativeLibrariesForSelfExtract=true)。

    输出落点:
        build/publish/win-x64/clawcode.exe
        build/publish/linux-x64/clawcode
        build/publish/osx-x64/clawcode
        build/publish/osx-arm64/clawcode

    用法:
        ./build/publish.ps1                # 发布全平台(默认)
        ./build/publish.ps1 -Rids win-x64  # 只发 win-x64
        ./build/publish.ps1 -Rids win-x64,linux-x64
        ./build/publish.ps1 -ReadyToRun    # 启用 ReadyToRun(平台绑定 + 体积增大)

    反模式(已避免):
        - 失败不报错:$ErrorActionPreference='Stop' + 每条 dotnet publish 后检查 $LASTEXITCODE
        - 不清理旧输出:每次重跑前清 build/publish/<rid> 避免脏文件混入
        - 不验证产物:publish 完后检查 clawcode.exe / clawcode 是否生成

.PARAMETER Rids
    目标 RID 列表,默认 win-x64,linux-x64,osx-x64,osx-arm64。

.PARAMETER ReadyToRun
    开关,启用 ReadyToRun(默认关 -- R2R 会绑 RID 且增大体积)。

.PARAMETER Configuration
    构建配置,默认 Release。

.EXAMPLE
    ./build/publish.ps1 -Rids win-x64 -ReadyToRun
#>

[CmdletBinding()]
param(
    [string[]] $Rids = @('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64'),
    [switch] $ReadyToRun,
    [string] $Configuration = 'Release'
)

# 严格模式:任何错误都抛出,不允许"失败不报错"。
$ErrorActionPreference = 'Stop'

# 切到项目根目录(脚本可能在 build/ 下,也可能被从根目录调用)
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectRoot = Split-Path -Parent $scriptRoot
Set-Location $projectRoot

$projectPath = Join-Path $projectRoot 'src/ClawCode.TUI/ClawCode.TUI.csproj'
$publishRoot = Join-Path $projectRoot 'build/publish'

Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' ClawCode CLI 三平台单文件发布' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
Write-Host "项目根: $projectRoot"
Write-Host "项目:   $projectPath"
Write-Host "输出根: $publishRoot"
Write-Host "RIDs:   $($Rids -join ', ')"
Write-Host "配置:   $Configuration"
Write-Host "R2R:    $([bool]$ReadyToRun)"
Write-Host ''

# 0. 前置检查:dotnet 是否在 PATH
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnetCmd) {
    throw '.NET SDK 未找到,请先安装 .NET 10 SDK:https://dotnet.microsoft.com/download'
}
Write-Host "[check] dotnet 版本:" -ForegroundColor Green
& dotnet --version
Write-Host ''

# 1. 验证项目文件存在
if (-not (Test-Path $projectPath)) {
    throw "项目文件不存在: $projectPath"
}

# 2. 清理旧 publish 输出
if (Test-Path $publishRoot) {
    Write-Host "[clean] 清理旧输出: $publishRoot" -ForegroundColor Yellow
    Remove-Item -Recurse -Force $publishRoot
}
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

# 3. 每个 RID 跑一次 publish
$publishProperties = @(
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:PublishTrimmed=false',
    '-p:SelfContained=true'
)
if ($ReadyToRun) {
    $publishProperties += '-p:PublishReadyToRun=true'
}

$results = @()

foreach ($rid in $Rids) {
    $outDir = Join-Path $publishRoot $rid
    Write-Host ''
    Write-Host "[publish] $rid -> $outDir" -ForegroundColor Cyan

    # 调 dotnet publish -- 注意 args 数组顺序
    & dotnet publish $projectPath `
        -c $Configuration `
        -r $rid `
        --self-contained true `
        -o $outDir `
        @publishProperties

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败 (rid=$rid, exit=$LASTEXITCODE)"
    }

    # 4. 验证产物
    $exeName = if ($rid.StartsWith('win-')) { 'clawcode.exe' } else { 'clawcode' }
    $exePath = Join-Path $outDir $exeName
    if (-not (Test-Path $exePath)) {
        throw "未找到预期产物: $exePath"
    }
    $exeSize = (Get-Item $exePath).Length
    $exeSizeMb = [math]::Round($exeSize / 1MB, 2)
    Write-Host "[ok] 生成 $exePath ($exeSizeMb MB)" -ForegroundColor Green

    $results += [pscustomobject]@{
        Rid      = $rid
        Path     = $exePath
        SizeMb   = $exeSizeMb
        Success  = $true
    }
}

Write-Host ''
Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' 发布完成' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
$results | Format-Table -AutoSize

Write-Host ''
Write-Host '下一步:' -ForegroundColor Yellow
Write-Host "  - 把对应 RID 的二进制加入 PATH 或在 VSCode 配置 clawcode.executablePath 指向它"
Write-Host "  - 验证: $(& dotnet --version | Out-Null; $results[0].Path) --ipc stdio"
