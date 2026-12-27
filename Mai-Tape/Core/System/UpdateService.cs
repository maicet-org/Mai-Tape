using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace MaiTape.Core.System;

public sealed record UpdateInfo(
    Version Version,
    string TagName,
    string ReleaseNotes,
    string ReleaseUrl,
    string? InstallerDownloadUrl,
    string? InstallerFileName,
    string? ChecksumsDownloadUrl,
    DateTimeOffset? PublishedAt);

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    UpdateInfo? Latest,
    string Message,
    bool IsNotPublishedYet = false);

public sealed record UpdateDownloadProgress(
    double Percent,
    string StatusText);

public sealed record UpdateApplyResult(
    bool Success,
    string Message,
    bool WasCancelled = false);

public sealed class UpdateService
{
    public const string GitHubOwner = "maicet-org";
    public const string GitHubRepo = "Mai-Tape";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases";

    private const long MinInstallerSizeBytes = 512 * 1024;
    private const string InnoUninstallSubkey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B2E4E9A-4D5D-4F12-9C7C-3E8A6A4E1001}_is1";
    private const string ScriptUninstallSubkey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Mai-Tape";

    public static Version GetCurrentVersion()
    {
        Version? raw = typeof(UpdateService).Assembly.GetName().Version;
        if (raw is null)
        {
            return new Version(1, 0, 0);
        }

        return new Version(
            Math.Max(0, raw.Major),
            Math.Max(0, raw.Minor),
            Math.Max(0, raw.Build));
    }

    public static string GetUpdatesTempDirectory()
        => Path.Combine(Path.GetTempPath(), "Mai-Tape-Updates");

    public static void CleanupStaleUpdateFiles()
    {
        try
        {
            string dir = GetUpdatesTempDirectory();
            if (!Directory.Exists(dir))
            {
                return;
            }

            DateTime cutoffUtc = DateTime.UtcNow.AddHours(-24);
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Ignorar archivos en uso o sin permisos.
                }
            }
        }
        catch
        {
            // Ignorar errores al limpiar temporales de actualizaciones.
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        Version current = GetCurrentVersion();

        try
        {
            using var httpClient = CreateHttpClient(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using HttpResponseMessage response = await httpClient
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    Success: true,
                    HasUpdate: false,
                    Latest: null,
                    Message: "Aún no hay versiones publicadas en GitHub.",
                    IsNotPublishedYet: true);
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    Latest: null,
                    Message: "GitHub limitó temporalmente las consultas. Inténtalo más tarde.");
            }

            response.EnsureSuccessStatusCode();

            await using Stream jsonStream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            using JsonDocument doc = await JsonDocument
                .ParseAsync(jsonStream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            JsonElement root = doc.RootElement;
            string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl)
                ? (tagEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (!TryParseVersion(tagName, out Version remoteVersion))
            {
                return new UpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    Latest: null,
                    Message: "No se pudo interpretar el número de versión publicado.");
            }

            string releaseUrl = root.TryGetProperty("html_url", out JsonElement htmlEl) &&
                                !string.IsNullOrWhiteSpace(htmlEl.GetString())
                ? htmlEl.GetString()!
                : ReleasesPageUrl;

            string releaseNotes = root.TryGetProperty("body", out JsonElement bodyEl)
                ? (bodyEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out JsonElement pubEl) &&
                DateTimeOffset.TryParse(pubEl.GetString(), out DateTimeOffset parsedDate))
            {
                publishedAt = parsedDate;
            }

            string? installerUrl = null;
            string? installerName = null;
            string? checksumsUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assetsEl) &&
                assetsEl.ValueKind == JsonValueKind.Array)
            {
                string? fallbackExeUrl = null;
                string? fallbackExeName = null;

                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out JsonElement nameEl)
                        ? nameEl.GetString()
                        : null;
                    string? downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement dlEl)
                        ? dlEl.GetString()
                        : null;

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        continue;
                    }

                    if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = downloadUrl;
                    }
                    else if (name.StartsWith("Mai-Tape-Setup-", StringComparison.OrdinalIgnoreCase) &&
                             name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = downloadUrl;
                        installerName = name;
                    }
                    else if (fallbackExeUrl is null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        fallbackExeUrl = downloadUrl;
                        fallbackExeName = name;
                    }
                }

                if (installerUrl is null)
                {
                    installerUrl = fallbackExeUrl;
                    installerName = fallbackExeName;
                }
            }

            var info = new UpdateInfo(
                Version: remoteVersion,
                TagName: tagName,
                ReleaseNotes: releaseNotes,
                ReleaseUrl: releaseUrl,
                InstallerDownloadUrl: installerUrl,
                InstallerFileName: installerName,
                ChecksumsDownloadUrl: checksumsUrl,
                PublishedAt: publishedAt);

            bool hasUpdate = remoteVersion > current;
            string message = hasUpdate
                ? $"Nueva versión disponible: v{FormatVersion(remoteVersion)}."
                : $"Tienes la última versión (v{FormatVersion(current)}).";

            return new UpdateCheckResult(true, hasUpdate, info, message);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, null, "Búsqueda de actualizaciones cancelada.");
        }
        catch (Exception ex)
        {
            CrashLogger.Log("UpdateService.CheckForUpdatesAsync", ex);
            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                Latest: null,
                Message: "No se pudo comprobar si hay actualizaciones. Verifica tu conexión.");
        }
    }

    public async Task<UpdateApplyResult> DownloadAndLaunchInstallerAsync(
        UpdateInfo update,
        Action requestAppShutdown,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(update.InstallerDownloadUrl) ||
            !IsTrustedGitHubHttpsUrl(update.InstallerDownloadUrl))
        {
            return new UpdateApplyResult(
                Success: false,
                Message: "La versión publicada no incluye un instalador válido de GitHub.");
        }

        string safeFileName = SanitizeFileName(update.InstallerFileName, $"Mai-Tape-Setup-{FormatVersion(update.Version)}.exe");
        string tempDir = GetUpdatesTempDirectory();
        string installerPath = Path.Combine(tempDir, safeFileName);
        string partialPath = $"{installerPath}.part";

        try
        {
            Directory.CreateDirectory(tempDir);
            TryDeleteFile(partialPath);

            progress?.Report(new UpdateDownloadProgress(2, "Conectando con GitHub Releases..."));

            using var httpClient = CreateHttpClient(TimeSpan.FromMinutes(10));
            using HttpResponseMessage response = await httpClient
                .GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            await using (Stream remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var localStream = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastReportedPct = -1;

                while (true)
                {
                    int read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    downloaded += read;

                    if (totalBytes is > 0)
                    {
                        double pct = (downloaded / (double)totalBytes.Value) * 90.0;
                        int rounded = (int)Math.Floor(pct);
                        if (rounded != lastReportedPct)
                        {
                            lastReportedPct = rounded;
                            double dlMb = downloaded / (1024.0 * 1024.0);
                            double totMb = totalBytes.Value / (1024.0 * 1024.0);
                            progress?.Report(new UpdateDownloadProgress(
                                pct,
                                $"Descargando actualización ({dlMb:0.0} / {totMb:0.0} MB)..."));
                        }
                    }
                    else
                    {
                        double dlMb = downloaded / (1024.0 * 1024.0);
                        progress?.Report(new UpdateDownloadProgress(45, $"Descargando actualización ({dlMb:0.0} MB)..."));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!IsValidPeExecutable(partialPath))
            {
                TryDeleteFile(partialPath);
                return new UpdateApplyResult(
                    Success: false,
                    Message: "El archivo descargado está incompleto o dañado.");
            }

            if (!string.IsNullOrWhiteSpace(update.ChecksumsDownloadUrl) &&
                IsTrustedGitHubHttpsUrl(update.ChecksumsDownloadUrl))
            {
                progress?.Report(new UpdateDownloadProgress(92, "Verificando integridad del instalador..."));
                bool? hashValid = await VerifyChecksumAsync(
                    httpClient,
                    update.ChecksumsDownloadUrl,
                    safeFileName,
                    partialPath,
                    cancellationToken).ConfigureAwait(false);

                if (hashValid == false)
                {
                    TryDeleteFile(partialPath);
                    return new UpdateApplyResult(
                        Success: false,
                        Message: "La verificación SHA-256 del instalador no coincidió. Descarga abortada por seguridad.");
                }
            }

            File.Move(partialPath, installerPath, overwrite: true);
            progress?.Report(new UpdateDownloadProgress(98, "Iniciando instalador..."));

            bool silentUpgrade = IsInstalledViaSetup();
            string installerArgs = silentUpgrade
                ? "/VERYSILENT /NORESTART /SP- /SUPPRESSMSGBOXES /RELAUNCH=1"
                : "/RELAUNCH=1";

            LaunchDetachedInstallerAfterExit(installerPath, installerArgs);
            progress?.Report(new UpdateDownloadProgress(100, "Reiniciando para aplicar la actualización..."));

            requestAppShutdown();
            return new UpdateApplyResult(true, "Aplicando actualización...");
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partialPath);
            return new UpdateApplyResult(
                Success: false,
                Message: "Descarga de actualización cancelada.",
                WasCancelled: true);
        }
        catch (Exception ex)
        {
            TryDeleteFile(partialPath);
            CrashLogger.Log("UpdateService.DownloadAndLaunchInstallerAsync", ex);
            return new UpdateApplyResult(
                Success: false,
                Message: $"No se pudo descargar la actualización: {ex.Message}");
        }
    }

    public static void OpenReleasesPage(string? url = null)
    {
        string target = !string.IsNullOrWhiteSpace(url) && IsTrustedGitHubHttpsUrl(url)
            ? url
            : ReleasesPageUrl;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignorar si no se pudo abrir el navegador predeterminado.
        }
    }

    public static string FormatVersion(Version version)
        => $"{Math.Max(0, version.Major)}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";

    private static bool TryParseVersion(string rawTag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return false;
        }

        string cleaned = rawTag.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        int plusIdx = cleaned.IndexOf('+');
        if (plusIdx > 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        if (!Version.TryParse(cleaned, out Version? parsed) || parsed is null)
        {
            return false;
        }

        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build));
        return true;
    }

    private static bool IsTrustedGitHubHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Mai-Tape/{FormatVersion(GetCurrentVersion())}");
        return client;
    }

    private static async Task<bool?> VerifyChecksumAsync(
        HttpClient httpClient,
        string checksumsUrl,
        string targetFileName,
        string localFilePath,
        CancellationToken cancellationToken)
    {
        string checksumText;
        try
        {
            checksumText = await httpClient
                .GetStringAsync(checksumsUrl, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        string? expectedHash = null;
        foreach (string rawLine in checksumText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            int sep = line.IndexOfAny([' ', '\t']);
            if (sep <= 0)
            {
                continue;
            }

            string hashPart = line[..sep].Trim();
            string filePart = line[(sep + 1)..].Trim().TrimStart('*');
            string fileName = Path.GetFileName(filePart);

            if (string.Equals(fileName, targetFileName, StringComparison.OrdinalIgnoreCase) &&
                hashPart.Length == 64)
            {
                expectedHash = hashPart;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            return null;
        }

        await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] actualBytes = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        string actualHash = Convert.ToHexString(actualBytes);

        return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidPeExecutable(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < MinInstallerSizeBytes)
            {
                return false;
            }

            using FileStream fs = File.OpenRead(filePath);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInstalledViaSetup()
    {
        try
        {
            string localProgramsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "Mai-Tape");

            string currentBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(currentBase, localProgramsDir, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            using RegistryKey? innoKey = Registry.CurrentUser.OpenSubKey(InnoUninstallSubkey);
            if (innoKey?.GetValue("InstallLocation") is string innoLoc &&
                !string.IsNullOrWhiteSpace(innoLoc) &&
                string.Equals(
                    Path.GetFullPath(innoLoc).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    currentBase,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            using RegistryKey? scriptKey = Registry.CurrentUser.OpenSubKey(ScriptUninstallSubkey);
            if (scriptKey?.GetValue("InstallLocation") is string scriptLoc &&
                !string.IsNullOrWhiteSpace(scriptLoc) &&
                string.Equals(
                    Path.GetFullPath(scriptLoc).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    currentBase,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // En caso de duda, preferimos el asistente interactivo en vez de modo silencioso.
        }

        return false;
    }

    private static void LaunchDetachedInstallerAfterExit(string installerPath, string installerArgs)
    {
        int currentPid = Environment.ProcessId;
        string escapedPath = installerPath.Replace("'", "''");
        string escapedArgs = installerArgs.Replace("'", "''");

        string psCommand =
            $"Wait-Process -Id {currentPid} -Timeout 20 -ErrorAction SilentlyContinue; " +
            $"Start-Sleep -Milliseconds 300; " +
            $"Start-Process -FilePath '{escapedPath}' -ArgumentList '{escapedArgs}'";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(psCommand);

        Process.Start(psi);
    }

    private static string SanitizeFileName(string? candidate, string fallback)
    {
        string raw = string.IsNullOrWhiteSpace(candidate) ? fallback : Path.GetFileName(candidate);
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignorar errores al limpiar temporales.
        }
    }
}
