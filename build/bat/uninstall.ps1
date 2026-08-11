$InstallPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$InstallPath = (Get-Item $InstallPath).FullName
$BinDir = Join-Path $InstallPath "bin"
$RegPath = "HKCU:\Environment"
$CurrentPath = (Get-ItemProperty -Path $RegPath -Name PATH -ErrorAction SilentlyContinue).PATH

Write-Host "ClawCode Uninstall" -ForegroundColor Yellow
Write-Host "Install path: $InstallPath" -ForegroundColor Gray

if ($CurrentPath -like "*$BinDir*") {
    $parts = $CurrentPath -split ';' | Where-Object { $_ -ne $BinDir -and $_ -ne "" }
    $NewPath = $parts -join ';'
    Set-ItemProperty -Path $RegPath -Name PATH -Value $NewPath -Force
    Write-Host "Removed from PATH: $BinDir" -ForegroundColor Green
} else {
    Write-Host "Not found in PATH: $BinDir" -ForegroundColor Yellow
}

if (Test-Path $BinDir) {
    Remove-Item $BinDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Removed bin folder" -ForegroundColor Green
}

Write-Host "Uninstall complete. Restart CMD." -ForegroundColor Green
