# Windows 后台服务安装脚本
# 将 ClawCode 注册为 Windows 服务，可在后台运行

# 需要管理员权限

param(
    [string]$ServiceName = "ClawCodeService",
    [string]$DisplayName = "ClawCode Agent Service",
    [string]$Description = "ClawCode AI Agent Background Service"
)

$ErrorActionPreference = "Stop"

# 检查是否以管理员身份运行
$isAdmin = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent()
).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdmin) {
    Write-Host "[错误] 需要以管理员身份运行此脚本" -ForegroundColor Red
    exit 1
}

Write-Host "======================================" -ForegroundColor Green
Write-Host "ClawCode Windows 服务安装程序" -ForegroundColor Green
Write-Host "======================================" -ForegroundColor Green
Write-Host ""

# 检查程序是否已安装
$installPath = "$env:LOCALAPPDATA\ClawCode\clawcode.exe"
if (-not (Test-Path $installPath)) {
    Write-Host "[错误] ClawCode 未安装，请先运行 deploy-install.ps1" -ForegroundColor Red
    exit 1
}

# 检查服务是否已存在
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    Write-Host "[⚠] 服务已存在: $ServiceName" -ForegroundColor Yellow
    $response = Read-Host "是否卸载旧服务? (Y/N)"
    if ($response -eq "Y" -or $response -eq "y") {
        Write-Host "正在停止服务..."
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Write-Host "正在卸载服务..."
        & sc.exe delete $ServiceName
        Start-Sleep -Seconds 2
    } else {
        Write-Host "已取消操作"
        exit 0
    }
}

# 创建服务包装脚本
$wrapperScriptPath = "$env:LOCALAPPDATA\ClawCode\service-wrapper.ps1"
$wrapperContent = @"
# ClawCode 服务包装脚本 - 在后台运行

param(
    [string]`$Command = "run"
)

`$installPath = "$env:LOCALAPPDATA\ClawCode"
`$exePath = "`$installPath\clawcode.exe"
`$logPath = "`$installPath\service.log"
`$pidFile = "`$installPath\service.pid"

function Log {
    param([string]`$message)
    `$timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    `"[`$timestamp] `$message`" | Add-Content -Path `$logPath -Encoding UTF8
}

switch (`$Command) {
    "run" {
        Log "服务启动"
        try {
            & `$exePath
            Log "服务正常退出"
        }
        catch {
            Log "服务错误: `$_"
            throw
        }
    }
    "stop" {
        Log "收到停止信号"
        exit 0
    }
    default {
        Log "未知命令: `$Command"
        exit 1
    }
}
"@

Set-Content -Path $wrapperScriptPath -Value $wrapperContent -Encoding UTF8

Write-Host "[1/3] 创建服务包装脚本..." -ForegroundColor Cyan
Write-Host "[✓] 包装脚本已创建: $wrapperScriptPath" -ForegroundColor Green
Write-Host ""

# 安装服务
Write-Host "[2/3] 安装 Windows 服务..." -ForegroundColor Cyan

$servicePath = "C:\Program Files\ClawCode\service-runner.exe"
New-Item -ItemType Directory -Path "C:\Program Files\ClawCode" -Force | Out-Null

$runnerContent = @"
@echo off
REM ClawCode 服务运行器
powershell -NoProfile -ExecutionPolicy Bypass -File "$wrapperScriptPath" run
"@

Set-Content -Path "C:\Program Files\ClawCode\service-runner.bat" -Value $runnerContent -Encoding ASCII

# 使用 nssm (Non-Sucking Service Manager) 或 sc.exe 安装
try {
    $scPath = (Get-Command sc.exe).Source

    # 使用 sc.exe 创建服务
    & sc.exe create $ServiceName `
        binPath= "C:\Program Files\ClawCode\service-runner.bat" `
        DisplayName= $DisplayName `
        description= $Description `
        start= auto

    if ($LASTEXITCODE -eq 0) {
        Write-Host "[✓] 服务已创建: $ServiceName" -ForegroundColor Green
    } else {
        throw "sc.exe 返回错误代码: $LASTEXITCODE"
    }
}
catch {
    Write-Host "[错误] 服务创建失败: $_" -ForegroundColor Red
    exit 1
}

Write-Host ""

# 设置服务属性
Write-Host "[3/3] 配置服务属性..." -ForegroundColor Cyan

try {
    # 设置为自动启动
    & sc.exe config $ServiceName start= auto

    # 设置恢复策略（10秒后重启）
    & sc.exe failure $ServiceName reset= 86400 actions= restart/10000

    Write-Host "[✓] 服务属性已配置" -ForegroundColor Green
}
catch {
    Write-Host "[警告] 配置属性失败（可手动设置）: $_" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "======================================" -ForegroundColor Green
Write-Host "服务安装完成！" -ForegroundColor Green
Write-Host "======================================" -ForegroundColor Green
Write-Host ""
Write-Host "服务名称: $ServiceName" -ForegroundColor Yellow
Write-Host "显示名称: $DisplayName" -ForegroundColor Yellow
Write-Host ""
Write-Host "常用命令:"
Write-Host "  启动服务: net start $ServiceName" -ForegroundColor Cyan
Write-Host "  停止服务: net stop $ServiceName" -ForegroundColor Cyan
Write-Host "  查看状态: sc.exe query $ServiceName" -ForegroundColor Cyan
Write-Host "  查看日志: Get-Content '$env:LOCALAPPDATA\ClawCode\service.log'" -ForegroundColor Cyan
Write-Host ""
Write-Host "卸载服务: sc.exe delete $ServiceName" -ForegroundColor Yellow
Write-Host ""
