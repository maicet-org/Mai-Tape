using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MaiTape.Core.Config;

namespace MaiTape.Core.PostProcessing;

public sealed record MediaProbeInfo(
    double DurationSeconds,
    int Width,
    int Height,
    double Fps,
    bool HasAudio);

public sealed record DiscordCompressionPlan(
    int VideoBitrateKbps,
    int AudioBitrateKbps,
    int AudioChannels,
    int? TargetHeight,
    int? TargetFps,
    bool HasAudio,
    double EstimatedSizeMb);

public sealed record DiscordCompressionProgress(
    double Percent,
    string StatusText);

public sealed record DiscordCompressionResult(
    bool Success,
    string? OutputPath,
    long OriginalBytes,
    long OutputBytes,
    bool AlreadyUnderTarget,
    string Message,
    DiscordCompressionPlan? Plan = null,
    bool WasCancelled = false);

public sealed record FfmpegDiscoveryResult(
    string Path,
    bool SupportsTwoPassX264,
    bool HasFfprobe);

public sealed class DiscordCompressor
{
    private enum VideoEncoderBackend
    {
        LibX264,
        H264MediaFoundation,
        LibOpenH264
    }

    private static readonly ConcurrentDictionary<string, VideoEncoderBackend> EncoderCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VideoStreamLineRegex = new(
        @"Stream\s+#\d+:\d+.*?:\s*Video:\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex AudioStreamLineRegex = new(
        @"Stream\s+#\d+:\d+.*?:\s*Audio:",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex DimensionsRegex = new(
        @"(?<!\d)(\d{2,5})x(\d{2,5})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FpsRegex = new(
        @"(\d+(?:\.\d+)?)\s*(?:fps|tbr)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DiscordSuffixRegex = new(
        @"_(?:discord|compressed|comprimido)(?:_\d+(?:\.\d+)?(?:MB|GB))?(?:_\d+)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs",
        "MSOCache", "WinSxS", "node_modules", ".git", ".vs", ".nuget", ".gradle",
        ".cargo", ".rustup", "obj", "Steam", "SteamLibrary", "Epic Games", "Riot Games",
        "XboxGames", "WindowsApps", "Temp", "Tmp", "Cache", "GPUCache", "Code Cache",
        "CrashDumps", "Logs", "Google", "Discord", "Spotify", "NVIDIA", "AMD", "Intel",
        "JetBrains", "Mozilla", "Edge", "Packages", "D3DSCache", "npm-cache", "pip"
    };

    public static string? ResolveFfmpegPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }

            if (Directory.Exists(trimmed))
            {
                string direct = Path.Combine(trimmed, "ffmpeg.exe");
                if (File.Exists(direct)) return Path.GetFullPath(direct);

                string inBin = Path.Combine(trimmed, "bin", "ffmpeg.exe");
                if (File.Exists(inBin)) return Path.GetFullPath(inBin);
            }
        }

        string baseDir = AppContext.BaseDirectory;
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Mai-Tape");

        string[] staticCandidates =
        [
            Path.Combine(baseDir, "ffmpeg.exe"),
            Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe"),
            Path.Combine(baseDir, "tools", "ffmpeg.exe"),
            Path.Combine(baseDir, "tools", "ffmpeg", "bin", "ffmpeg.exe"),
            Path.Combine(appDataDir, "ffmpeg.exe"),
            Path.Combine(appDataDir, "ffmpeg", "ffmpeg.exe")
        ];

        foreach (string candidate in staticCandidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        string? inPath = FindExecutableInPath("ffmpeg.exe");
        if (!string.IsNullOrWhiteSpace(inPath))
        {
            return inPath;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string[] commonLocations =
        [
            Path.Combine(localAppData, "Programs", "FFmpeg", "bin", "ffmpeg.exe"),
            Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe"),
            Path.Combine(userProfile, "scoop", "shims", "ffmpeg.exe"),
            @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe"
        ];

        foreach (string candidate in commonLocations)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        string wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPackages))
        {
            try
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(wingetPackages, "Gyan.FFmpeg*", SearchOption.TopDirectoryOnly))
                {
                    string? found = Directory.EnumerateFiles(pkgDir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        return Path.GetFullPath(found);
                    }
                }
            }
            catch
            {
                // Ignorar errores de acceso en carpetas de paquetes.
            }
        }

        return null;
    }

    public static async Task<FfmpegDiscoveryResult?> SearchSystemForFfmpegAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        CancellationToken ct = timeoutCts.Token;

        var evaluatedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (FfmpegDiscoveryResult Result, int Score)? best = null;

        void Consider((FfmpegDiscoveryResult Result, int Score)? candidate)
        {
            if (candidate is { } c && (!best.HasValue || c.Score > best.Value.Score))
            {
                best = c;
            }
        }

        string? instant = ResolveFfmpegPath(null);
        if (!string.IsNullOrWhiteSpace(instant) && evaluatedPaths.Add(instant))
        {
            try
            {
                Consider(await EvaluateCandidateAsync(instant, IsPreferredInstallPath(instant), ct).ConfigureAwait(false));
                if (best is { Score: >= 135 } ||
                    best is { Result: { SupportsTwoPassX264: true, HasFfprobe: true } })
                {
                    return best.Value.Result;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return best?.Result;
            }
        }

        try
        {
            await Task.Run(async () =>
            {
                var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var enumOptions = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                };

                foreach ((string rootPath, int maxDepth) in BuildSearchRoots())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Directory.Exists(rootPath))
                    {
                        continue;
                    }

                    var queue = new Queue<(string Dir, int Depth)>();
                    if (visitedDirs.Add(NormalizeDirectoryPath(rootPath)))
                    {
                        queue.Enqueue((rootPath, 0));
                    }

                    while (queue.Count > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        (string currentDir, int depth) = queue.Dequeue();

                        string directExe = Path.Combine(currentDir, "ffmpeg.exe");
                        if (File.Exists(directExe))
                        {
                            string fullExe = Path.GetFullPath(directExe);
                            if (evaluatedPaths.Add(fullExe))
                            {
                                Consider(await EvaluateCandidateAsync(fullExe, IsPreferredInstallPath(fullExe), ct)
                                    .ConfigureAwait(false));
                                if (best is { Score: >= 135 })
                                {
                                    return;
                                }
                            }
                        }

                        if (depth >= maxDepth)
                        {
                            continue;
                        }

                        IEnumerable<string> subDirs;
                        try
                        {
                            subDirs = Directory.EnumerateDirectories(currentDir, "*", enumOptions);
                        }
                        catch
                        {
                            continue;
                        }

                        foreach (string subDir in subDirs)
                        {
                            string name = Path.GetFileName(subDir);
                            if (string.IsNullOrEmpty(name) || SkippedDirectoryNames.Contains(name))
                            {
                                continue;
                            }

                            if (visitedDirs.Add(NormalizeDirectoryPath(subDir)))
                            {
                                queue.Enqueue((subDir, depth + 1));
                            }
                        }
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Se alcanzó el límite de tiempo de búsqueda rápida; devolver el mejor candidato hallado.
        }

        return best?.Result;
    }

    private static IEnumerable<(string RootPath, int MaxDepth)> BuildSearchRoots()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return (Path.Combine(userProfile, "Downloads"), 4);
        }

        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop))
        {
            yield return (desktop, 4);
        }

        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents))
        {
            yield return (documents, 4);
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return (userProfile, 4);
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return (Path.Combine(localAppData, "Microsoft", "WinGet", "Packages"), 4);
            yield return (localAppData, 3);
        }

        if (!string.IsNullOrWhiteSpace(appData))
        {
            yield return (appData, 3);
        }

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            yield break;
        }

        foreach (DriveInfo drive in drives)
        {
            bool ready = false;
            try
            {
                ready = drive.DriveType == DriveType.Fixed && drive.IsReady;
            }
            catch
            {
                // Ignorar unidades no accesibles.
            }

            if (ready)
            {
                yield return (drive.RootDirectory.FullName, 4);
            }
        }
    }

    private static string NormalizeDirectoryPath(string path)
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

    private static bool IsPreferredInstallPath(string ffmpegPath)
    {
        string? dir = Path.GetDirectoryName(ffmpegPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }

        string normalizedDir = NormalizeDirectoryPath(dir);
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(NormalizeDirectoryPath(entry.Trim('"')), normalizedDir, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return ffmpegPath.Contains(@"\WinGet\", StringComparison.OrdinalIgnoreCase)
            || ffmpegPath.Contains(@"\scoop\", StringComparison.OrdinalIgnoreCase)
            || ffmpegPath.Contains(@"\chocolatey\", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(FfmpegDiscoveryResult Result, int Score)?> EvaluateCandidateAsync(
        string candidatePath,
        bool isPreferredLocation,
        CancellationToken cancellationToken)
    {
        using var evalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        evalCts.CancelAfter(TimeSpan.FromSeconds(2));

        VideoEncoderBackend backend;
        try
        {
            backend = await DetectVideoEncoderAsync(candidatePath, evalCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        string? dir = Path.GetDirectoryName(candidatePath);
        bool hasFfprobe = !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "ffprobe.exe"));
        bool hasFfmpegInFolder = !string.IsNullOrWhiteSpace(dir) &&
            dir.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase);

        int score = backend switch
        {
            VideoEncoderBackend.LibX264 => 100,
            VideoEncoderBackend.H264MediaFoundation => 60,
            _ => 20
        };

        if (hasFfprobe) score += 20;
        if (hasFfmpegInFolder) score += 15;
        if (isPreferredLocation) score += 10;

        var discovery = new FfmpegDiscoveryResult(
            Path: candidatePath,
            SupportsTwoPassX264: backend == VideoEncoderBackend.LibX264,
            HasFfprobe: hasFfprobe);

        return (discovery, score);
    }

    public static string? ResolveFfprobePath(string ffmpegPath)
    {
        if (!string.IsNullOrWhiteSpace(ffmpegPath))
        {
            string? dir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string sibling = Path.Combine(dir, "ffprobe.exe");
                if (File.Exists(sibling))
                {
                    return Path.GetFullPath(sibling);
                }
            }
        }

        return FindExecutableInPath("ffprobe.exe");
    }

    private static string? FindExecutableInPath(string executableName)
    {
        EnvironmentVariableTarget[] targets =
        [
            EnvironmentVariableTarget.Process,
            EnvironmentVariableTarget.User,
            EnvironmentVariableTarget.Machine
        ];

        foreach (EnvironmentVariableTarget target in targets)
        {
            string? pathEnv;
            try
            {
                pathEnv = Environment.GetEnvironmentVariable("PATH", target);
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(pathEnv))
            {
                continue;
            }

            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry.Trim('"'), executableName);
                    if (File.Exists(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                }
                catch
                {
                    // Ignorar rutas inválidas en PATH.
                }
            }
        }

        return null;
    }

    public async Task<MediaProbeInfo> ProbeAsync(
        string ffmpegPath,
        string inputPath,
        CancellationToken cancellationToken = default)
    {
        string? ffprobePath = ResolveFfprobePath(ffmpegPath);
        if (!string.IsNullOrWhiteSpace(ffprobePath))
        {
            MediaProbeInfo? probed = await TryProbeWithFfprobeAsync(ffprobePath, inputPath, cancellationToken)
                .ConfigureAwait(false);
            if (probed is not null && probed.DurationSeconds > 0.05)
            {
                return probed;
            }
        }

        return await ProbeWithFfmpegAsync(ffmpegPath, inputPath, cancellationToken).ConfigureAwait(false);
    }

    public static DiscordCompressionPlan CalculatePlan(
        MediaProbeInfo probe,
        double targetSizeMb,
        int preferredAudioBitrateKbps = 128)
    {
        double clampedTargetMb = Math.Clamp(targetSizeMb, 5.0, 1024.0);
        double duration = Math.Max(0.5, probe.DurationSeconds);
        double totalBudgetKbps = (clampedTargetMb * 8192.0 * 0.95) / duration;

        int audioKbps = 0;
        int audioChannels = 0;

        if (probe.HasAudio)
        {
            audioKbps = totalBudgetKbps >= 2500
                ? Math.Clamp(preferredAudioBitrateKbps, 96, 160)
                : Math.Clamp(preferredAudioBitrateKbps, 64, 128);

            if (totalBudgetKbps < 1200)
            {
                audioKbps = Math.Min(audioKbps, 96);
            }

            if (totalBudgetKbps < 600)
            {
                audioKbps = Math.Min(audioKbps, 64);
            }

            if (totalBudgetKbps < 300)
            {
                audioKbps = Math.Min(audioKbps, 48);
            }

            int quarterCap = Math.Max(32, (int)Math.Floor(totalBudgetKbps * 0.25));
            audioKbps = Math.Max(32, Math.Min(audioKbps, quarterCap));
            audioChannels = audioKbps <= 48 ? 1 : 2;
        }

        int videoKbps = Math.Max(100, (int)Math.Floor(totalBudgetKbps - audioKbps));
        return BuildPlanWithScale(probe, videoKbps, audioKbps, audioChannels, duration);
    }

    public async Task<DiscordCompressionResult> CompressAsync(
        string inputPath,
        DiscordSettings settings,
        int preferredAudioBitrateKbps = 128,
        IProgress<DiscordCompressionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: 0,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: "El archivo del clip no existe o fue movido.");
        }

        long originalBytes = new FileInfo(inputPath).Length;
        double targetMb = Math.Clamp(settings.TargetSizeMb, 5.0, 1024.0);
        long alreadyFitsLimit = (long)(targetMb * 1_000_000.0 * 0.99);

        if (originalBytes <= alreadyFitsLimit &&
            string.Equals(Path.GetExtension(inputPath), ".mp4", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(new DiscordCompressionProgress(100, "El clip ya cumple el límite."));
            return new DiscordCompressionResult(
                Success: true,
                OutputPath: inputPath,
                OriginalBytes: originalBytes,
                OutputBytes: originalBytes,
                AlreadyUnderTarget: true,
                Message: string.Format(
                    CultureInfo.InvariantCulture,
                    "El clip ya pesa {0} (por debajo de {1:0.#} MB).",
                    FormatSize(originalBytes),
                    targetMb));
        }

        string? ffmpegPath = ResolveFfmpegPath(settings.FfmpegPath);
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: originalBytes,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: "No se encontró FFmpeg. Instala FFmpeg o selecciona ffmpeg.exe en Calidad y Audio → Comprimir.");
        }

        progress?.Report(new DiscordCompressionProgress(2, "Analizando clip..."));

        MediaProbeInfo probe;
        VideoEncoderBackend backend;
        try
        {
            probe = await ProbeAsync(ffmpegPath, inputPath, cancellationToken).ConfigureAwait(false);
            backend = await DetectVideoEncoderAsync(ffmpegPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: originalBytes,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: "Compresión cancelada.",
                WasCancelled: true);
        }
        catch (Exception ex)
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: originalBytes,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: ex.Message);
        }

        DiscordCompressionPlan plan = CalculatePlan(probe, targetMb, preferredAudioBitrateKbps);
        string finalOutputPath = BuildOutputPath(inputPath, targetMb);
        string tempOutputPath = $"{finalOutputPath}.part.mp4";
        string passLogBase = Path.Combine(Path.GetTempPath(), $"maitape_pass_{Guid.NewGuid():N}");

        try
        {
            await EncodeAttemptAsync(
                ffmpegPath,
                backend,
                inputPath,
                tempOutputPath,
                passLogBase,
                probe.DurationSeconds,
                plan,
                isRetry: false,
                progress,
                cancellationToken).ConfigureAwait(false);

            long strictLimitBytes = (long)(targetMb * 1024.0 * 1024.0 * 0.99);
            long outputBytes = File.Exists(tempOutputPath) ? new FileInfo(tempOutputPath).Length : 0;

            if (outputBytes > strictLimitBytes && outputBytes > 0)
            {
                double ratio = (strictLimitBytes * 0.90) / outputBytes;
                int adjustedVideoKbps = Math.Max(100, (int)Math.Floor(plan.VideoBitrateKbps * ratio));
                plan = BuildPlanWithScale(
                    probe,
                    adjustedVideoKbps,
                    plan.AudioBitrateKbps,
                    plan.AudioChannels,
                    Math.Max(0.5, probe.DurationSeconds));

                TryDeleteFile(tempOutputPath);
                CleanupPassLogs(passLogBase);

                await EncodeAttemptAsync(
                    ffmpegPath,
                    backend,
                    inputPath,
                    tempOutputPath,
                    passLogBase,
                    probe.DurationSeconds,
                    plan,
                    isRetry: true,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                outputBytes = File.Exists(tempOutputPath) ? new FileInfo(tempOutputPath).Length : 0;
            }

            if (outputBytes <= 0)
            {
                return new DiscordCompressionResult(
                    Success: false,
                    OutputPath: null,
                    OriginalBytes: originalBytes,
                    OutputBytes: 0,
                    AlreadyUnderTarget: false,
                    Message: "FFmpeg terminó sin generar un archivo válido.",
                    Plan: plan);
            }

            File.Move(tempOutputPath, finalOutputPath, overwrite: true);
            progress?.Report(new DiscordCompressionProgress(100, "Compresión completada."));

            return new DiscordCompressionResult(
                Success: true,
                OutputPath: finalOutputPath,
                OriginalBytes: originalBytes,
                OutputBytes: outputBytes,
                AlreadyUnderTarget: false,
                Message: $"Comprimido de {FormatSize(originalBytes)} a {FormatSize(outputBytes)}.",
                Plan: plan);
        }
        catch (OperationCanceledException)
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: originalBytes,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: "Compresión cancelada.",
                Plan: plan,
                WasCancelled: true);
        }
        catch (Exception ex)
        {
            return new DiscordCompressionResult(
                Success: false,
                OutputPath: null,
                OriginalBytes: originalBytes,
                OutputBytes: 0,
                AlreadyUnderTarget: false,
                Message: $"Error al comprimir: {ex.Message}",
                Plan: plan);
        }
        finally
        {
            TryDeleteFile(tempOutputPath);
            CleanupPassLogs(passLogBase);
        }
    }

    private static DiscordCompressionPlan BuildPlanWithScale(
        MediaProbeInfo probe,
        int videoKbps,
        int audioKbps,
        int audioChannels,
        double duration)
    {
        (int? maxHeight, int maxFps) = videoKbps switch
        {
            >= 5000 => ((int?)null, 60),
            >= 3200 => (1080, 60),
            >= 2000 => (1080, 30),
            >= 1000 => (720, 30),
            >= 500 => (480, 30),
            >= 280 => (480, 24),
            _ => (360, 20)
        };

        int? targetHeight = (maxHeight.HasValue && probe.Height > maxHeight.Value)
            ? maxHeight.Value
            : null;
        int? targetFps = (probe.Fps > maxFps + 1.0)
            ? maxFps
            : null;

        double estimatedSizeMb = ((videoKbps + audioKbps) * duration) / 8192.0;

        return new DiscordCompressionPlan(
            VideoBitrateKbps: videoKbps,
            AudioBitrateKbps: audioKbps,
            AudioChannels: audioChannels,
            TargetHeight: targetHeight,
            TargetFps: targetFps,
            HasAudio: probe.HasAudio,
            EstimatedSizeMb: estimatedSizeMb);
    }

    private static async Task<VideoEncoderBackend> DetectVideoEncoderAsync(
        string ffmpegPath,
        CancellationToken cancellationToken)
    {
        if (EncoderCache.TryGetValue(ffmpegPath, out VideoEncoderBackend cached))
        {
            return cached;
        }

        (int exitCode, string stdout, string stderr) = await RunSimpleProcessAsync(
            ffmpegPath,
            ["-hide_banner", "-encoders"],
            cancellationToken).ConfigureAwait(false);

        string combined = $"{stdout}\n{stderr}";
        if (exitCode != 0 && string.IsNullOrWhiteSpace(combined))
        {
            throw new InvalidOperationException("No se pudo consultar los codificadores de FFmpeg.");
        }

        VideoEncoderBackend? detected = null;
        if (Regex.IsMatch(combined, @"\blibx264\b", RegexOptions.CultureInvariant))
        {
            detected = VideoEncoderBackend.LibX264;
        }
        else if (Regex.IsMatch(combined, @"\bh264_mf\b", RegexOptions.CultureInvariant))
        {
            detected = VideoEncoderBackend.H264MediaFoundation;
        }
        else if (Regex.IsMatch(combined, @"\blibopenh264\b", RegexOptions.CultureInvariant))
        {
            detected = VideoEncoderBackend.LibOpenH264;
        }

        if (!detected.HasValue)
        {
            throw new InvalidOperationException(
                "El binario de FFmpeg seleccionado no incluye un codificador H.264 compatible (libx264, h264_mf o libopenh264).");
        }

        EncoderCache[ffmpegPath] = detected.Value;
        return detected.Value;
    }

    private static async Task<MediaProbeInfo?> TryProbeWithFfprobeAsync(
        string ffprobePath,
        string inputPath,
        CancellationToken cancellationToken)
    {
        try
        {
            (int exitCode, string stdout, _) = await RunSimpleProcessAsync(
                ffprobePath,
                [
                    "-v", "error",
                    "-show_entries", "format=duration:stream=codec_type,width,height,avg_frame_rate,r_frame_rate",
                    "-of", "json",
                    inputPath
                ],
                cancellationToken).ConfigureAwait(false);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(stdout);
            JsonElement root = doc.RootElement;

            double duration = 0;
            if (root.TryGetProperty("format", out JsonElement formatEl) &&
                formatEl.TryGetProperty("duration", out JsonElement durEl) &&
                durEl.ValueKind == JsonValueKind.String &&
                double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDur))
            {
                duration = parsedDur;
            }

            int width = 0;
            int height = 0;
            double fps = 0;
            bool hasAudio = false;

            if (root.TryGetProperty("streams", out JsonElement streamsEl) &&
                streamsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement stream in streamsEl.EnumerateArray())
                {
                    string? codecType = stream.TryGetProperty("codec_type", out JsonElement ctEl)
                        ? ctEl.GetString()
                        : null;

                    if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && width == 0)
                    {
                        if (stream.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int w))
                        {
                            width = w;
                        }

                        if (stream.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int h))
                        {
                            height = h;
                        }

                        string? avgRate = stream.TryGetProperty("avg_frame_rate", out JsonElement avgEl)
                            ? avgEl.GetString()
                            : null;
                        string? rRate = stream.TryGetProperty("r_frame_rate", out JsonElement rEl)
                            ? rEl.GetString()
                            : null;

                        fps = ParseFrameRateFraction(avgRate);
                        if (fps <= 0)
                        {
                            fps = ParseFrameRateFraction(rRate);
                        }
                    }
                    else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAudio = true;
                    }
                }
            }

            if (duration <= 0.05)
            {
                return null;
            }

            return new MediaProbeInfo(
                DurationSeconds: duration,
                Width: width,
                Height: height,
                Fps: fps > 0 ? fps : 30.0,
                HasAudio: hasAudio);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<MediaProbeInfo> ProbeWithFfmpegAsync(
        string ffmpegPath,
        string inputPath,
        CancellationToken cancellationToken)
    {
        (_, _, string stderr) = await RunSimpleProcessAsync(
            ffmpegPath,
            ["-hide_banner", "-i", inputPath],
            cancellationToken).ConfigureAwait(false);

        double duration = 0;
        Match durMatch = DurationRegex.Match(stderr);
        if (durMatch.Success &&
            int.TryParse(durMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours) &&
            int.TryParse(durMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) &&
            double.TryParse(durMatch.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            duration = (hours * 3600.0) + (minutes * 60.0) + seconds;
        }

        if (duration <= 0.05)
        {
            throw new InvalidOperationException("No se pudo leer la duración del clip.");
        }

        int width = 0;
        int height = 0;
        double fps = 0;

        Match videoMatch = VideoStreamLineRegex.Match(stderr);
        if (videoMatch.Success)
        {
            string videoDetails = videoMatch.Groups[1].Value;
            Match dimMatch = DimensionsRegex.Match(videoDetails);
            if (dimMatch.Success)
            {
                _ = int.TryParse(dimMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out width);
                _ = int.TryParse(dimMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
            }

            Match fpsMatch = FpsRegex.Match(videoDetails);
            if (fpsMatch.Success)
            {
                _ = double.TryParse(fpsMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);
            }
        }

        bool hasAudio = AudioStreamLineRegex.IsMatch(stderr);

        return new MediaProbeInfo(
            DurationSeconds: duration,
            Width: width,
            Height: height,
            Fps: fps > 0 ? fps : 30.0,
            HasAudio: hasAudio);
    }

    private static double ParseFrameRateFraction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        string[] parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0)
        {
            double val = num / den;
            return val is > 0 and < 1000 ? val : 0;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) &&
            direct is > 0 and < 1000)
        {
            return direct;
        }

        return 0;
    }

    private static async Task EncodeAttemptAsync(
        string ffmpegPath,
        VideoEncoderBackend backend,
        string inputPath,
        string tempOutputPath,
        string passLogBase,
        double durationSeconds,
        DiscordCompressionPlan plan,
        bool isRetry,
        IProgress<DiscordCompressionProgress>? progress,
        CancellationToken cancellationToken)
    {
        string videoFilter = BuildVideoFilter(plan);
        string vBitrate = $"{plan.VideoBitrateKbps.ToString(CultureInfo.InvariantCulture)}k";

        if (backend == VideoEncoderBackend.LibX264)
        {
            string maxRate = $"{((int)Math.Ceiling(plan.VideoBitrateKbps * 1.5)).ToString(CultureInfo.InvariantCulture)}k";
            string bufSize = $"{(plan.VideoBitrateKbps * 2).ToString(CultureInfo.InvariantCulture)}k";

            List<string> pass1Args =
            [
                "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1", "-nostats",
                "-i", inputPath,
                "-vf", videoFilter,
                "-c:v", "libx264",
                "-preset", "veryfast",
                "-b:v", vBitrate,
                "-pass", "1",
                "-passlogfile", passLogBase,
                "-pix_fmt", "yuv420p",
                "-an",
                "-f", "mp4",
                "NUL"
            ];

            string pass1Label = isRetry ? "Reajustando análisis..." : "Analizando video...";
            await RunFfmpegWithProgressAsync(
                ffmpegPath,
                pass1Args,
                durationSeconds,
                startPercent: 0,
                endPercent: 30,
                statusText: pass1Label,
                progress,
                cancellationToken).ConfigureAwait(false);

            List<string> pass2Args =
            [
                "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1", "-nostats",
                "-i", inputPath,
                "-vf", videoFilter,
                "-c:v", "libx264",
                "-preset", "veryfast",
                "-b:v", vBitrate,
                "-maxrate", maxRate,
                "-bufsize", bufSize,
                "-pass", "2",
                "-passlogfile", passLogBase,
                "-pix_fmt", "yuv420p"
            ];

            AppendAudioArgs(pass2Args, plan);
            pass2Args.Add("-movflags");
            pass2Args.Add("+faststart");
            pass2Args.Add(tempOutputPath);

            string pass2Label = isRetry ? "Ajustando tamaño final..." : "Comprimiendo...";
            await RunFfmpegWithProgressAsync(
                ffmpegPath,
                pass2Args,
                durationSeconds,
                startPercent: 30,
                endPercent: 98,
                statusText: pass2Label,
                progress,
                cancellationToken).ConfigureAwait(false);

            return;
        }

        string codecName = backend == VideoEncoderBackend.H264MediaFoundation
            ? "h264_mf"
            : "libopenh264";
        string singleMaxRate = $"{((int)Math.Ceiling(plan.VideoBitrateKbps * 1.15)).ToString(CultureInfo.InvariantCulture)}k";

        List<string> args =
        [
            "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1", "-nostats",
            "-i", inputPath,
            "-vf", videoFilter,
            "-c:v", codecName,
            "-b:v", vBitrate,
            "-maxrate", singleMaxRate
        ];

        if (backend == VideoEncoderBackend.H264MediaFoundation)
        {
            args.Add("-bufsize");
            args.Add(vBitrate);
        }

        args.Add("-pix_fmt");
        args.Add("yuv420p");
        AppendAudioArgs(args, plan);
        args.Add("-movflags");
        args.Add("+faststart");
        args.Add(tempOutputPath);

        string singleLabel = isRetry ? "Ajustando tamaño final..." : "Comprimiendo...";
        await RunFfmpegWithProgressAsync(
            ffmpegPath,
            args,
            durationSeconds,
            startPercent: 0,
            endPercent: 98,
            statusText: singleLabel,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    private static string BuildVideoFilter(DiscordCompressionPlan plan)
    {
        string scaleFilter = plan.TargetHeight.HasValue
            ? $"scale=-2:{plan.TargetHeight.Value.ToString(CultureInfo.InvariantCulture)}"
            : "scale=trunc(iw/2)*2:trunc(ih/2)*2";

        if (plan.TargetFps.HasValue)
        {
            return $"{scaleFilter},fps={plan.TargetFps.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        return scaleFilter;
    }

    private static void AppendAudioArgs(List<string> args, DiscordCompressionPlan plan)
    {
        if (plan.HasAudio && plan.AudioBitrateKbps > 0)
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add($"{plan.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture)}k");
            args.Add("-ac");
            args.Add(plan.AudioChannels.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            args.Add("-an");
        }
    }

    private static async Task RunFfmpegWithProgressAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        double durationSeconds,
        double startPercent,
        double endPercent,
        string statusText,
        IProgress<DiscordCompressionProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new DiscordCompressionProgress(startPercent, statusText));

        using var process = CreateProcess(ffmpegPath, arguments);
        if (!process.Start())
        {
            throw new InvalidOperationException("No se pudo iniciar ffmpeg.exe.");
        }

        using CancellationTokenRegistration killRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignorar si el proceso ya finalizó.
            }
        });

        var stderrBuilder = new StringBuilder();
        Task stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (stderrBuilder.Length < 8192)
                {
                    stderrBuilder.AppendLine(line);
                }
            }
        }, CancellationToken.None);

        Task stdoutTask = Task.Run(async () =>
        {
            double safeDuration = Math.Max(0.5, durationSeconds);
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (TryParseProgressTimeSeconds(line, out double outSeconds))
                {
                    double fraction = Math.Clamp(outSeconds / safeDuration, 0.0, 1.0);
                    double pct = startPercent + ((endPercent - startPercent) * fraction);
                    progress?.Report(new DiscordCompressionProgress(pct, $"{statusText} {Math.Round(pct):0}%"));
                }
                else if (string.Equals(line.Trim(), "progress=end", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(new DiscordCompressionProgress(endPercent, $"{statusText} {Math.Round(endPercent):0}%"));
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignorar al cancelar.
            }

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            string err = stderrBuilder.ToString().Trim();
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(err)
                    ? $"FFmpeg finalizó con código {process.ExitCode}."
                    : err);
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunSimpleProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var process = CreateProcess(fileName, arguments);
        if (!process.Start())
        {
            throw new InvalidOperationException($"No se pudo iniciar {Path.GetFileName(fileName)}.");
        }

        using CancellationTokenRegistration killRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignorar si ya salió.
            }
        });

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignorar al cancelar.
            }

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, stdout, stderr);
    }

    private static Process CreateProcess(string fileName, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = global::System.Text.Encoding.UTF8,
            StandardErrorEncoding = global::System.Text.Encoding.UTF8
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        return new Process { StartInfo = psi };
    }

    private static bool TryParseProgressTimeSeconds(string line, out double seconds)
    {
        seconds = 0;
        int eqIndex = line.IndexOf('=');
        if (eqIndex <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> key = line.AsSpan(0, eqIndex).Trim();
        ReadOnlySpan<char> val = line.AsSpan(eqIndex + 1).Trim();

        if (val.IsEmpty || val.Equals("N/A", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (key.Equals("out_time", StringComparison.OrdinalIgnoreCase))
        {
            if (TimeSpan.TryParse(val, CultureInfo.InvariantCulture, out TimeSpan ts))
            {
                seconds = Math.Max(0, ts.TotalSeconds);
                return true;
            }

            return false;
        }

        if (key.Equals("out_time_us", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("out_time_ms", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long micros) && micros >= 0)
            {
                seconds = micros / 1_000_000.0;
                return true;
            }
        }

        return false;
    }

    private static string BuildOutputPath(string inputPath, double targetMb)
    {
        string directory = Path.GetDirectoryName(inputPath) ?? Environment.CurrentDirectory;
        string rawStem = Path.GetFileNameWithoutExtension(inputPath);
        string cleanStem = DiscordSuffixRegex.Replace(rawStem, string.Empty);
        if (string.IsNullOrWhiteSpace(cleanStem))
        {
            cleanStem = rawStem;
        }

        string sizeTag = targetMb >= 1000.0
            ? "1GB"
            : $"{targetMb.ToString("0.#", CultureInfo.InvariantCulture)}MB";
        string baseName = $"{cleanStem}_comprimido_{sizeTag}";
        string candidate = Path.Combine(directory, $"{baseName}.mp4");

        int suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName}_{suffix}.mp4");
            suffix++;
        }

        return candidate;
    }

    private static void CleanupPassLogs(string passLogBase)
    {
        try
        {
            string? dir = Path.GetDirectoryName(passLogBase);
            string prefix = Path.GetFileName(passLogBase);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(prefix) || !Directory.Exists(dir))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(dir, $"{prefix}*"))
            {
                TryDeleteFile(file);
            }
        }
        catch
        {
            // Ignorar limpieza de archivos temporales de análisis.
        }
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

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", kb);
        double mb = kb / 1024.0;
        if (mb < 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", mb);
        double gb = mb / 1024.0;
        return string.Format(CultureInfo.InvariantCulture, "{0:0.00} GB", gb);
    }
}
