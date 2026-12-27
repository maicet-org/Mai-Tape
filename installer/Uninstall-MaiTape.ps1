param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\Mai-Tape")
)

$ErrorActionPreference = "SilentlyContinue"

Write-Host "Desinstalando Mai-Tape..." -ForegroundColor Cyan

# Detener instancia activa
Get-Process -Name "Mai-Tape" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

# Eliminar entrada de inicio con Windows
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
if (Test-Path -LiteralPath $runKey) {
    Remove-ItemProperty -Path $runKey -Name "Mai-Tape" -ErrorAction SilentlyContinue
}

# Eliminar accesos directos
$startMenuDir = Join-Path ([Environment]::GetFolderPath("Programs")) "Mai-Tape"
if (Test-Path -LiteralPath $startMenuDir) {
    Remove-Item -LiteralPath $startMenuDir -Recurse -Force -ErrorAction SilentlyContinue
}

$desktopLink = Join-Path ([Environment]::GetFolderPath("Desktop")) "Mai-Tape.lnk"
if (Test-Path -LiteralPath $desktopLink) {
    Remove-Item -LiteralPath $desktopLink -Force -ErrorAction SilentlyContinue
}

# Eliminar entrada de Aplicaciones instaladas
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Mai-Tape"
if (Test-Path -LiteralPath $uninstallKey) {
    Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction SilentlyContinue
}

# Eliminar archivos de la aplicación (conservando clips y configuración del usuario)
if (Test-Path -LiteralPath $InstallDir) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "[OK] Mai-Tape se desinstaló correctamente. Tus clips y tu configuración se conservaron." -ForegroundColor Green
exit 0
