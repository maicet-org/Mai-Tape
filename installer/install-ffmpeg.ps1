param(
    [switch]$Force,
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\FFmpeg\bin")
)

$ErrorActionPreference = "Stop"

function Test-FfmpegAvailable {
    $targets = @("Process", "User", "Machine")
    foreach ($t in $targets) {
        $p = [Environment]::GetEnvironmentVariable("PATH", $t)
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        foreach ($entry in ($p -split ";")) {
            $clean = $entry.Trim().Trim('"')
            if ([string]::IsNullOrWhiteSpace($clean)) { continue }
            $candidate = Join-Path $clean "ffmpeg.exe"
            if (Test-Path -LiteralPath $candidate) {
                return $candidate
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
        if (Test-Path -LiteralPath $c) {
            return $c
        }
    }

    return $null
}

function Add-ToUserPath([string]$dir) {
    $normalized = [System.IO.Path]::GetFullPath($dir).TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable("PATH", "User")
    if ($null -eq $userPath) { $userPath = "" }

    $exists = $false
    foreach ($entry in ($userPath -split ";")) {
        $clean = $entry.Trim().Trim('"')
        if ([string]::IsNullOrWhiteSpace($clean)) { continue }
        try {
            $full = [System.IO.Path]::GetFullPath($clean).TrimEnd('\')
            if ($full -ieq $normalized) {
                $exists = $true
                break
            }
        }
        catch { }
    }

    if (-not $exists) {
        if ([string]::IsNullOrWhiteSpace($userPath)) {
            $newPath = $normalized
        }
        else {
            $newPath = $userPath.TrimEnd(';') + ";" + $normalized
        }

        [Environment]::SetEnvironmentVariable("PATH", $newPath, "User")

        $sig = @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(
    IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam,
    uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
'@
        try {
            $native = Add-Type -MemberDefinition $sig -Name "EnvBroadcast" -Namespace "MaiTapeSetup" -PassThru -ErrorAction SilentlyContinue
            if ($null -ne $native) {
                $result = [UIntPtr]::Zero
                [void]$native::SendMessageTimeout([IntPtr]0xFFFF, 0x001A, [UIntPtr]::Zero, "Environment", 2, 2000, [ref]$result)
            }
        }
        catch { }

        Write-Host "[OK] Se agregó '$normalized' al PATH del usuario." -ForegroundColor Green
    }
    else {
        Write-Host "[OK] '$normalized' ya estaba en el PATH del usuario." -ForegroundColor DarkGray
    }

    $procPath = [Environment]::GetEnvironmentVariable("PATH", "Process")
    if ($null -eq $procPath) { $procPath = "" }
    if ($procPath -notlike "*$normalized*") {
        [Environment]::SetEnvironmentVariable("PATH", ($procPath.TrimEnd(';') + ";" + $normalized), "Process")
    }
}

if (-not $Force) {
    $existing = Test-FfmpegAvailable
    if ($null -ne $existing) {
        Write-Host "[OK] FFmpeg ya está disponible en: $existing" -ForegroundColor Green
        exit 0
    }
}

Write-Host "Instalando FFmpeg en '$InstallDir'..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

$zipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"
$tempZip = Join-Path $env:TEMP ("maitape_ffmpeg_" + [Guid]::NewGuid().ToString("N") + ".zip")
$installedOk = $false

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Write-Host "Descargando desde gyan.dev..." -ForegroundColor Gray
    Invoke-WebRequest -Uri $zipUrl -OutFile $tempZip -UseBasicParsing -TimeoutSec 300

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($tempZip)
    try {
        foreach ($entry in $archive.Entries) {
            $name = [System.IO.Path]::GetFileName($entry.FullName)
            if ($name -ieq "ffmpeg.exe" -or $name -ieq "ffprobe.exe") {
                $dest = Join-Path $InstallDir $name
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                Write-Host "Extraído: $dest" -ForegroundColor Gray
            }
        }
    }
    finally {
        $archive.Dispose()
    }

    $ffmpegExe = Join-Path $InstallDir "ffmpeg.exe"
    if (Test-Path -LiteralPath $ffmpegExe) {
        Add-ToUserPath $InstallDir
        Write-Host "[OK] FFmpeg instalado correctamente en: $ffmpegExe" -ForegroundColor Green
        $installedOk = $true
    }
}
catch {
    Write-Host "[AVISO] No se pudo descargar FFmpeg directamente: $($_.Exception.Message)" -ForegroundColor Yellow
}
finally {
    if (Test-Path -LiteralPath $tempZip) {
        Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
    }
}

if (-not $installedOk) {
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($null -ne $winget) {
        Write-Host "Intentando instalar FFmpeg mediante winget..." -ForegroundColor Cyan
        & winget install --id Gyan.FFmpeg.Essentials --accept-source-agreements --accept-package-agreements
        if ($LASTEXITCODE -eq 0) {
            Write-Host "[OK] FFmpeg instalado mediante winget." -ForegroundColor Green
            exit 0
        }
    }

    Write-Host "[ERROR] No se pudo instalar FFmpeg automáticamente. Puedes instalarlo luego desde Calidad y Audio -> Enviar por Discord." -ForegroundColor Red
    exit 1
}

exit 0
