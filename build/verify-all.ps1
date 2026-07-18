<#
.SYNOPSIS
    Phase 8:ClawCode 全链路验证脚本 -- PowerShell 版本。

.DESCRIPTION
    一次性跑完"开发者提交前应跑的所有步骤":
      1) dotnet restore + build
      2) dotnet test
      3) vscode-extension: npm ci + npm run compile + npm test
      4) dotnet publish 单文件(默认 win-x64)
      5) vsce package(生成 .vsix)
      6) (可选) E2E: dotnet test --filter IpcLoopEndToEndTests(仅在 CLAWCODE_E2E_PATH 已设时跑)

    每一步 *必须* 显式成功,任一失败立即 abort(exit code 非 0)。
    所有产物路径会打印,但 *不会* 提交到 git(--out 选项默认落到 build/dist/)。

    用法:
        .\build\verify-all.ps1                          # 默认(win-x64 publish)
        .\build\verify-all.ps1 -SkipPublish             # 跳过 publish + vsce(只跑 build/test)
        .\build\verify-all.ps1 -SkipExtension           # 跳过 vscode-extension 流程
        .\build\verify-all.ps1 -SkipDotNet              # 只跑 vscode-extension 流程
        .\build\verify-all.ps1 -RunE2E                 # 跑完 publish 后跑 E2E(需 CLAWCODE_E2E_PATH + LLM_API_KEY)

    反模式(已避免):
    - 静默失败:每条命令后用 if ($LASTEXITCODE -ne 0) { throw } 显式检查
    - 不清旧产物:publish / vsce 之前清 build/dist/<rid>、build/dist/*.vsix,避免脏文件
    - 跨平台脚本漂移:本脚本跟 verify-all.sh 同步更新,逻辑一一对应

.PARAMETER SkipPublish
    跳过 dotnet publish(单文件)+ vsce package。

.PARAMETER SkipExtension
    跳过 vscode-extension(npm ci + compile + test + vsce)。

.PARAMETER SkipDotNet
    跳过所有 .NET 步骤(restore/build/test/publish)。主要用于只测扩展时。

.PARAMETER RunE2E
    跑完 publish 后跑 E2E 测试。需要环境变量 CLAWCODE_E2E_PATH + LLM_API_KEY。
#>

[CmdletBinding()]
param(
    [switch] $SkipPublish,
    [switch] $SkipExtension,
    [switch] $SkipDotNet,
    [switch] $RunE2E
)

$ErrorActionPreference = 'Stop'

# 1. 路径解析
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectRoot = Split-Path -Parent $scriptRoot
Set-Location $projectRoot

$dotnetProj = Join-Path $projectRoot 'src/ClawCode.TUI/ClawCode.TUI.csproj'
$extDir     = Join-Path $projectRoot 'vscode-extension'
$distRoot   = Join-Path $projectRoot 'build/dist'

Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' ClawCode 全链路验证 (Phase 8)' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
Write-Host "项目根: $projectRoot"
Write-Host "SkipPublish:   $($SkipPublish.IsPresent)"
Write-Host "SkipExtension: $($SkipExtension.IsPresent)"
Write-Host "SkipDotNet:    $($SkipDotNet.IsPresent)"
Write-Host "RunE2E:        $($RunE2E.IsPresent)"
Write-Host ''

# 2. 前置检查:dotnet + node
if (-not $SkipDotNet -or -not $SkipPublish) {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnetCmd) {
        throw '.NET SDK 未找到,请安装 .NET 10 SDK'
    }
    Write-Host '[check] dotnet 版本:' -ForegroundColor Green
    & dotnet --version
}
if (-not $SkipExtension) {
    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    if (-not $nodeCmd) {
        throw 'Node.js 未找到,请安装 Node 18+'
    }
    Write-Host '[check] node 版本:' -ForegroundColor Green
    & node --version
    Write-Host '[check] npm 版本:' -ForegroundColor Green
    & npm --version
}
Write-Host ''

$stepCounter = 0
function Step {
    param([string] $Name)
    $script:stepCounter += 1
    Write-Host ''
    Write-Host "[$($script:stepCounter)] $Name" -ForegroundColor Cyan
}

# ============================================================
# Step 1: dotnet restore + build
# ============================================================
if (-not $SkipDotNet) {
    Step 'dotnet restore'
    & dotnet restore "$projectRoot/ClawCode.slnx"
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败 ($LASTEXITCODE)" }

    Step 'dotnet build (Release)'
    & dotnet build "$projectRoot/ClawCode.slnx" --no-restore --configuration Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败 ($LASTEXITCODE)" }
}

# ============================================================
# Step 2: dotnet test
# ============================================================
if (-not $SkipDotNet) {
    Step 'dotnet test'
    # 默认 skip E2E(它需要 CLAWCODE_E2E_PATH 环境变量才跑)
    & dotnet test "$projectRoot/ClawCode.slnx" --no-build --configuration Release `
        --logger "console;verbosity=normal"
    if ($LASTEXITCODE -ne 0) { throw "dotnet test 失败 ($LASTEXITCODE)" }
}

# ============================================================
# Step 3: vscode-extension npm ci + compile + test
# ============================================================
if (-not $SkipExtension) {
    Step 'vscode-extension: npm ci'
    Push-Location $extDir
    try {
        & npm ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci 失败 ($LASTEXITCODE)" }

        Step 'vscode-extension: npm run compile'
        & npm run compile
        if ($LASTEXITCODE -ne 0) { throw "npm run compile 失败 ($LASTEXITCODE)" }

        Step 'vscode-extension: npm test'
        & npm test
        if ($LASTEXITCODE -ne 0) { throw "npm test 失败 ($LASTEXITCODE)" }
    } finally {
        Pop-Location
    }
}

# ============================================================
# Step 4: dotnet publish 单文件
# ============================================================
if (-not $SkipPublish) {
    Step 'dotnet publish (win-x64,单文件)'
    $outDir = Join-Path $distRoot 'win-x64'
    if (Test-Path $outDir) {
        Write-Host "[clean] $outDir" -ForegroundColor Yellow
        Remove-Item -Recurse -Force $outDir
    }

    & dotnet publish $dotnetProj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -o $outDir `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false `
        -p:SelfContained=true

    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 ($LASTEXITCODE)" }

    $exePath = Join-Path $outDir 'clawcode.exe'
    if (-not (Test-Path $exePath)) {
        throw "未找到 publish 产物: $exePath"
    }
    $sizeMb = [math]::Round((Get-Item $exePath).Length / 1MB, 2)
    Write-Host "[ok] $exePath ($sizeMb MB)" -ForegroundColor Green

    # 5. E2E 测试(可选)
    if ($RunE2E) {
        Step 'E2E 集成测试(IpcLoopEndToEndTests)'
        $exe = Resolve-Path $exePath
        $env:CLAWCODE_E2E_PATH = $exe.Path
        if (-not $env:LLM_API_KEY) {
            Write-Host '[warn] $env:LLM_API_KEY 未设,E2E 会自动 skip(预期);要真跑请设 $env:LLM_API_KEY=sk-...' -ForegroundColor Yellow
        }
        & dotnet test "$projectRoot/tests/ClawCode.Tests/ClawCode.Tests.csproj" `
            --no-build --configuration Release `
            --filter "FullyQualifiedName~IpcLoopEndToEndTests" `
            --logger "console;verbosity=detailed"
        if ($LASTEXITCODE -ne 0) { throw "E2E 测试失败 ($LASTEXITCODE)" }
    }
}

# ============================================================
# Step 6: vsce package
# ============================================================
if (-not $SkipPublish -and -not $SkipExtension) {
    Step 'vsce package (生成 .vsix)'
    Push-Location $extDir
    try {
        # 清旧 .vsix
        Get-ChildItem -Path $extDir -Filter '*.vsix' -ErrorAction SilentlyContinue |
            ForEach-Object {
                Write-Host "[clean] $($_.FullName)" -ForegroundColor Yellow
                Remove-Item $_.FullName -Force
            }

        & npx --yes @vscode/vsce package --no-git-tag-version --no-update-package-json
        if ($LASTEXITCODE -ne 0) { throw "vsce package 失败 ($LASTEXITCODE)" }

        $vsix = Get-ChildItem -Path $extDir -Filter 'clawcode-*.vsix' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($vsix) {
            $vsixSizeMb = [math]::Round($vsix.Length / 1MB, 2)
            Write-Host "[ok] $($vsix.FullName) ($vsixSizeMb MB)" -ForegroundColor Green
        } else {
            Write-Host '[warn] 未找到 clawcode-*.vsix 产物 -- 看看 npx 输出' -ForegroundColor Yellow
        }
    } finally {
        Pop-Location
    }
}

Write-Host ''
Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' 全部通过' -ForegroundColor Green
Write-Host '======================================' -ForegroundColor Cyan
Write-Host ''
Write-Host '产物路径(供参考,不提交到 git):' -ForegroundColor Yellow
if (-not $SkipPublish) {
    Write-Host "  CLI 单文件: $distRoot/win-x64/clawcode.exe"
}
if (-not $SkipPublish -and -not $SkipExtension) {
    Write-Host "  VSCode 扩展: $extDir\clawcode-*.vsix"
}
Write-Host ''
Write-Host '下一步:'
Write-Host '  - 跑 IPC E2E 手动验证: .\e2e\scripts\run-cli-ipc.ps1'
Write-Host '  - 安装扩展: code --install-extension clawcode-*.vsix'