<#
.SYNOPSIS
    ClawCode CLI 单文件发布脚本(Phase 7)。

.DESCRIPTION
    默认发布 win-x64 -> build/bin/clawcode.exe(直接跟用户的 settings.json
    `clawcode.executablePath` 路径对齐,无需任何配置改动)。

    多平台发布场景(--RidSubdir):每个 RID 单独输出到 build/bin/<rid>/,
    避免 win-x64 / linux-x64 / osx-arm64 互相覆盖。

    输出落点:
        默认(--RidSubdir 未给):build/bin/clawcode.exe(单 RID 场景)
        --RidSubdir 给定:      build/bin/<rid>/clawcode.exe(.exe 是 win,其它平台无后缀)

    用法:
        ./build/publish.ps1                              # 默认:win-x64 -> build/bin/clawcode.exe
        ./build/publish.ps1 -Rids linux-x64              # 发布 linux-x64 -> build/bin/clawcode(无后缀)
        ./build/publish.ps1 -Rids win-x64,linux-x64,osx-arm64 -RidSubdir
                                                          # 多平台,各自输出 build/bin/<rid>/
        ./build/publish.ps1 -ReadyToRun                  # 启用 ReadyToRun(平台绑定 + 体积增大)

    反模式(已避免):
        - 失败不报错:$ErrorActionPreference='Stop' + 每条 dotnet publish 后检查 $LASTEXITCODE
        - 不清理旧输出:每次重跑前清对应 RID 的输出目录避免脏文件混入
        - 不验证产物:publish 完后检查 clawcode.exe / clawcode 是否生成

.PARAMETER Rids
    目标 RID 列表,默认 win-x64(跟用户当前平台一致,直接生成 build/bin/clawcode.exe)。

.PARAMETER RidSubdir
    开关,启用 RID 子目录模式(build/bin/<rid>/)。多平台同时发布时必须开,
    否则不同平台的 clawcode 会互相覆盖。

.PARAMETER ReadyToRun
    开关,启用 ReadyToRun(默认关 -- R2R 会绑 RID 且增大体积)。

.PARAMETER Configuration
    构建配置,默认 Release。

.EXAMPLE
    ./build/publish.ps1
    # win-x64 -> build/bin/clawcode.exe

.EXAMPLE
    ./build/publish.ps1 -Rids win-x64,linux-x64,osx-arm64 -RidSubdir
    # 三平台各自输出到 build/bin/<rid>/
#>

[CmdletBinding()]
param(
    [string[]] $Rids = @('win-x64'),
    [switch] $RidSubdir,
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
$binRoot = Join-Path $projectRoot 'build/bin'

Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' ClawCode CLI 单文件发布' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
Write-Host "项目根: $projectRoot"
Write-Host "项目:   $projectPath"
Write-Host "输出根: $binRoot"
Write-Host "RIDs:   $($Rids -join ', ')"
Write-Host "配置:   $Configuration"
Write-Host "R2R:    $([bool]$ReadyToRun)"
Write-Host "RidSubdir: $([bool]$RidSubdir)"
if (-not $RidSubdir -and $Rids.Count -gt 1) {
    Write-Host "[warn] multiple RIDs without -RidSubdir, later RID will overwrite earlier." -ForegroundColor Yellow
}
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

# 2. 清理旧 bin 输出
if (Test-Path $binRoot) {
    Write-Host "[clean] 清理旧输出: $binRoot" -ForegroundColor Yellow
    Remove-Item -Recurse -Force $binRoot
}
New-Item -ItemType Directory -Path $binRoot -Force | Out-Null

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
    # RidSubdir 模式:输出到 build/bin/<rid>/(多平台各自隔离)
    # 默认模式:输出到 build/bin/(单平台,跟用户 settings.json clawcode.executablePath 对齐)
    if ($RidSubdir) {
        $outDir = Join-Path $binRoot $rid
    } else {
        $outDir = $binRoot
    }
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
Write-Host 'next step:' -ForegroundColor Yellow
Write-Host "  - add binary to PATH or set clawcode.executablePath in VSCode settings"
$verifyPath = $results[0].Path
Write-Host "  - verify: $verifyPath --ipc stdio"
