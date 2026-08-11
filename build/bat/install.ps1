$ErrorActionPreference = "Stop"

$InstallPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$InstallPath = (Get-Item $InstallPath).FullName
$ExePath = Join-Path $InstallPath "clawcode.exe"
$BinDir = Join-Path $InstallPath "bin"
$CommandFile = Join-Path $BinDir "clawcode.bat"

Write-Host "ClawCode Install" -ForegroundColor Cyan
Write-Host "Install path: $InstallPath" -ForegroundColor Gray

if (-not (Test-Path $ExePath)) {
    Write-Host "ERROR: clawcode.exe not found: $ExePath" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path $BinDir)) {
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
}

# Write wrapper script (ASCII for cmd compatibility)
@"
@echo off
"$ExePath" %*
"@ | Out-File -FilePath $CommandFile -Encoding ASCII -Force

# Register in user PATH
$RegPath = "HKCU:\Environment"
$CurrentPath = (Get-ItemProperty -Path $RegPath -Name PATH -ErrorAction SilentlyContinue).PATH

if ($CurrentPath -notlike "*$BinDir*") {
    $NewPath = if ([string]::IsNullOrWhiteSpace($CurrentPath)) { $BinDir } else { "$CurrentPath;$BinDir" }
    Set-ItemProperty -Path $RegPath -Name PATH -Value $NewPath -Force
    Write-Host "Added to PATH: $BinDir" -ForegroundColor Green
} else {
    Write-Host "Already in PATH: $BinDir" -ForegroundColor Yellow
}

# Broadcast WM_SETTINGCHANGE so all running processes pick up the new PATH
$Sig = @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
public static extern IntPtr SendMessageTimeout(
    IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam,
    uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
'@
try {
    Add-Type -MemberDefinition $Sig -Name 'Win32' -Namespace 'Native' -ErrorAction Stop
    $HWND_BROADCAST = [IntPtr] 0xffff
    $WM_SETTINGCHANGE = 0x001A
    $result = [UIntPtr]::Zero
    [Native.Win32]::SendMessageTimeout($HWND_BROADCAST, $WM_SETTINGCHANGE, [UIntPtr]::Zero, "Environment", 2, 1000, [ref]$result) | Out-Null
} catch {
    Write-Host "Note: Could not broadcast environment change: $_" -ForegroundColor Yellow
}

# Update the current process PATH so the very same shell can use 'clawcode' right away
if ($env:Path -notlike "*$BinDir*") {
    $env:Path = if ([string]::IsNullOrWhiteSpace($env:Path)) { $BinDir } else { "$env:Path;$BinDir" }
}

Write-Host ""
Write-Host "Install complete." -ForegroundColor Green
Write-Host "Restart CMD, then run: clawcode" -ForegroundColor Cyan
Write-Host "Or run 'clawcode' in this same PowerShell window." -ForegroundColor Cyan
Write-Host ""
