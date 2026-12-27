param(
    [switch]$Silent,
    [switch]$InstallFfmpeg,
    [switch]$SkipFfmpeg,
    [switch]$CreateDesktopShortcut,
    [switch]$StartWithWindows,
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\Mai-Tape")
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$appSourceDir = Join-Path $scriptDir "app"
if (-not (Test-Path -LiteralPath (Join-Path $appSourceDir "Mai-Tape.exe"))) {
    $appSourceDir = $scriptDir
}

$exeSource = Join-Path $appSourceDir "Mai-Tape.exe"
if (-not (Test-Path -LiteralPath $exeSource)) {
    Write-Host "[ERROR] No se encontró Mai-Tape.exe en '$appSourceDir'." -ForegroundColor Red
    exit 1
}

function Test-FfmpegInstalled {
    $targets = @("Process", "User", "Machine")
    foreach ($t in $targets) {
        $p = [Environment]::GetEnvironmentVariable("PATH", $t)
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        foreach ($entry in ($p -split ";")) {
            $clean = $entry.Trim().Trim('"')
            if ([string]::IsNullOrWhiteSpace($clean)) { continue }
            if (Test-Path -LiteralPath (Join-Path $clean "ffmpeg.exe")) {
                return $true
            }
        }
    }

    $common = @(
        (Join-Path $env:LOCALAPPDATA "Programs\FFmpeg\bin\ffmpeg.exe"),
        (Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Links\ffmpeg.exe"),
        (Join-Path $env:USERPROFILE "scoop\shims\ffmpeg.exe"),
        "C:\ProgramData\chocolatey\bin\ffmpeg.exe",
        "C:\ffmpeg\bin\ffmpeg.exe",
        "C:\Program Files\ffmpeg\bin\ffmpeg.exe"
    )
    foreach ($c in $common) {
        if (Test-Path -LiteralPath $c) { return $true }
    }
    return $false
}

function Read-YesNo([string]$prompt, [bool]$defaultYes) {
    $suffix = if ($defaultYes) { " [S/n]: " } else { " [s/N]: " }
    $ans = Read-Host ($prompt + $suffix)
    if ([string]::IsNullOrWhiteSpace($ans)) {
        return $defaultYes
    }
    return $ans.Trim().ToLowerInvariant().StartsWith("s") -or $ans.Trim().ToLowerInvariant().StartsWith("y")
}

Write-Host "========================================" -ForegroundColor DarkCyan
Write-Host "       Instalador de Mai-Tape v1.0.0    " -ForegroundColor White
Write-Host "========================================" -ForegroundColor DarkCyan
Write-Host ""

# Cerrar instancia en ejecución si existe
$running = Get-Process -Name "Mai-Tape" -ErrorAction SilentlyContinue
if ($null -ne $running) {
    Write-Host "Cerrando Mai-Tape en ejecución..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

Write-Host "Instalando en: $InstallDir" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

# Copiar binarios de la aplicación
Get-ChildItem -LiteralPath $appSourceDir -Force | Where-Object {
    $_.Name -notin @("Instalar-MaiTape.cmd", "Install-MaiTape.ps1")
} | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $InstallDir -Recurse -Force
}

# Copiar scripts de mantenimiento (desinstalador e instalador de FFmpeg)
$uninstallSrc = Join-Path $scriptDir "Uninstall-MaiTape.ps1"
if (Test-Path -LiteralPath $uninstallSrc) {
    Copy-Item -LiteralPath $uninstallSrc -Destination (Join-Path $InstallDir "Uninstall-MaiTape.ps1") -Force
}
$ffmpegScriptSrc = Join-Path $scriptDir "install-ffmpeg.ps1"
if (Test-Path -LiteralPath $ffmpegScriptSrc) {
    Copy-Item -LiteralPath $ffmpegScriptSrc -Destination (Join-Path $InstallDir "install-ffmpeg.ps1") -Force
}

$installedExe = Join-Path $InstallDir "Mai-Tape.exe"

# Crear acceso directo en el Menú Inicio
$wsh = New-Object -ComObject WScript.Shell
$startMenuDir = Join-Path ([Environment]::GetFolderPath("Programs")) "Mai-Tape"
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
$startShortcut = $wsh.CreateShortcut((Join-Path $startMenuDir "Mai-Tape.lnk"))
$startShortcut.TargetPath = $installedExe
$startShortcut.WorkingDirectory = $InstallDir
$startShortcut.IconLocation = $installedExe
$startShortcut.Description = "Grabador liviano de clips para Windows"
$startShortcut.Save()

$shouldDesktop = $CreateDesktopShortcut.IsPresent
$shouldStartup = $StartWithWindows.IsPresent
$shouldInstallFfmpeg = $InstallFfmpeg.IsPresent

if (-not $Silent) {
    if (-not $CreateDesktopShortcut.IsPresent) {
        $shouldDesktop = Read-YesNo "¿Crear un acceso directo en el Escritorio?" $true
    }
    if (-not $StartWithWindows.IsPresent) {
        $shouldStartup = Read-YesNo "¿Iniciar Mai-Tape minimizado con Windows?" $false
    }
}

if ($shouldDesktop) {
    $desktopPath = [Environment]::GetFolderPath("Desktop")
    $deskShortcut = $wsh.CreateShortcut((Join-Path $desktopPath "Mai-Tape.lnk"))
    $deskShortcut.TargetPath = $installedExe
    $deskShortcut.WorkingDirectory = $InstallDir
    $deskShortcut.IconLocation = $installedExe
    $deskShortcut.Description = "Grabador liviano de clips para Windows"
    $deskShortcut.Save()
}

if ($shouldStartup) {
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    New-Item -Path $runKey -Force | Out-Null
    Set-ItemProperty -Path $runKey -Name "Mai-Tape" -Value "`"$installedExe`" --minimized" -Type String
}

# Registrar en Configuración -> Aplicaciones instaladas (HKCU, sin admin)
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Mai-Tape"
New-Item -Path $uninstallKey -Force | Out-Null
$uninstallCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $InstallDir 'Uninstall-MaiTape.ps1')`""
Set-ItemProperty -Path $uninstallKey -Name "DisplayName" -Value "Mai-Tape" -Type String
Set-ItemProperty -Path $uninstallKey -Name "DisplayVersion" -Value "1.0.0" -Type String
Set-ItemProperty -Path $uninstallKey -Name "Publisher" -Value "Mai-Tape" -Type String
Set-ItemProperty -Path $uninstallKey -Name "InstallLocation" -Value $InstallDir -Type String
Set-ItemProperty -Path $uninstallKey -Name "DisplayIcon" -Value $installedExe -Type String
Set-ItemProperty -Path $uninstallKey -Name "UninstallString" -Value $uninstallCmd -Type String
Set-ItemProperty -Path $uninstallKey -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name "NoRepair" -Value 1 -Type DWord

# Verificar FFmpeg y ofrecer instalarlo si falta
$hasFfmpeg = Test-FfmpegInstalled
if ($hasFfmpeg) {
    Write-Host "[OK] FFmpeg ya está disponible en el equipo." -ForegroundColor Green
}
elseif (-not $SkipFfmpeg) {
    if (-not $Silent -and -not $InstallFfmpeg.IsPresent) {
        Write-Host ""
        Write-Host "FFmpeg no está instalado en este equipo. Es necesario para comprimir clips para Discord." -ForegroundColor Yellow
        $shouldInstallFfmpeg = Read-YesNo "¿Deseas instalar FFmpeg y agregarlo al PATH del usuario ahora?" $true
    }

    if ($shouldInstallFfmpeg) {
        $ffScript = Join-Path $InstallDir "install-ffmpeg.ps1"
        if (Test-Path -LiteralPath $ffScript) {
            & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $ffScript
        }
    }
}

Write-Host ""
Write-Host "[OK] Mai-Tape se instaló correctamente." -ForegroundColor Green
if (-not $Silent) {
    if (Read-YesNo "¿Abrir Mai-Tape ahora?" $true) {
        Start-Process -FilePath $installedExe -WorkingDirectory $InstallDir
    }
}

exit 0
