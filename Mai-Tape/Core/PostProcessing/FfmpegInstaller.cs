using System.IO;
using System.IO.Compression;
using System.Net.Http;
using MaiTape.Core.System;

namespace MaiTape.Core.PostProcessing;

public sealed record FfmpegInstallProgress(
    double Percent,
    string StatusText);

public sealed record FfmpegInstallResult(
    bool Success,
    string? FfmpegPath,
    bool AddedToUserPath,
    string Message,
    bool WasCancelled = false);

public sealed class FfmpegInstaller
{
    public const string DownloadUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    public static string GetInstallBinDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", "FFmpeg", "bin");
    }

    public async Task<FfmpegInstallResult> InstallAsync(
        IProgress<FfmpegInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string installBinDir = GetInstallBinDirectory();
        string tempZipPath = Path.Combine(Path.GetTempPath(), $"maitape_ffmpeg_{Guid.NewGuid():N}.zip");

        try
        {
            Directory.CreateDirectory(installBinDir);
            progress?.Report(new FfmpegInstallProgress(2, "Conectando con el servidor de descarga..."));

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mai-Tape/1.0");

            using HttpResponseMessage response = await httpClient
                .GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            await using (Stream remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var localFile = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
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

                    await localFile.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    downloaded += read;

                    if (totalBytes is > 0)
                    {
                        double pct = (downloaded / (double)totalBytes.Value) * 80.0;
                        int rounded = (int)Math.Floor(pct);
                        if (rounded != lastReportedPct)
                        {
                            lastReportedPct = rounded;
                            double dlMb = downloaded / (1024.0 * 1024.0);
                            double totMb = totalBytes.Value / (1024.0 * 1024.0);
                            progress?.Report(new FfmpegInstallProgress(
                                pct,
                                $"Descargando FFmpeg ({dlMb:0.0} / {totMb:0.0} MB)..."));
                        }
                    }
                    else
                    {
                        double dlMb = downloaded / (1024.0 * 1024.0);
                        progress?.Report(new FfmpegInstallProgress(40, $"Descargando FFmpeg ({dlMb:0.0} MB)..."));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new FfmpegInstallProgress(82, "Extrayendo ffmpeg.exe y ffprobe.exe..."));

            string ffmpegExePath = Path.Combine(installBinDir, "ffmpeg.exe");
            string ffprobeExePath = Path.Combine(installBinDir, "ffprobe.exe");
            bool extractedFfmpeg = false;

            await Task.Run(() =>
            {
                using ZipArchive archive = ZipFile.OpenRead(tempZipPath);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string fileName = Path.GetFileName(entry.FullName);
                    if (string.Equals(fileName, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        ExtractEntryOverwrite(entry, ffmpegExePath);
                        extractedFfmpeg = true;
                        progress?.Report(new FfmpegInstallProgress(90, "ffmpeg.exe extraído."));
                    }
                    else if (string.Equals(fileName, "ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        ExtractEntryOverwrite(entry, ffprobeExePath);
                        progress?.Report(new FfmpegInstallProgress(94, "ffprobe.exe extraído."));
                    }
                }
            }, cancellationToken).ConfigureAwait(false);

            if (!extractedFfmpeg || !File.Exists(ffmpegExePath))
            {
                return new FfmpegInstallResult(
                    Success: false,
                    FfmpegPath: null,
                    AddedToUserPath: false,
                    Message: "El paquete descargado no contenía ffmpeg.exe.");
            }

            progress?.Report(new FfmpegInstallProgress(96, "Configurando PATH del usuario..."));
            bool addedToPath = EnsureDirectoryInUserPath(installBinDir);
            progress?.Report(new FfmpegInstallProgress(100, "FFmpeg instalado correctamente."));

            string msg = addedToPath
                ? "FFmpeg se instaló y se agregó al PATH del usuario."
                : "FFmpeg se instaló correctamente (la carpeta ya estaba en el PATH).";

            return new FfmpegInstallResult(
                Success: true,
                FfmpegPath: ffmpegExePath,
                AddedToUserPath: addedToPath,
                Message: msg);
        }
        catch (OperationCanceledException)
        {
            return new FfmpegInstallResult(
                Success: false,
                FfmpegPath: null,
                AddedToUserPath: false,
                Message: "Instalación de FFmpeg cancelada.",
                WasCancelled: true);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("FfmpegInstaller.InstallAsync", ex);
            return new FfmpegInstallResult(
                Success: false,
                FfmpegPath: null,
                AddedToUserPath: false,
                Message: $"No se pudo instalar FFmpeg: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }
            catch
            {
                // Ignorar si no se puede borrar el archivo temporal.
            }
        }
    }

    public static bool EnsureDirectoryInUserPath(string directory)
    {
        string normalizedTarget = NormalizeDir(directory);
        if (string.IsNullOrWhiteSpace(normalizedTarget))
        {
            return false;
        }

        string userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
        bool existsInUser = ContainsPathEntry(userPath, normalizedTarget);
        if (!existsInUser)
        {
            string updatedUserPath = string.IsNullOrWhiteSpace(userPath)
                ? normalizedTarget
                : $"{userPath.TrimEnd(Path.PathSeparator)}{Path.PathSeparator}{normalizedTarget}";

            Environment.SetEnvironmentVariable("PATH", updatedUserPath, EnvironmentVariableTarget.User);
            BroadcastEnvironmentChanged();
        }

        string processPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process) ?? string.Empty;
        if (!ContainsPathEntry(processPath, normalizedTarget))
        {
            string updatedProcessPath = string.IsNullOrWhiteSpace(processPath)
                ? normalizedTarget
                : $"{processPath.TrimEnd(Path.PathSeparator)}{Path.PathSeparator}{normalizedTarget}";

            Environment.SetEnvironmentVariable("PATH", updatedProcessPath, EnvironmentVariableTarget.Process);
        }

        return !existsInUser;
    }

    private static void ExtractEntryOverwrite(ZipArchiveEntry entry, string destinationPath)
    {
        string tempPath = $"{destinationPath}.tmp";
        try
        {
            entry.ExtractToFile(tempPath, overwrite: true);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignorar si no se puede limpiar el temporal.
            }
        }
    }

    private static bool ContainsPathEntry(string pathEnv, string normalizedTarget)
    {
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(NormalizeDir(entry.Trim('"')), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDir(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void BroadcastEnvironmentChanged()
    {
        try
        {
            _ = NativeMethods.SendMessageTimeout(
                NativeMethods.HWND_BROADCAST,
                NativeMethods.WM_SETTINGCHANGE,
                0,
                "Environment",
                NativeMethods.SMTO_ABORTIFHUNG,
                2000,
                out _);
        }
        catch
        {
            // Ignorar si la difusión falla.
        }
    }
}
