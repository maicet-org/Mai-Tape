param(
    [string]$Version = "1.0.0",
    [string]$Runtime = "win-x64",
    [bool]$SelfContained = $true
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$projectPath = Join-Path $repoRoot "Mai-Tape\Mai-Tape.csproj"
$distRoot = Join-Path $repoRoot "dist"
$packageName = "Mai-Tape-$Version-$Runtime"
$packageDir = Join-Path $distRoot $packageName
$appDir = Join-Path $packageDir "app"
$zipPath = Join-Path $distRoot "$packageName.zip"
$setupPath = Join-Path $distRoot "Mai-Tape-Setup-$Version.exe"
$checksumsPath = Join-Path $distRoot "SHA256SUMS.txt"

Write-Host "Publicando Mai-Tape v$Version ($Runtime, SelfContained=$SelfContained)..." -ForegroundColor Cyan

if (Test-Path -LiteralPath $packageDir) {
    Remove-Item -LiteralPath $packageDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
if (Test-Path -LiteralPath $setupPath) {
    Remove-Item -LiteralPath $setupPath -Force
}
if (Test-Path -LiteralPath $checksumsPath) {
    Remove-Item -LiteralPath $checksumsPath -Force
}

New-Item -ItemType Directory -Force -Path $appDir | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }
& dotnet publish $projectPath `
    -c Release `
    -r $Runtime `
    --self-contained $scFlag `
    -p:Version=$Version `
    -p:AssemblyVersion=$Version.0 `
    -p:FileVersion=$Version.0 `
    -p:PublishReadyToRun=false `
    -o $appDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] dotnet publish falló con código $LASTEXITCODE." -ForegroundColor Red
    exit $LASTEXITCODE
}

# Copiar instalador y scripts auxiliares junto a la carpeta app\
$installerDir = Join-Path $repoRoot "installer"
Copy-Item -LiteralPath (Join-Path $installerDir "Instalar-MaiTape.cmd") -Destination $packageDir -Force
Copy-Item -LiteralPath (Join-Path $installerDir "Install-MaiTape.ps1") -Destination $packageDir -Force
Copy-Item -LiteralPath (Join-Path $installerDir "Uninstall-MaiTape.ps1") -Destination $packageDir -Force
Copy-Item -LiteralPath (Join-Path $installerDir "install-ffmpeg.ps1") -Destination $packageDir -Force

# Generar archivo ZIP portable + instalador
Write-Host "Generando archivo ZIP en $zipPath..." -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $packageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal -Force

# Compilar instalador .exe si Inno Setup 6 está disponible
$isccCandidates = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if ($null -ne $iscc) {
    Write-Host "Compilando instalador con Inno Setup 6..." -ForegroundColor Cyan
    & $iscc "/DAppVersion=$Version" "/DPublishDir=$appDir" (Join-Path $installerDir "Mai-Tape.iss")
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[ERROR] Inno Setup falló con código $LASTEXITCODE." -ForegroundColor Red
        exit $LASTEXITCODE
    }
}
else {
    Write-Host "[INFO] Inno Setup 6 (ISCC.exe) no está instalado; se omitió la generación de Mai-Tape-Setup-$Version.exe." -ForegroundColor DarkGray
}

# Generar SHA256SUMS.txt para verificación de integridad en el auto-updater
$checksumLines = @()
if (Test-Path -LiteralPath $setupPath) {
    $hash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$hash  $(Split-Path -Leaf $setupPath)"
}
if (Test-Path -LiteralPath $zipPath) {
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$hash  $(Split-Path -Leaf $zipPath)"
}
if ($checksumLines.Count -gt 0) {
    [System.IO.File]::WriteAllLines($checksumsPath, $checksumLines, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "[OK] Checksums generados en: $checksumsPath" -ForegroundColor Green
}

Write-Host "[OK] Paquete generado en: $packageDir" -ForegroundColor Green
Write-Host "[OK] ZIP generado en: $zipPath" -ForegroundColor Green
if (Test-Path -LiteralPath $setupPath) {
    Write-Host "[OK] Instalador generado en: $setupPath" -ForegroundColor Green
}
exit 0
