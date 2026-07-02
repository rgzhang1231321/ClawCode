# ClawCode 一键安装脚本 (Windows PowerShell)
# 执行: powershell -ExecutionPolicy Bypass -File deploy-install.ps1

param(
    [string]$InstallPath = "$env:LOCALAPPDATA\ClawCode"
)

$ErrorActionPreference = "Stop"

Write-Host "======================================" -ForegroundColor Green
Write-Host "ClawCode 一键安装程序" -ForegroundColor Green
Write-Host "======================================" -ForegroundColor Green
Write-Host ""

# 步骤1：编译和发布
Write-Host "[1/4] 编译和发布程序..." -ForegroundColor Cyan
$projectPath = ".\src\ClawCode.TUI\ClawCode.TUI.csproj"

if (-not (Test-Path $projectPath)) {
    Write-Host "[错误] 找不到项目文件: $projectPath" -ForegroundColor Red
    exit 1
}

$publishDir = Join-Path $PSScriptRoot "build\release"
Remove-Item $publishDir -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish $projectPath `
    -c Release `
    -o $publishDir `
    --self-contained `
    -r win-x64 `
    -p:PublishReadyToRun=true

if ($LASTEXITCODE -ne 0) {
    Write-Host "[错误] 编译失败" -ForegroundColor Red
    exit 1
}

Write-Host "[✓] 编译完成" -ForegroundColor Green
Write-Host ""

# 步骤2：创建安装目录
Write-Host "[2/4] 创建安装目录: $InstallPath" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallPath -Force | Out-Null
Write-Host "[✓] 安装目录已创建" -ForegroundColor Green
Write-Host ""

# 步骤3：复制文件
Write-Host "[3/4] 复制文件到安装目录..." -ForegroundColor Cyan
Copy-Item -Path "$publishDir\*" -Destination $InstallPath -Recurse -Force
Write-Host "[✓] 文件已复制" -ForegroundColor Green
Write-Host ""

# 步骤4：注册全局命令
Write-Host "[4/4] 注册全局命令..." -ForegroundColor Cyan

# 方案 A: 创建包装脚本到 PATH 目录
$binDir = "$env:LOCALAPPDATA\ClawCode\bin"
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

# 创建 .bat 包装脚本
$batContent = @"
@echo off
REM ClawCode 全局命令包装脚本
"$InstallPath\clawcode.exe" %*
"@

Set-Content -Path "$binDir\clawcode.bat" -Value $batContent -Encoding ASCII

# 创建 .ps1 包装脚本
$ps1Content = @"
# ClawCode 全局命令包装脚本
& "$InstallPath\clawcode.exe" @args
"@

Set-Content -Path "$binDir\clawcode.ps1" -Value $ps1Content -Encoding UTF8

# 添加到 PATH (仅当前用户)
$currentPath = [Environment]::GetEnvironmentVariable("PATH", "User")
if ($currentPath -notlike "*$binDir*") {
    [Environment]::SetEnvironmentVariable(
        "PATH",
        "$currentPath;$binDir",
        "User"
    )
    Write-Host "[✓] 已将 $binDir 添加到 PATH" -ForegroundColor Green
} else {
    Write-Host "[✓] PATH 已包含 $binDir" -ForegroundColor Green
}

Write-Host ""
Write-Host "======================================" -ForegroundColor Green
Write-Host "安装完成！" -ForegroundColor Green
Write-Host "======================================" -ForegroundColor Green
Write-Host ""
Write-Host "安装位置: $InstallPath" -ForegroundColor Yellow
Write-Host "命令位置: $binDir" -ForegroundColor Yellow
Write-Host ""
Write-Host "用法:"
Write-Host "  1. 重启 PowerShell 或 CMD"
Write-Host "  2. 在任意目录运行: clawcode" -ForegroundColor Cyan
Write-Host ""
Write-Host "卸载方法:"
Write-Host "  1. 从 PATH 中移除: $binDir"
Write-Host "  2. 删除目录: $InstallPath" -ForegroundColor Yellow
Write-Host ""
Write-Host "按任意键继续..."
$null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
