using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.PostProcessing;
using MaiTape.Core.State;
using MaiTape.Core.System;
using MaiTape.UI.Services;
using Microsoft.Win32;

namespace MaiTape.UI.ViewModels;

public sealed record OptionItem<T>(string Label, T Value);

public sealed record CompressionTargetOption(
    string Label,
    double Value,
    bool ShowDiscordBadge = false,
    string? BadgeText = null);

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly ConfigService _configService;
    private readonly RecorderCoordinator _coordinator;
    private readonly ActiveWindowTracker _windowTracker;
    private readonly ClipsLibraryService _clipsService;
    private readonly OverlayToastService _overlayToastService;
    private readonly DiscordCompressor _discordCompressor;
    private readonly UpdateService _updateService;
    private readonly Action _requestAppShutdown;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _displayChangeDebounceTimer;
    private readonly SemaphoreSlim _compressionGate = new(1, 1);

    private CancellationTokenSource? _compressionCts;
    private CancellationTokenSource? _ffmpegSearchCts;
    private CancellationTokenSource? _ffmpegInstallCts;
    private CancellationTokenSource? _updateCts;
    private readonly FfmpegInstaller _ffmpegInstaller = new();
    private string? _activeCompressionPath;
    private string? _pendingAutoCompressPath;
    private bool _isActiveCompressionAutomatic;
    private double _activeCompressionProgress;
    private string? _activeCompressionStatus;
    private bool _isCompressingAny;
    private bool _isSearchingFfmpeg;
    private bool _isInstallingFfmpeg;
    private double _ffmpegInstallProgress;
    private string? _ffmpegInstallStatusText;
    private string? _ffmpegResolvedPath;
    private UpdateInfo? _availableUpdate;
    private bool _isCheckingUpdates;
    private bool _isDownloadingUpdate;
    private double _updateProgress;
    private string? _updateProgressText;
    private string _updateStatusText = "Aún no se comprobaron actualizaciones.";
    private bool _disposed;

    private int _selectedSectionIndex;
    private RecorderSnapshot _snapshot;
    private string _elapsedText = "00:00";
    private string _foregroundWindowLabel = "Detectando ventana...";
    private string? _statusBannerMessage;
    private bool _statusBannerIsError;
    private MonitorInfo? _selectedMonitor;
    private WindowInfo? _selectedWindow;
    private bool _replayNeedsReload;

    private string? _saveReplayConflict;
    private string? _fullscreenConflict;
    private string? _activeWindowConflict;
    private string? _selectedWindowConflict;
    private string? _overlayConflict;

    public ObservableCollection<MonitorInfo> Monitors { get; } = new();
    public ObservableCollection<WindowInfo> OpenWindows { get; } = new();
    public ObservableCollection<ClipItem> Clips { get; } = new();

    public IReadOnlyList<OptionItem<int>> FpsOptions { get; } =
    [
        new("30 FPS", 30),
        new("60 FPS", 60),
        new("90 FPS", 90),
        new("120 FPS", 120)
    ];

    public IReadOnlyList<OptionItem<ResolutionScale>> ResolutionOptions { get; } =
    [
        new("Original de pantalla", ResolutionScale.Native),
        new("1080p (Full HD)", ResolutionScale.P1080),
        new("720p (HD)", ResolutionScale.P720),
        new("480p", ResolutionScale.P480)
    ];

    public IReadOnlyList<OptionItem<RateControlMode>> RateControlOptions { get; } =
    [
        new("Automático (recomendado)", RateControlMode.Vbr),
        new("Peso constante", RateControlMode.Cbr),
        new("Priorizar nitidez", RateControlMode.Quality)
    ];

    public IReadOnlyList<OptionItem<EncoderPreference>> EncoderOptions { get; } =
    [
        new("Automático (recomendado)", EncoderPreference.Auto),
        new("Tarjeta gráfica (GPU · más liviano)", EncoderPreference.Hardware),
        new("Procesador (CPU · compatibilidad)", EncoderPreference.Software)
    ];

    public IReadOnlyList<OptionItem<OverlayCorner>> OverlayCornerOptions { get; } =
    [
        new("Inferior derecha", OverlayCorner.BottomRight),
        new("Superior derecha", OverlayCorner.TopRight),
        new("Inferior izquierda", OverlayCorner.BottomLeft),
        new("Superior izquierda", OverlayCorner.TopLeft)
    ];

    public IReadOnlyList<OptionItem<int>> AudioBitrateOptions { get; } =
    [
        new("96 kbps (básica)", 96),
        new("128 kbps (estándar)", 128),
        new("192 kbps (alta)", 192),
        new("256 kbps (máxima)", 256)
    ];

    public IReadOnlyList<CompressionTargetOption> DiscordTargetOptions { get; } =
    [
        new("10 MB", 10.0),
        new("20 MB", 20.0, ShowDiscordBadge: true, BadgeText: "Gratis"),
        new("25 MB", 25.0),
        new("50 MB", 50.0, ShowDiscordBadge: true, BadgeText: "Nitro Basic"),
        new("100 MB", 100.0),
        new("1 GB", 1000.0, ShowDiscordBadge: true, BadgeText: "Nitro")
    ];

    public IReadOnlyList<OptionItem<int>> DiscordAutoCompressMaxDurationOptions { get; } =
    [
        new("30 segundos", 30),
        new("1 minuto", 60),
        new("2 minutos (recomendado)", 120),
        new("3 minutos", 180),
        new("5 minutos", 300),
        new("10 minutos", 600),
        new("Sin límite", 0)
    ];

    public IReadOnlyList<OptionItem<SoundPack>> SoundPackOptions { get; } =
    [
        new("Clásico", SoundPack.Classic),
        new("Suave", SoundPack.Soft),
        new("Minimal", SoundPack.Minimal),
        new("Cristal", SoundPack.Crystal)
    ];

    public RelayCommand ToggleReplayCommand { get; }
    public RelayCommand SaveReplayCommand { get; }
    public RelayCommand OpenOverlayCommand { get; }
    public RelayCommand ToggleFullscreenCommand { get; }
    public RelayCommand ToggleActiveWindowCommand { get; }
    public RelayCommand ToggleSelectedWindowCommand { get; }
    public RelayCommand StopRecordingCommand { get; }
    public RelayCommand RefreshWindowsCommand { get; }
    public RelayCommand RefreshMonitorsCommand { get; }
    public RelayCommand RefreshClipsCommand { get; }
    public RelayCommand OpenClipsFolderCommand { get; }
    public RelayCommand BrowseOutputFolderCommand { get; }
    public RelayCommand OpenClipCommand { get; }
    public RelayCommand RevealClipCommand { get; }
    public RelayCommand CopyClipCommand { get; }
    public RelayCommand CompressClipForDiscordCommand { get; }
    public RelayCommand CancelCompressionCommand { get; }
    public RelayCommand DeleteClipCommand { get; }
    public RelayCommand DismissBannerCommand { get; }
    public RelayCommand TestOverlayCommand { get; }
    public RelayCommand TestSoundCommand { get; }
    public RelayCommand ResetHotkeysCommand { get; }
    public RelayCommand BrowseFfmpegCommand { get; }
    public RelayCommand ResetFfmpegPathCommand { get; }
    public RelayCommand SearchFfmpegCommand { get; }
    public RelayCommand InstallFfmpegCommand { get; }
    public RelayCommand CancelFfmpegInstallCommand { get; }
    public RelayCommand CheckForUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand CancelUpdateCommand { get; }
    public RelayCommand OpenReleasesPageCommand { get; }

    public MainViewModel(
        ConfigService configService,
        RecorderCoordinator coordinator,
        ActiveWindowTracker windowTracker,
        ClipsLibraryService clipsService,
        OverlayToastService overlayToastService,
        DiscordCompressor discordCompressor,
        UpdateService updateService,
        Action requestAppShutdown)
    {
        _configService = configService;
        _coordinator = coordinator;
        _windowTracker = windowTracker;
        _clipsService = clipsService;
        _overlayToastService = overlayToastService;
        _discordCompressor = discordCompressor;
        _updateService = updateService;
        _requestAppShutdown = requestAppShutdown;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _snapshot = coordinator.CurrentSnapshot;

        _elapsedTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _elapsedTimer.Tick += (_, _) => UpdateElapsedText();

        _saveDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            _configService.Save();
            if (_replayNeedsReload)
            {
                _replayNeedsReload = false;
                if (IsReplayArmed && !IsRecording)
                {
                    _ = _coordinator.RefreshReplayBufferIfArmedAsync();
                }
            }
        };

        _displayChangeDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _displayChangeDebounceTimer.Tick += (_, _) =>
        {
            _displayChangeDebounceTimer.Stop();
            if (_disposed)
            {
                return;
            }

            RefreshMonitors();
            _ = _coordinator.HandleDisplayOrSessionChangedAsync();
        };

        ToggleReplayCommand = new RelayCommand(async () => await _coordinator.SetReplayBufferAsync(!IsReplayArmed));
        SaveReplayCommand = new RelayCommand(async () => await _coordinator.SaveReplayClipAsync(), () => IsReplayArmed && !IsRecording);
        OpenOverlayCommand = new RelayCommand(() => _coordinator.RequestToggleOverlay());
        ToggleFullscreenCommand = new RelayCommand(async () => await _coordinator.ToggleFullscreenAsync());
        ToggleActiveWindowCommand = new RelayCommand(async () => await _coordinator.ToggleActiveWindowAsync());
        ToggleSelectedWindowCommand = new RelayCommand(
            async () => await _coordinator.ToggleSelectedWindowAsync(),
            () => SelectedWindow is not null || IsRecordingSelectedWindow);
        StopRecordingCommand = new RelayCommand(async () => await _coordinator.StopActiveRecordingAsync(), () => IsRecording);

        RefreshWindowsCommand = new RelayCommand(RefreshOpenWindows);
        RefreshMonitorsCommand = new RelayCommand(RefreshMonitors);
        RefreshClipsCommand = new RelayCommand(RefreshClips);
        OpenClipsFolderCommand = new RelayCommand(() => ClipsLibraryService.OpenFolder(OutputDirectory));
        BrowseOutputFolderCommand = new RelayCommand(BrowseOutputFolder);

        OpenClipCommand = new RelayCommand(param =>
        {
            if (param is ClipItem clip) ClipsLibraryService.OpenClip(clip);
        });
        RevealClipCommand = new RelayCommand(param =>
        {
            if (param is ClipItem clip) ClipsLibraryService.RevealInExplorer(clip);
        });
        CopyClipCommand = new RelayCommand(param =>
        {
            if (param is ClipItem clip)
            {
                bool ok = ClipsLibraryService.CopyClipToClipboard(clip);
                SetBanner(
                    ok ? $"Clip \"{clip.FileName}\" copiado al portapapeles." : "No se pudo copiar el archivo al portapapeles.",
                    !ok);
            }
        });
        CompressClipForDiscordCommand = new RelayCommand(
            param =>
            {
                if (param is ClipItem clip && !IsCompressingAny)
                {
                    _ = CompressPathAsync(clip.FilePath, isAutomatic: false);
                }
            },
            param => param is ClipItem && !IsCompressingAny);
        CancelCompressionCommand = new RelayCommand(
            () => _compressionCts?.Cancel(),
            () => IsCompressingAny);
        DeleteClipCommand = new RelayCommand(param =>
        {
            if (param is ClipItem clip && !clip.IsCompressing)
            {
                if (ClipsLibraryService.DeleteClip(clip))
                {
                    Clips.Remove(clip);
                    OnPropertyChanged(nameof(HasClips));
                    OnPropertyChanged(nameof(HasNoClips));
                }
                else
                {
                    SetBanner("No se pudo eliminar el clip porque está en uso por otro programa.", isError: true);
                }
            }
        });
        DismissBannerCommand = new RelayCommand(() => StatusBannerMessage = null);
        TestOverlayCommand = new RelayCommand(ShowTestOverlay);
        TestSoundCommand = new RelayCommand(
            () => SoundFeedbackService.Play(SoundCue.ClipSaved, NotificationSoundPack),
            () => PlayFeedbackSounds);
        ResetHotkeysCommand = new RelayCommand(ResetDefaultHotkeys);
        BrowseFfmpegCommand = new RelayCommand(BrowseFfmpegExecutable, () => CanSearchFfmpeg);
        ResetFfmpegPathCommand = new RelayCommand(() => FfmpegPath = null, () => CanSearchFfmpeg);
        SearchFfmpegCommand = new RelayCommand(
            () => _ = SearchFfmpegAsync(isAutomaticFirstRun: false),
            () => CanSearchFfmpeg);
        InstallFfmpegCommand = new RelayCommand(
            () => _ = InstallFfmpegAsync(),
            () => CanSearchFfmpeg);
        CancelFfmpegInstallCommand = new RelayCommand(
            () => _ffmpegInstallCts?.Cancel(),
            () => IsInstallingFfmpeg);
        CheckForUpdatesCommand = new RelayCommand(
            () => _ = CheckForUpdatesAsync(isAutomatic: false),
            () => CanCheckUpdates);
        InstallUpdateCommand = new RelayCommand(
            () => _ = InstallUpdateAsync(),
            () => CanInstallUpdate);
        CancelUpdateCommand = new RelayCommand(
            () => _updateCts?.Cancel(),
            () => IsDownloadingUpdate);
        OpenReleasesPageCommand = new RelayCommand(
            () => UpdateService.OpenReleasesPage(_availableUpdate?.ReleaseUrl));

        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _coordinator.NotificationRequested += OnNotificationRequested;
        _coordinator.HotkeyConflictsChanged += OnHotkeyConflictsChanged;
        _coordinator.ClipSaved += OnCoordinatorClipSaved;
        _windowTracker.ForegroundWindowChanged += OnForegroundWindowChanged;
        SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSystemSessionSwitch;
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

        RefreshMonitors();
        RefreshOpenWindows();
        RefreshClips();
        RefreshFfmpegStatus();
        UpdateForegroundLabel(_windowTracker.CurrentForegroundWindow);
        _replayNeedsReload = false;

        if (!IsFfmpegAvailable && !_configService.Current.Discord.InitialFfmpegSearchCompleted)
        {
            _ = SearchFfmpegAsync(isAutomaticFirstRun: true);
        }
        else if (IsFfmpegAvailable && !_configService.Current.Discord.InitialFfmpegSearchCompleted)
        {
            _configService.Current.Discord.InitialFfmpegSearchCompleted = true;
        }

        UpdateService.CleanupStaleUpdateFiles();
        if (CheckForUpdatesOnStartup)
        {
            _ = ScheduleStartupUpdateCheckAsync();
        }
    }

    public int SelectedSectionIndex
    {
        get => _selectedSectionIndex;
        set
        {
            if (SetProperty(ref _selectedSectionIndex, value) && value == 1)
            {
                RefreshClips();
            }
        }
    }

    public string AppVersionText
    {
        get
        {
            Version? version = typeof(MainViewModel).Assembly.GetName().Version;
            return version is null
                ? "v1.2.0"
                : $"v{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        }
    }

    // Estado en vivo
    public bool IsRecording => _snapshot.Mode != RecorderMode.Idle;
    public bool IsReplayArmed => _snapshot.IsReplayArmed;
    public bool IsRecordingFullscreen => _snapshot.Mode == RecorderMode.RecordingFullscreen;
    public bool IsRecordingActiveWindow => _snapshot.Mode == RecorderMode.RecordingActiveWindow;
    public bool IsRecordingSelectedWindow => _snapshot.Mode == RecorderMode.RecordingSelectedWindow;
    public bool IsPhase1Stub => !_snapshot.IsEngineImplemented;

    public string StatusBadgeText => _snapshot.TrayStatus switch
    {
        TrayStatus.Recording => "GRABANDO",
        TrayStatus.ReplayArmed => "CLIP LISTO",
        _ => "EN ESPERA"
    };

    public string ActiveTargetLabel => _snapshot.TargetLabel;

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value);
    }

    public string ForegroundWindowLabel
    {
        get => _foregroundWindowLabel;
        private set => SetProperty(ref _foregroundWindowLabel, value);
    }

    public string? StatusBannerMessage
    {
        get => _statusBannerMessage;
        private set
        {
            if (SetProperty(ref _statusBannerMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusBanner));
            }
        }
    }

    public bool StatusBannerIsError
    {
        get => _statusBannerIsError;
        private set => SetProperty(ref _statusBannerIsError, value);
    }

    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(StatusBannerMessage);

    public string FullscreenButtonText => IsRecordingFullscreen ? "Detener pantalla" : "Grabar pantalla";
    public string ActiveWindowButtonText => IsRecordingActiveWindow ? "Detener ventana actual" : "Grabar ventana actual";
    public string SelectedWindowButtonText => IsRecordingSelectedWindow ? "Detener ventana elegida" : "Grabar ventana elegida";

    public MonitorInfo? SelectedMonitor
    {
        get => _selectedMonitor;
        set
        {
            if (SetProperty(ref _selectedMonitor, value))
            {
                _coordinator.SelectedMonitor = value;
                if (value is not null && _configService.Current.PreferredMonitorDeviceName != value.DeviceName)
                {
                    _configService.Current.PreferredMonitorDeviceName = value.DeviceName;
                    _replayNeedsReload = true;
                    ScheduleConfigSave();
                }
            }
        }
    }

    public WindowInfo? SelectedWindow
    {
        get => _selectedWindow;
        set
        {
            if (SetProperty(ref _selectedWindow, value))
            {
                _coordinator.SelectedWindow = value;
                ToggleSelectedWindowCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasClips => Clips.Count > 0;
    public bool HasNoClips => Clips.Count == 0;

    // Configuración de video
    public int VideoFps
    {
        get => _configService.Current.Video.Fps;
        set
        {
            if (_configService.Current.Video.Fps != value)
            {
                _configService.Current.Video.Fps = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public ResolutionScale VideoResolutionScale
    {
        get => _configService.Current.Video.ResolutionScale;
        set
        {
            if (_configService.Current.Video.ResolutionScale != value)
            {
                _configService.Current.Video.ResolutionScale = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public RateControlMode VideoRateControl
    {
        get => _configService.Current.Video.RateControl;
        set
        {
            if (_configService.Current.Video.RateControl != value)
            {
                _configService.Current.Video.RateControl = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UsesBitrateSlider));
                OnPropertyChanged(nameof(UsesQualitySlider));
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public bool UsesBitrateSlider => VideoRateControl != RateControlMode.Quality;
    public bool UsesQualitySlider => VideoRateControl == RateControlMode.Quality;

    public int VideoBitrateKbps
    {
        get => _configService.Current.Video.BitrateKbps;
        set
        {
            if (_configService.Current.Video.BitrateKbps != value)
            {
                _configService.Current.Video.BitrateKbps = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(VideoBitrateDisplay));
                OnPropertyChanged(nameof(ReplayMemoryEstimateText));
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public string VideoBitrateDisplay
    {
        get
        {
            string tier = VideoBitrateKbps switch
            {
                < 6000 => "Básica",
                < 12000 => "Media",
                < 22000 => "Alta",
                _ => "Muy alta"
            };
            return $"{VideoBitrateKbps / 1000.0:0.0} Mbps · {tier}";
        }
    }

    public int VideoQualityLevel
    {
        get => _configService.Current.Video.QualityLevel;
        set
        {
            if (_configService.Current.Video.QualityLevel != value)
            {
                _configService.Current.Video.QualityLevel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(VideoQualityDisplay));
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public string VideoQualityDisplay => $"{VideoQualityLevel} / 100";

    public EncoderPreference VideoEncoder
    {
        get => _configService.Current.Video.Encoder;
        set
        {
            if (_configService.Current.Video.Encoder != value)
            {
                _configService.Current.Video.Encoder = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public bool CaptureCursor
    {
        get => _configService.Current.Video.CaptureCursor;
        set
        {
            if (_configService.Current.Video.CaptureCursor != value)
            {
                _configService.Current.Video.CaptureCursor = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    // Replay Buffer
    public int ReplayDurationSeconds
    {
        get => _configService.Current.ReplayBuffer.DurationSeconds;
        set
        {
            if (_configService.Current.ReplayBuffer.DurationSeconds != value)
            {
                _configService.Current.ReplayBuffer.DurationSeconds = value;
                _coordinator.UpdateReplayBufferDuration(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ReplayDurationDisplay));
                OnPropertyChanged(nameof(ReplayMemoryEstimateText));
                ScheduleConfigSave();
            }
        }
    }

    public string ReplayDurationDisplay => $"{ReplayDurationSeconds} segundos";

    public string ReplayMemoryEstimateText =>
        $"~{_configService.Current.ReplayBuffer.EstimateMemoryMegabytes(VideoBitrateKbps, AudioBitrateKbps):0.0} MB en RAM";

    // Audio
    public bool CaptureSystemAudio
    {
        get => _configService.Current.Audio.CaptureSystemAudio;
        set
        {
            if (_configService.Current.Audio.CaptureSystemAudio != value)
            {
                _configService.Current.Audio.CaptureSystemAudio = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public int SystemAudioVolumePercent
    {
        get => (int)Math.Round(_configService.Current.Audio.SystemAudioVolume * 100);
        set
        {
            double normalized = Math.Clamp(value / 100.0, 0.0, 2.0);
            if (Math.Abs(_configService.Current.Audio.SystemAudioVolume - normalized) > 0.001)
            {
                _configService.Current.Audio.SystemAudioVolume = normalized;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public bool CaptureMicrophone
    {
        get => _configService.Current.Audio.CaptureMicrophone;
        set
        {
            if (_configService.Current.Audio.CaptureMicrophone != value)
            {
                _configService.Current.Audio.CaptureMicrophone = value;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public int MicrophoneVolumePercent
    {
        get => (int)Math.Round(_configService.Current.Audio.MicrophoneVolume * 100);
        set
        {
            double normalized = Math.Clamp(value / 100.0, 0.0, 2.0);
            if (Math.Abs(_configService.Current.Audio.MicrophoneVolume - normalized) > 0.001)
            {
                _configService.Current.Audio.MicrophoneVolume = normalized;
                OnPropertyChanged();
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    public int AudioBitrateKbps
    {
        get => _configService.Current.Audio.AudioBitrateKbps;
        set
        {
            if (_configService.Current.Audio.AudioBitrateKbps != value)
            {
                _configService.Current.Audio.AudioBitrateKbps = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ReplayMemoryEstimateText));
                _replayNeedsReload = true;
                ScheduleConfigSave();
            }
        }
    }

    // Discord
    public double DiscordTargetSizeMb
    {
        get => _configService.Current.Discord.TargetSizeMb;
        set
        {
            if (Math.Abs(_configService.Current.Discord.TargetSizeMb - value) > 0.01)
            {
                _configService.Current.Discord.TargetSizeMb = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DiscordCompressToolTip));
                ScheduleConfigSave();
            }
        }
    }

    public string DiscordCompressToolTip =>
        $"Comprimir por debajo de {FormatTargetSizeLabel(DiscordTargetSizeMb)}";

    private static string FormatTargetSizeLabel(double targetMb)
        => targetMb >= 1000.0 ? "1 GB" : $"{targetMb:0.#} MB";

    public bool IsCompressingAny
    {
        get => _isCompressingAny;
        private set
        {
            if (SetProperty(ref _isCompressingAny, value))
            {
                OnPropertyChanged(nameof(CanStartCompression));
                CompressClipForDiscordCommand.RaiseCanExecuteChanged();
                CancelCompressionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanStartCompression => !IsCompressingAny;

    public string? FfmpegPath
    {
        get => _configService.Current.Discord.FfmpegPath;
        set
        {
            string? normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (!string.Equals(_configService.Current.Discord.FfmpegPath, normalized, StringComparison.Ordinal))
            {
                _configService.Current.Discord.FfmpegPath = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCustomFfmpegPath));
                _configService.Save();
                RefreshFfmpegStatus();
            }
        }
    }

    public bool HasCustomFfmpegPath => !string.IsNullOrWhiteSpace(FfmpegPath);
    public string? FfmpegResolvedPath => _ffmpegResolvedPath;
    public bool IsFfmpegAvailable => !string.IsNullOrWhiteSpace(_ffmpegResolvedPath);

    public bool IsSearchingFfmpeg
    {
        get => _isSearchingFfmpeg;
        private set
        {
            if (SetProperty(ref _isSearchingFfmpeg, value))
            {
                OnPropertyChanged(nameof(CanSearchFfmpeg));
                OnPropertyChanged(nameof(SearchFfmpegButtonText));
                OnPropertyChanged(nameof(FfmpegStatusText));
                OnPropertyChanged(nameof(ShowInstallFfmpegButton));
                SearchFfmpegCommand.RaiseCanExecuteChanged();
                BrowseFfmpegCommand.RaiseCanExecuteChanged();
                ResetFfmpegPathCommand.RaiseCanExecuteChanged();
                InstallFfmpegCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsInstallingFfmpeg
    {
        get => _isInstallingFfmpeg;
        private set
        {
            if (SetProperty(ref _isInstallingFfmpeg, value))
            {
                OnPropertyChanged(nameof(CanSearchFfmpeg));
                OnPropertyChanged(nameof(FfmpegStatusText));
                OnPropertyChanged(nameof(ShowInstallFfmpegButton));
                SearchFfmpegCommand.RaiseCanExecuteChanged();
                BrowseFfmpegCommand.RaiseCanExecuteChanged();
                ResetFfmpegPathCommand.RaiseCanExecuteChanged();
                InstallFfmpegCommand.RaiseCanExecuteChanged();
                CancelFfmpegInstallCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public double FfmpegInstallProgress
    {
        get => _ffmpegInstallProgress;
        private set => SetProperty(ref _ffmpegInstallProgress, value);
    }

    public string? FfmpegInstallStatusText
    {
        get => _ffmpegInstallStatusText;
        private set => SetProperty(ref _ffmpegInstallStatusText, value);
    }

    public bool ShowInstallFfmpegButton => !IsFfmpegAvailable && !IsInstallingFfmpeg;
    public bool CanSearchFfmpeg => !IsSearchingFfmpeg && !IsInstallingFfmpeg;
    public string SearchFfmpegButtonText => IsSearchingFfmpeg ? "Buscando..." : "Buscar";

    public string FfmpegStatusText
    {
        get
        {
            if (IsInstallingFfmpeg)
            {
                return FfmpegInstallStatusText ?? "Instalando FFmpeg...";
            }

            if (IsSearchingFfmpeg)
            {
                return "Buscando FFmpeg en el equipo...";
            }

            if (!IsFfmpegAvailable)
            {
                return "No encontrado. Instala FFmpeg o selecciona ffmpeg.exe manualmente.";
            }

            return $"Listo: {_ffmpegResolvedPath}";
        }
    }

    public bool DiscordAutoCompress
    {
        get => _configService.Current.Discord.AutoCompress;
        set
        {
            if (_configService.Current.Discord.AutoCompress != value)
            {
                _configService.Current.Discord.AutoCompress = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public int DiscordAutoCompressMaxDurationSeconds
    {
        get => _configService.Current.Discord.AutoCompressMaxDurationSeconds;
        set
        {
            if (_configService.Current.Discord.AutoCompressMaxDurationSeconds != value)
            {
                _configService.Current.Discord.AutoCompressMaxDurationSeconds = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool DiscordCopyToClipboard
    {
        get => _configService.Current.Discord.CopyToClipboard;
        set
        {
            if (_configService.Current.Discord.CopyToClipboard != value)
            {
                _configService.Current.Discord.CopyToClipboard = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    // Atajos
    public HotkeyBinding SaveReplayHotkey
    {
        get => _configService.Current.Hotkeys.SaveReplay;
        set
        {
            _configService.Current.Hotkeys.SaveReplay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SaveReplayBadgeText));
            SaveAndReloadHotkeys();
        }
    }

    public HotkeyBinding FullscreenHotkey
    {
        get => _configService.Current.Hotkeys.ToggleFullscreen;
        set
        {
            _configService.Current.Hotkeys.ToggleFullscreen = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FullscreenBadgeText));
            SaveAndReloadHotkeys();
        }
    }

    public HotkeyBinding ActiveWindowHotkey
    {
        get => _configService.Current.Hotkeys.ToggleActiveWindow;
        set
        {
            _configService.Current.Hotkeys.ToggleActiveWindow = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveWindowBadgeText));
            SaveAndReloadHotkeys();
        }
    }

    public HotkeyBinding SelectedWindowHotkey
    {
        get => _configService.Current.Hotkeys.ToggleSelectedWindow;
        set
        {
            _configService.Current.Hotkeys.ToggleSelectedWindow = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedWindowBadgeText));
            SaveAndReloadHotkeys();
        }
    }

    public HotkeyBinding OverlayHotkey
    {
        get => _configService.Current.Hotkeys.ToggleOverlay;
        set
        {
            _configService.Current.Hotkeys.ToggleOverlay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OverlayBadgeText));
            SaveAndReloadHotkeys();
        }
    }

    public string SaveReplayBadgeText => SaveReplayHotkey.DisplayText;
    public string FullscreenBadgeText => FullscreenHotkey.DisplayText;
    public string ActiveWindowBadgeText => ActiveWindowHotkey.DisplayText;
    public string SelectedWindowBadgeText => SelectedWindowHotkey.DisplayText;
    public string OverlayBadgeText => OverlayHotkey.DisplayText;

    public string? SaveReplayConflict
    {
        get => _saveReplayConflict;
        private set => SetProperty(ref _saveReplayConflict, value);
    }

    public string? FullscreenConflict
    {
        get => _fullscreenConflict;
        private set => SetProperty(ref _fullscreenConflict, value);
    }

    public string? ActiveWindowConflict
    {
        get => _activeWindowConflict;
        private set => SetProperty(ref _activeWindowConflict, value);
    }

    public string? SelectedWindowConflict
    {
        get => _selectedWindowConflict;
        private set => SetProperty(ref _selectedWindowConflict, value);
    }

    public string? OverlayConflict
    {
        get => _overlayConflict;
        private set => SetProperty(ref _overlayConflict, value);
    }

    // General
    public string OutputDirectory
    {
        get => _configService.Current.OutputDirectory;
        set
        {
            if (_configService.Current.OutputDirectory != value && !string.IsNullOrWhiteSpace(value))
            {
                _configService.Current.OutputDirectory = value;
                OnPropertyChanged();
                _configService.Save();
                RefreshClips();
            }
        }
    }

    public bool StartWithWindows
    {
        get => _configService.Current.StartWithWindows;
        set
        {
            if (_configService.Current.StartWithWindows != value)
            {
                _configService.Current.StartWithWindows = value;
                _ = StartupManager.SetStartWithWindows(value);
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _configService.Current.MinimizeToTrayOnClose;
        set
        {
            if (_configService.Current.MinimizeToTrayOnClose != value)
            {
                _configService.Current.MinimizeToTrayOnClose = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool StartMinimizedToTray
    {
        get => _configService.Current.StartMinimizedToTray;
        set
        {
            if (_configService.Current.StartMinimizedToTray != value)
            {
                _configService.Current.StartMinimizedToTray = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool ShowNotifications
    {
        get => _configService.Current.ShowNotifications;
        set
        {
            if (_configService.Current.ShowNotifications != value)
            {
                _configService.Current.ShowNotifications = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public OverlayCorner OverlayCorner
    {
        get => _configService.Current.OverlayCorner;
        set
        {
            if (_configService.Current.OverlayCorner != value)
            {
                _configService.Current.OverlayCorner = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool ShowRecordingIndicator
    {
        get => _configService.Current.ShowRecordingIndicator;
        set
        {
            if (_configService.Current.ShowRecordingIndicator != value)
            {
                _configService.Current.ShowRecordingIndicator = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public OverlayCorner RecordingIndicatorCorner
    {
        get => _configService.Current.RecordingIndicatorCorner;
        set
        {
            if (_configService.Current.RecordingIndicatorCorner != value)
            {
                _configService.Current.RecordingIndicatorCorner = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool PlayFeedbackSounds
    {
        get => _configService.Current.PlayFeedbackSounds;
        set
        {
            if (_configService.Current.PlayFeedbackSounds != value)
            {
                _configService.Current.PlayFeedbackSounds = value;
                OnPropertyChanged();
                TestSoundCommand.RaiseCanExecuteChanged();
                ScheduleConfigSave();
            }
        }
    }

    public SoundPack NotificationSoundPack
    {
        get => _configService.Current.NotificationSoundPack;
        set
        {
            if (_configService.Current.NotificationSoundPack != value)
            {
                _configService.Current.NotificationSoundPack = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool CheckForUpdatesOnStartup
    {
        get => _configService.Current.CheckForUpdatesOnStartup;
        set
        {
            if (_configService.Current.CheckForUpdatesOnStartup != value)
            {
                _configService.Current.CheckForUpdatesOnStartup = value;
                OnPropertyChanged();
                ScheduleConfigSave();
            }
        }
    }

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set
        {
            if (SetProperty(ref _isCheckingUpdates, value))
            {
                OnPropertyChanged(nameof(CanCheckUpdates));
                OnPropertyChanged(nameof(CheckUpdatesButtonText));
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (SetProperty(ref _isDownloadingUpdate, value))
            {
                OnPropertyChanged(nameof(CanCheckUpdates));
                OnPropertyChanged(nameof(CanInstallUpdate));
                OnPropertyChanged(nameof(ShowInstallUpdateButton));
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
                InstallUpdateCommand.RaiseCanExecuteChanged();
                CancelUpdateCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasAvailableUpdate => _availableUpdate is not null;
    public bool ShowInstallUpdateButton => HasAvailableUpdate && !IsDownloadingUpdate;
    public bool CanCheckUpdates => !IsCheckingUpdates && !IsDownloadingUpdate;
    public bool CanInstallUpdate => HasAvailableUpdate && !IsDownloadingUpdate;
    public string CheckUpdatesButtonText => IsCheckingUpdates ? "Buscando..." : "Buscar ahora";

    public string AvailableUpdateVersionText => _availableUpdate is null
        ? string.Empty
        : $"v{UpdateService.FormatVersion(_availableUpdate.Version)}";

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    public double UpdateProgress
    {
        get => _updateProgress;
        private set => SetProperty(ref _updateProgress, value);
    }

    public string? UpdateProgressText
    {
        get => _updateProgressText;
        private set => SetProperty(ref _updateProgressText, value);
    }

    public string ConfigFilePath => _configService.ConfigPath;

    public void RefreshMonitors()
    {
        Monitors.Clear();
        foreach (MonitorInfo monitor in WindowEnumerator.GetMonitors())
        {
            Monitors.Add(monitor);
        }

        string? preferred = _configService.Current.PreferredMonitorDeviceName;
        SelectedMonitor = Monitors.FirstOrDefault(m => m.DeviceName == preferred)
            ?? Monitors.FirstOrDefault(m => m.IsPrimary)
            ?? Monitors.FirstOrDefault();
    }

    public void RefreshOpenWindows()
    {
        nint previousHandle = SelectedWindow?.Handle ?? 0;
        OpenWindows.Clear();

        foreach (WindowInfo win in WindowEnumerator.GetOpenWindows())
        {
            OpenWindows.Add(win);
        }

        SelectedWindow = previousHandle != 0
            ? OpenWindows.FirstOrDefault(w => w.Handle == previousHandle) ?? OpenWindows.FirstOrDefault()
            : OpenWindows.FirstOrDefault();
    }

    public void RefreshClips()
    {
        string? activeRecordingPath = _coordinator.ActiveRecordingOutputPath;
        Clips.Clear();
        foreach (ClipItem clip in _clipsService.LoadClips(OutputDirectory))
        {
            if (!string.IsNullOrWhiteSpace(activeRecordingPath) &&
                string.Equals(clip.FilePath, activeRecordingPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(_activeCompressionPath) &&
                string.Equals(clip.FilePath, _activeCompressionPath, StringComparison.OrdinalIgnoreCase))
            {
                clip.IsCompressing = true;
                clip.CompressionProgress = _activeCompressionProgress;
                clip.CompressionStatusText = _activeCompressionStatus;
            }

            Clips.Add(clip);
        }

        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(HasNoClips));
    }

    private void RefreshFfmpegStatus()
    {
        _ffmpegResolvedPath = DiscordCompressor.ResolveFfmpegPath(FfmpegPath);
        OnPropertyChanged(nameof(FfmpegResolvedPath));
        OnPropertyChanged(nameof(IsFfmpegAvailable));
        OnPropertyChanged(nameof(ShowInstallFfmpegButton));
        OnPropertyChanged(nameof(FfmpegStatusText));
    }

    private void BrowseFfmpegExecutable()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleccionar ffmpeg.exe",
            Filter = "FFmpeg (ffmpeg.exe)|ffmpeg.exe|Ejecutables (*.exe)|*.exe",
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(_ffmpegResolvedPath))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(_ffmpegResolvedPath);
        }

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            FfmpegPath = dialog.FileName;
        }
    }

    private async Task SearchFfmpegAsync(bool isAutomaticFirstRun)
    {
        if (_disposed || IsSearchingFfmpeg)
        {
            return;
        }

        CancellationTokenSource? cts = null;
        try
        {
            cts = new CancellationTokenSource();
            _ffmpegSearchCts = cts;
            IsSearchingFfmpeg = true;

            FfmpegDiscoveryResult? found = await DiscordCompressor.SearchSystemForFfmpegAsync(cts.Token);
            if (_disposed)
            {
                return;
            }

            _configService.Current.Discord.InitialFfmpegSearchCompleted = true;

            if (found is not null)
            {
                _configService.Current.Discord.FfmpegPath = found.Path;
                OnPropertyChanged(nameof(FfmpegPath));
                OnPropertyChanged(nameof(HasCustomFfmpegPath));
                _configService.Save();
                RefreshFfmpegStatus();

                if (!isAutomaticFirstRun)
                {
                    SetBanner($"FFmpeg encontrado: {found.Path}", isError: false);
                }
            }
            else
            {
                _configService.Save();
                RefreshFfmpegStatus();

                if (!isAutomaticFirstRun)
                {
                    SetBanner(
                        "No se encontró ffmpeg.exe en el equipo. Puedes seleccionarlo manualmente o instalar FFmpeg.",
                        isError: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Búsqueda cancelada al cerrar la aplicación.
        }
        finally
        {
            if (ReferenceEquals(_ffmpegSearchCts, cts))
            {
                _ffmpegSearchCts = null;
            }

            cts?.Dispose();
            IsSearchingFfmpeg = false;
        }
    }

    private async Task InstallFfmpegAsync()
    {
        if (_disposed || IsInstallingFfmpeg)
        {
            return;
        }

        CancellationTokenSource? cts = null;
        try
        {
            cts = new CancellationTokenSource();
            _ffmpegInstallCts = cts;
            FfmpegInstallProgress = 0;
            FfmpegInstallStatusText = "Preparando descarga de FFmpeg...";
            IsInstallingFfmpeg = true;

            var progress = new Progress<FfmpegInstallProgress>(report =>
            {
                if (_disposed) return;
                FfmpegInstallProgress = report.Percent;
                FfmpegInstallStatusText = report.StatusText;
                OnPropertyChanged(nameof(FfmpegStatusText));
            });

            FfmpegInstallResult result = await _ffmpegInstaller.InstallAsync(progress, cts.Token);
            if (_disposed)
            {
                return;
            }

            if (result.WasCancelled)
            {
                SetBanner(result.Message, isError: false);
                return;
            }

            if (!result.Success || string.IsNullOrWhiteSpace(result.FfmpegPath))
            {
                SetBanner(result.Message, isError: true);
                return;
            }

            _configService.Current.Discord.FfmpegPath = result.FfmpegPath;
            _configService.Current.Discord.InitialFfmpegSearchCompleted = true;
            OnPropertyChanged(nameof(FfmpegPath));
            OnPropertyChanged(nameof(HasCustomFfmpegPath));
            _configService.Save();
            RefreshFfmpegStatus();
            SetBanner(result.Message, isError: false);
        }
        finally
        {
            if (ReferenceEquals(_ffmpegInstallCts, cts))
            {
                _ffmpegInstallCts = null;
            }

            cts?.Dispose();
            FfmpegInstallProgress = 0;
            FfmpegInstallStatusText = null;
            IsInstallingFfmpeg = false;
            OnPropertyChanged(nameof(FfmpegStatusText));
        }
    }

    private async Task ScheduleStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (_disposed || !CheckForUpdatesOnStartup)
            {
                return;
            }

            await CheckForUpdatesAsync(isAutomatic: true);
        }
        catch
        {
            // Nunca interrumpir el inicio por un error de red al buscar actualizaciones.
        }
    }

    private async Task CheckForUpdatesAsync(bool isAutomatic)
    {
        if (_disposed || IsCheckingUpdates || IsDownloadingUpdate)
        {
            return;
        }

        CancellationTokenSource? cts = null;
        try
        {
            cts = new CancellationTokenSource();
            _updateCts = cts;
            IsCheckingUpdates = true;
            if (!isAutomatic)
            {
                UpdateStatusText = "Buscando actualizaciones en GitHub...";
            }

            UpdateCheckResult result = await _updateService.CheckForUpdatesAsync(cts.Token);
            if (_disposed)
            {
                return;
            }

            if (result.Success && result.HasUpdate && result.Latest is not null)
            {
                SetAvailableUpdate(result.Latest);
                UpdateStatusText = result.Message;
                if (!isAutomatic)
                {
                    SetBanner(result.Message, isError: false);
                }
            }
            else if (result.Success)
            {
                SetAvailableUpdate(null);
                UpdateStatusText = result.Message;
                if (!isAutomatic)
                {
                    SetBanner(result.Message, isError: false);
                }
            }
            else
            {
                if (!isAutomatic)
                {
                    UpdateStatusText = result.Message;
                    SetBanner(result.Message, isError: true);
                }
                else
                {
                    UpdateStatusText = "No se pudo comprobar en este momento.";
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCts, cts))
            {
                _updateCts = null;
            }

            cts?.Dispose();
            IsCheckingUpdates = false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_disposed || _availableUpdate is null || IsDownloadingUpdate)
        {
            return;
        }

        if (IsRecording)
        {
            SetBanner("Detén la grabación actual antes de instalar la actualización.", isError: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(_availableUpdate.InstallerDownloadUrl))
        {
            UpdateService.OpenReleasesPage(_availableUpdate.ReleaseUrl);
            SetBanner("Se abrió la página de GitHub Releases para descargar la nueva versión.", isError: false);
            return;
        }

        CancellationTokenSource? cts = null;
        try
        {
            cts = new CancellationTokenSource();
            _updateCts = cts;
            UpdateProgress = 0;
            UpdateProgressText = "Preparando descarga...";
            IsDownloadingUpdate = true;

            var progress = new Progress<UpdateDownloadProgress>(report =>
            {
                if (_disposed) return;
                UpdateProgress = report.Percent;
                UpdateProgressText = report.StatusText;
                UpdateStatusText = report.StatusText;
            });

            UpdateApplyResult result = await _updateService.DownloadAndLaunchInstallerAsync(
                _availableUpdate,
                () => _dispatcher.BeginInvoke(_requestAppShutdown),
                progress,
                cts.Token);

            if (_disposed)
            {
                return;
            }

            if (result.WasCancelled)
            {
                UpdateStatusText = result.Message;
                SetBanner(result.Message, isError: false);
            }
            else if (!result.Success)
            {
                UpdateStatusText = result.Message;
                SetBanner(result.Message, isError: true);
            }
            else
            {
                UpdateStatusText = result.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCts, cts))
            {
                _updateCts = null;
            }

            cts?.Dispose();
            UpdateProgress = 0;
            UpdateProgressText = null;
            IsDownloadingUpdate = false;
        }
    }

    private void SetAvailableUpdate(UpdateInfo? update)
    {
        _availableUpdate = update;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(ShowInstallUpdateButton));
        OnPropertyChanged(nameof(CanInstallUpdate));
        OnPropertyChanged(nameof(AvailableUpdateVersionText));
        InstallUpdateCommand.RaiseCanExecuteChanged();
    }

    private async Task CompressPathAsync(string filePath, bool isAutomatic)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        await _compressionGate.WaitAsync();
        CancellationTokenSource? cts = null;
        try
        {
            if (_disposed)
            {
                return;
            }

            cts = new CancellationTokenSource();
            _compressionCts = cts;
            _activeCompressionPath = filePath;
            _isActiveCompressionAutomatic = isAutomatic;
            if (string.Equals(_pendingAutoCompressPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoCompressPath = null;
            }
            _activeCompressionProgress = 0;
            _activeCompressionStatus = isAutomatic ? "Comprimiendo automáticamente..." : "Preparando compresión...";
            IsCompressingAny = true;
            SyncToastCompressState();

            UpdateClipCompressionVisual(filePath, isCompressing: true, _activeCompressionProgress, _activeCompressionStatus);

            var progress = new Progress<DiscordCompressionProgress>(report =>
            {
                if (_disposed || !string.Equals(_activeCompressionPath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _activeCompressionProgress = report.Percent;
                _activeCompressionStatus = report.StatusText;
                UpdateClipCompressionVisual(filePath, isCompressing: true, report.Percent, report.StatusText);
            });

            DiscordCompressionResult result = await _discordCompressor.CompressAsync(
                filePath,
                _configService.Current.Discord,
                AudioBitrateKbps,
                progress,
                cts.Token);

            UpdateClipCompressionVisual(filePath, isCompressing: false, 0, null);
            _activeCompressionPath = null;
            _activeCompressionProgress = 0;
            _activeCompressionStatus = null;
            IsCompressingAny = false;

            if (_disposed)
            {
                return;
            }

            RefreshFfmpegStatus();

            if (result.WasCancelled)
            {
                SetBanner("Compresión cancelada.", isError: false);
                return;
            }

            if (!result.Success)
            {
                string errorBanner = result.Message.StartsWith("Error al comprimir", StringComparison.OrdinalIgnoreCase)
                    ? result.Message
                    : $"Error al comprimir: {result.Message}";
                SetBanner(errorBanner, isError: true);
                if (!IsRecording)
                {
                    if (PlayFeedbackSounds)
                    {
                        SoundFeedbackService.Play(SoundCue.Error, NotificationSoundPack);
                    }

                    if (ShowNotifications)
                    {
                        _overlayToastService.Show(
                            "No se pudo comprimir",
                            result.Message,
                            OverlayTone.Warning,
                            OverlayCorner);
                    }
                }

                return;
            }

            RefreshClips();

            bool copied = false;
            if (DiscordCopyToClipboard && !string.IsNullOrWhiteSpace(result.OutputPath))
            {
                copied = ClipsLibraryService.CopyFileToClipboard(result.OutputPath);
            }

            string targetLabel = FormatTargetSizeLabel(DiscordTargetSizeMb);
            string baseMessage = result.AlreadyUnderTarget
                ? $"El clip ya pesa menos de {targetLabel} ({DiscordCompressor.FormatSize(result.OriginalBytes)})."
                : $"Clip comprimido ({DiscordCompressor.FormatSize(result.OriginalBytes)} → {DiscordCompressor.FormatSize(result.OutputBytes)}).";

            string fullMessage = copied
                ? $"{baseMessage} Copiado al portapapeles (listo para Ctrl+V)."
                : baseMessage;

            SetBanner(fullMessage, isError: false);
            if (!IsRecording)
            {
                if (PlayFeedbackSounds)
                {
                    SoundFeedbackService.Play(SoundCue.ClipSaved, NotificationSoundPack);
                }

                if (ShowNotifications)
                {
                    string overlayTitle = result.AlreadyUnderTarget
                        ? $"Clip ya bajo el límite ({targetLabel})"
                        : $"Clip comprimido ({DiscordCompressor.FormatSize(result.OutputBytes)})";

                    IReadOnlyList<OverlayToastAction>? actions = !string.IsNullOrWhiteSpace(result.OutputPath)
                        ? BuildClipToastActions(result.OutputPath, includeDiscordCompress: false)
                        : null;

                    _overlayToastService.Show(
                        overlayTitle,
                        fullMessage,
                        OverlayTone.Success,
                        OverlayCorner,
                        result.OutputPath,
                        targetIsFile: !string.IsNullOrWhiteSpace(result.OutputPath),
                        actions);
                }
            }
        }
        finally
        {
            UpdateClipCompressionVisual(filePath, isCompressing: false, 0, null);
            if (string.Equals(_activeCompressionPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                _activeCompressionPath = null;
                _isActiveCompressionAutomatic = false;
                _activeCompressionProgress = 0;
                _activeCompressionStatus = null;
            }

            if (string.Equals(_pendingAutoCompressPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoCompressPath = null;
            }

            if (ReferenceEquals(_compressionCts, cts))
            {
                _compressionCts = null;
            }

            cts?.Dispose();
            IsCompressingAny = false;
            SyncToastCompressState();
            _compressionGate.Release();
        }
    }

    private void UpdateClipCompressionVisual(string filePath, bool isCompressing, double progress, string? statusText)
    {
        foreach (ClipItem clip in Clips)
        {
            if (string.Equals(clip.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                clip.IsCompressing = isCompressing;
                clip.CompressionProgress = progress;
                clip.CompressionStatusText = statusText;
            }
        }
    }

    private void BrowseOutputFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Elegir carpeta para guardar clips",
            InitialDirectory = OutputDirectory
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            OutputDirectory = dialog.FolderName;
        }
    }

    public IReadOnlyList<OverlayToastAction> BuildClipToastActions(string filePath, bool includeDiscordCompress)
    {
        var actions = new List<OverlayToastAction>(3);
        if (includeDiscordCompress)
        {
            string? blockedReason = GetCompressBlockedReason(filePath);
            actions.Add(new OverlayToastAction(
                OverlayToastIcon.Compress,
                () => RequestCompressFromToast(filePath),
                ToolTip: DiscordCompressToolTip,
                CloseOnInvoke: true,
                IsBlocked: blockedReason is not null,
                BlockedMessage: blockedReason));
        }

        actions.Add(new OverlayToastAction(
            OverlayToastIcon.Copy,
            () =>
            {
                bool ok = ClipsLibraryService.CopyFileToClipboard(filePath);
                string fileName = Path.GetFileName(filePath);
                SetBanner(
                    ok ? $"Clip \"{fileName}\" copiado al portapapeles." : "No se pudo copiar el archivo al portapapeles.",
                    !ok);
            },
            ToolTip: "Copiar al portapapeles",
            CloseOnInvoke: false,
            InvokedIcon: OverlayToastIcon.Check,
            InvokedToolTip: "Copiado"));

        actions.Add(new OverlayToastAction(
            OverlayToastIcon.Folder,
            () => ClipsLibraryService.RevealInExplorer(filePath),
            ToolTip: "Abrir ubicación del archivo",
            CloseOnInvoke: true));

        return actions;
    }

    private void RequestCompressFromToast(string filePath)
    {
        if (_disposed)
        {
            return;
        }

        if (IsCompressingAny)
        {
            SetBanner("Ya hay una compresión en curso. Espera a que termine o cancélala en Clips.", isError: true);
            return;
        }

        _ = CompressPathAsync(filePath, isAutomatic: false);
    }

    private void ShowTestOverlay()
    {
        if (PlayFeedbackSounds)
        {
            SoundFeedbackService.Play(SoundCue.ClipSaved, NotificationSoundPack);
        }

        string? previewBlockedReason = IsCompressingAny ? "Ya hay una compresión en curso." : null;
        OverlayToastAction[] previewActions =
        [
            new(OverlayToastIcon.Compress, () => SetBanner("Vista previa: desde aquí puedes comprimir el clip.", isError: false), ToolTip: DiscordCompressToolTip, CloseOnInvoke: true, IsBlocked: previewBlockedReason is not null, BlockedMessage: previewBlockedReason),
            new(OverlayToastIcon.Copy, () => SetBanner("Vista previa: desde aquí puedes copiar el clip al portapapeles.", isError: false), ToolTip: "Copiar al portapapeles", CloseOnInvoke: false, InvokedIcon: OverlayToastIcon.Check, InvokedToolTip: "Copiado"),
            new(OverlayToastIcon.Folder, () => ClipsLibraryService.OpenFolder(OutputDirectory), ToolTip: "Abrir ubicación del archivo", CloseOnInvoke: true)
        ];

        _overlayToastService.Show(
            $"Clip guardado ({ReplayDurationSeconds}s)",
            "Ejemplo de aviso flotante sin quitar foco.",
            OverlayTone.Success,
            OverlayCorner,
            OutputDirectory,
            targetIsFile: false,
            previewActions);
    }

    public void SetHotkeyCaptureActive(bool active)
        => _coordinator.SetHotkeyCaptureActive(active);

    private void ResetDefaultHotkeys()
    {
        _configService.Current.Hotkeys = new HotkeySettings();
        OnPropertyChanged(nameof(SaveReplayHotkey));
        OnPropertyChanged(nameof(SaveReplayBadgeText));
        OnPropertyChanged(nameof(FullscreenHotkey));
        OnPropertyChanged(nameof(FullscreenBadgeText));
        OnPropertyChanged(nameof(ActiveWindowHotkey));
        OnPropertyChanged(nameof(ActiveWindowBadgeText));
        OnPropertyChanged(nameof(SelectedWindowHotkey));
        OnPropertyChanged(nameof(SelectedWindowBadgeText));
        OnPropertyChanged(nameof(OverlayHotkey));
        OnPropertyChanged(nameof(OverlayBadgeText));
        SaveAndReloadHotkeys();
    }

    private void SaveAndReloadHotkeys()
    {
        _configService.Save();
        _coordinator.ReloadHotkeys();
    }

    private void ScheduleConfigSave()
    {
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void OnCoordinatorStateChanged(object? sender, RecorderSnapshot snapshot)
    {
        _snapshot = snapshot;

        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsReplayArmed));
        OnPropertyChanged(nameof(IsRecordingFullscreen));
        OnPropertyChanged(nameof(IsRecordingActiveWindow));
        OnPropertyChanged(nameof(IsRecordingSelectedWindow));
        OnPropertyChanged(nameof(IsPhase1Stub));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(ActiveTargetLabel));
        OnPropertyChanged(nameof(FullscreenButtonText));
        OnPropertyChanged(nameof(ActiveWindowButtonText));
        OnPropertyChanged(nameof(SelectedWindowButtonText));

        SaveReplayCommand.RaiseCanExecuteChanged();
        ToggleSelectedWindowCommand.RaiseCanExecuteChanged();
        StopRecordingCommand.RaiseCanExecuteChanged();

        if (snapshot.Mode != RecorderMode.Idle)
        {
            UpdateElapsedText();
            _elapsedTimer.Start();
        }
        else
        {
            _elapsedTimer.Stop();
            ElapsedText = "00:00";
        }
    }

    private bool ShouldAutoCompressSync(double? knownDurationSeconds)
    {
        if (!DiscordAutoCompress)
        {
            return false;
        }

        int maxDurationSec = DiscordAutoCompressMaxDurationSeconds;
        if (maxDurationSec > 0 && knownDurationSeconds is { } known && known > 0 && known > maxDurationSec)
        {
            return false;
        }

        return true;
    }

    private string? GetCompressBlockedReason(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (string.Equals(_activeCompressionPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return _isActiveCompressionAutomatic
                    ? "Compresión automática en curso..."
                    : "Este clip ya se está comprimiendo.";
            }

            if (string.Equals(_pendingAutoCompressPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return "Compresión automática en curso...";
            }
        }

        if (IsCompressingAny || !string.IsNullOrWhiteSpace(_pendingAutoCompressPath))
        {
            return "Ya hay una compresión en curso.";
        }

        return null;
    }

    private void SyncToastCompressState()
    {
        string? reason = GetCompressBlockedReason(_activeCompressionPath ?? _pendingAutoCompressPath);
        _overlayToastService.UpdateActionBlockedState(OverlayToastIcon.Compress, reason is not null, reason);
    }

    private void OnCoordinatorClipSaved(object? sender, ClipSavedEventArgs saved)
    {
        if (ShouldAutoCompressSync(saved.DurationSeconds))
        {
            _pendingAutoCompressPath = saved.FilePath;
        }

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            RefreshClips();
            if (DiscordAutoCompress)
            {
                _ = TryAutoCompressClipAsync(saved.FilePath, saved.DurationSeconds);
            }
            else if (string.Equals(_pendingAutoCompressPath, saved.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoCompressPath = null;
                SyncToastCompressState();
            }
        });
    }

    private async Task TryAutoCompressClipAsync(string outputPath, double? knownDurationSeconds)
    {
        if (_disposed || string.IsNullOrWhiteSpace(outputPath))
        {
            if (string.Equals(_pendingAutoCompressPath, outputPath, StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoCompressPath = null;
                SyncToastCompressState();
            }

            return;
        }

        int maxDurationSec = DiscordAutoCompressMaxDurationSeconds;
        if (maxDurationSec > 0)
        {
            double? durationSec = knownDurationSeconds is { } known && known > 0
                ? known
                : null;

            if (!durationSec.HasValue)
            {
                string? ffmpegPath = DiscordCompressor.ResolveFfmpegPath(FfmpegPath);
                if (!string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    try
                    {
                        MediaProbeInfo probe = await _discordCompressor.ProbeAsync(ffmpegPath, outputPath);
                        if (probe.DurationSeconds > 0)
                        {
                            durationSec = probe.DurationSeconds;
                        }
                    }
                    catch
                    {
                        // Si no se puede consultar la duración, dejar que CompressAsync continúe y reporte cualquier error.
                    }
                }
            }

            if (_disposed)
            {
                return;
            }

            if (durationSec is { } actualSec && actualSec > maxDurationSec)
            {
                if (string.Equals(_pendingAutoCompressPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingAutoCompressPath = null;
                    SyncToastCompressState();
                }

                SetBanner(
                    $"Compresión automática omitida: el clip dura {FormatDurationShort(actualSec)} (límite: {FormatDurationShort(maxDurationSec)}).",
                    isError: false);
                return;
            }
        }

        await CompressPathAsync(outputPath, isAutomatic: true);
    }

    private static string FormatDurationShort(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        if (span.TotalHours >= 1)
        {
            return span.ToString(@"h\:mm\:ss");
        }

        return span.TotalSeconds >= 60
            ? span.ToString(@"m\:ss")
            : $"{(int)span.TotalSeconds} s";
    }

    private void OnNotificationRequested(object? sender, NotificationPayload payload)
        => SetBanner($"{payload.Title}: {payload.Message}", payload.IsError);

    private void SetBanner(string message, bool isError)
    {
        StatusBannerIsError = isError;
        StatusBannerMessage = message;
    }

    private void OnHotkeyConflictsChanged(object? sender, IReadOnlyDictionary<HotkeyAction, string?> conflicts)
    {
        SaveReplayConflict = conflicts.GetValueOrDefault(HotkeyAction.SaveReplay);
        FullscreenConflict = conflicts.GetValueOrDefault(HotkeyAction.ToggleFullscreen);
        ActiveWindowConflict = conflicts.GetValueOrDefault(HotkeyAction.ToggleActiveWindow);
        SelectedWindowConflict = conflicts.GetValueOrDefault(HotkeyAction.ToggleSelectedWindow);
        OverlayConflict = conflicts.GetValueOrDefault(HotkeyAction.ToggleOverlay);
    }

    private void OnForegroundWindowChanged(object? sender, WindowInfo? info)
        => UpdateForegroundLabel(info);

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
        => ScheduleDisplayOrSessionRefresh();

    private void OnSystemSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            ScheduleDisplayOrSessionRefresh();
        }
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            ScheduleDisplayOrSessionRefresh();
        }
    }

    private void ScheduleDisplayOrSessionRefresh()
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            _displayChangeDebounceTimer.Stop();
            _displayChangeDebounceTimer.Start();
        });
    }

    private void UpdateForegroundLabel(WindowInfo? info)
    {
        ForegroundWindowLabel = info is null
            ? "Sin ventana en foco"
            : $"{info.ProcessName} — {info.Title}";
    }

    private void UpdateElapsedText()
    {
        if (_snapshot.StartedAt is not { } started)
        {
            ElapsedText = "00:00";
            return;
        }

        TimeSpan elapsed = DateTimeOffset.UtcNow - started;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        ElapsedText = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"hh\:mm\:ss")
            : elapsed.ToString(@"mm\:ss");
    }

    public void Dispose()
    {
        _disposed = true;
        _elapsedTimer.Stop();
        _displayChangeDebounceTimer.Stop();
        if (_saveDebounceTimer.IsEnabled)
        {
            _saveDebounceTimer.Stop();
            _configService.Save();
        }

        try
        {
            _compressionCts?.Cancel();
            _ffmpegSearchCts?.Cancel();
            _ffmpegInstallCts?.Cancel();
            _updateCts?.Cancel();
        }
        catch
        {
            // Ignorar si ya fue cancelado.
        }

        SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _coordinator.NotificationRequested -= OnNotificationRequested;
        _coordinator.HotkeyConflictsChanged -= OnHotkeyConflictsChanged;
        _coordinator.ClipSaved -= OnCoordinatorClipSaved;
        _windowTracker.ForegroundWindowChanged -= OnForegroundWindowChanged;
    }
}
