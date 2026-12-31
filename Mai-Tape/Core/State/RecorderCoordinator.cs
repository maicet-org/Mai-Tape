using System.IO;
using MaiTape.Core.Config;
using MaiTape.Core.System;

namespace MaiTape.Core.State;

public sealed record NotificationPayload(
    string Title,
    string Message,
    bool IsError = false,
    SoundCue Sound = SoundCue.None,
    string? TargetPath = null,
    bool TargetIsFile = false,
    OverlayTone Tone = OverlayTone.Info,
    bool ShowOverlay = true);

public sealed record ClipSavedEventArgs(string FilePath, double? DurationSeconds);

public sealed class RecorderCoordinator : IDisposable
{
    private const long MinDirectRecordingFreeBytes = 150L * 1024L * 1024L;
    private const long MinReplaySaveFreeBytes = 100L * 1024L * 1024L;

    private readonly ConfigService _configService;
    private readonly HotkeyManager _hotkeyManager;
    private readonly ActiveWindowTracker _windowTracker;
    private readonly IRecorderEngine _engine;
    private readonly SynchronizationContext? _syncContext;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _ignoredHandlesLock = new();
    private readonly HashSet<nint> _ignoredForegroundHandles = new();

    private RecorderMode _mode = RecorderMode.Idle;
    private bool _isReplayArmed;
    private string _targetLabel = "Sin grabación activa";
    private string _recordedWindowBaseLabel = string.Empty;
    private DateTimeOffset? _startedAt;
    private nint _recordedWindowHandle;
    private string? _lastOutputPath;
    private CancellationTokenSource? _replayRecoveryCts;
    private bool _disposed;

    public MonitorInfo? SelectedMonitor { get; set; }
    public WindowInfo? SelectedWindow { get; set; }
    public string? ActiveRecordingOutputPath => _mode != RecorderMode.Idle ? _lastOutputPath : null;

    public RecorderSnapshot CurrentSnapshot => new(
        _mode,
        _isReplayArmed,
        _targetLabel,
        _startedAt,
        _engine.IsEngineImplemented,
        _recordedWindowHandle);

    public event EventHandler<RecorderSnapshot>? StateChanged;
    public event EventHandler<NotificationPayload>? NotificationRequested;
    public event EventHandler<IReadOnlyDictionary<HotkeyAction, string?>>? HotkeyConflictsChanged;
    public event EventHandler<ClipSavedEventArgs>? ClipSaved;
    public event EventHandler? WindowPickerRequested;
    public event EventHandler? OverlayToggleRequested;
    public event EventHandler? RecordingStarting;

    public RecorderCoordinator(
        ConfigService configService,
        HotkeyManager hotkeyManager,
        ActiveWindowTracker windowTracker,
        IRecorderEngine engine)
    {
        _configService = configService;
        _hotkeyManager = hotkeyManager;
        _windowTracker = windowTracker;
        _engine = engine;
        _syncContext = SynchronizationContext.Current;

        _hotkeyManager.HotkeyPressed += OnHotkeyPressed;
        _windowTracker.ForegroundWindowChanged += OnForegroundWindowChanged;
        _windowTracker.WatchedWindowClosed += OnWatchedWindowClosed;
        _windowTracker.WatchedWindowMinimizedChanged += OnWatchedWindowMinimizedChanged;
        _engine.RecordingUnexpectedlyStopped += OnEngineUnexpectedlyStopped;
        _engine.ReplayBufferUnexpectedlyStopped += OnEngineReplayUnexpectedlyStopped;
    }

    public async Task InitializeAsync()
    {
        ReloadHotkeys();

        if (_configService.Current.ReplayBuffer.Enabled)
        {
            await SetReplayBufferAsync(true, persistToConfig: false, silent: true);
        }
        else
        {
            PublishState();
        }
    }

    public void ReloadHotkeys()
    {
        IReadOnlyDictionary<HotkeyAction, string?> conflicts =
            _hotkeyManager.ApplyBindings(_configService.Current.Hotkeys);
        HotkeyConflictsChanged?.Invoke(this, conflicts);
    }

    public void SetHotkeyCaptureActive(bool active)
    {
        if (_disposed)
        {
            return;
        }

        if (active)
        {
            _hotkeyManager.Suspend();
        }
        else
        {
            ReloadHotkeys();
        }
    }

    public void RegisterIgnoredForegroundWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        lock (_ignoredHandlesLock)
        {
            _ignoredForegroundHandles.Add(hwnd);
        }
    }

    public void UnregisterIgnoredForegroundWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        lock (_ignoredHandlesLock)
        {
            _ignoredForegroundHandles.Remove(hwnd);
        }
    }

    public void RequestWindowPicker() => RaiseWindowPickerRequested();

    public void RequestToggleOverlay() => RaiseOverlayToggleRequested();

    private bool IsIgnoredForegroundWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }

        lock (_ignoredHandlesLock)
        {
            return _ignoredForegroundHandles.Contains(hwnd);
        }
    }

    public async Task ToggleFullscreenAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_mode == RecorderMode.RecordingFullscreen)
            {
                await StopRecordingInternalAsync("Grabación de pantalla detenida.");
                return;
            }

            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync("Grabación anterior detenida.");
            }

            MonitorInfo? monitor = SelectedMonitor ?? WindowEnumerator.GetMonitors().FirstOrDefault();
            if (monitor is null)
            {
                Notify("Sin monitor disponible", "No se detectó ningún monitor activo para grabar.", isError: true, SoundCue.Error);
                return;
            }

            if (!ValidateOutputStorage(_configService.Current.OutputDirectory, MinDirectRecordingFreeBytes, out string? storageError))
            {
                Notify("No se puede grabar", storageError!, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            RaiseRecordingStarting();
            SelectedMonitor = monitor;
            Task? startSoundTask = _configService.Current.PlayFeedbackSounds
                ? SoundFeedbackService.PlayAsync(SoundCue.StartRecording, _configService.Current.NotificationSoundPack, drainDelayMs: 80)
                : null;

            string outputPath = BuildOutputPath("Screen");
            EngineOperationResult result = await _engine.StartMonitorRecordingAsync(
                monitor,
                _configService.Current,
                outputPath,
                waitBeforeAudioStart: startSoundTask);

            if (!result.Success)
            {
                Notify("Error al grabar pantalla", result.Message, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            _mode = RecorderMode.RecordingFullscreen;
            _targetLabel = monitor.DisplayName;
            _recordedWindowBaseLabel = string.Empty;
            _startedAt = DateTimeOffset.UtcNow;
            _recordedWindowHandle = 0;
            _lastOutputPath = outputPath;
            _windowTracker.WatchWindow(0);

            PublishState();
            Notify("Grabando pantalla", result.Message, isError: false, SoundCue.None, tone: OverlayTone.Recording, showOverlay: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ToggleActiveWindowAsync(WindowInfo? preferredTarget = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (_mode == RecorderMode.RecordingActiveWindow)
            {
                await StopRecordingInternalAsync("Grabación de ventana actual detenida.");
                return;
            }

            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync("Grabación anterior detenida.");
            }

            WindowInfo? target = preferredTarget is not null
                ? WindowEnumerator.GetWindowInfo(preferredTarget.Handle)
                : WindowEnumerator.GetForegroundWindowInfo();

            if (target is null)
            {
                Notify("Sin ventana enfocada", "No hay una ventana válida en foco para capturar.", isError: true, SoundCue.Error);
                return;
            }

            if (preferredTarget is not null && NativeMethods.GetForegroundWindow() != target.Handle)
            {
                _ = NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                _ = NativeMethods.BringWindowToTop(target.Handle);
                _ = NativeMethods.SetForegroundWindow(target.Handle);
                await Task.Delay(80);
            }

            await StartWindowCaptureInternalAsync(target, RecorderMode.RecordingActiveWindow, "ActiveWin");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ToggleSelectedWindowAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_mode == RecorderMode.RecordingSelectedWindow)
            {
                await StopRecordingInternalAsync("Grabación de ventana seleccionada detenida.");
                return;
            }

            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync("Grabación anterior detenida.");
            }

            if (SelectedWindow is null)
            {
                Notify("Selecciona una ventana", "Elige primero una ventana de la lista para grabar.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            WindowInfo? fresh = WindowEnumerator.GetWindowInfo(SelectedWindow.Handle);
            if (fresh is null)
            {
                Notify("Ventana cerrada", "La ventana seleccionada ya no está abierta.", isError: true, SoundCue.Error);
                return;
            }

            SelectedWindow = fresh;
            await StartWindowCaptureInternalAsync(fresh, RecorderMode.RecordingSelectedWindow, "Window");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StartSelectedWindowAsync(WindowInfo window)
    {
        await _gate.WaitAsync();
        try
        {
            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync("Grabación anterior detenida.");
            }

            if (!NativeMethods.IsWindow(window.Handle))
            {
                Notify("Ventana cerrada", "La ventana seleccionada ya no está abierta.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            if (NativeMethods.IsIconic(window.Handle))
            {
                _ = NativeMethods.ShowWindow(window.Handle, NativeMethods.SW_RESTORE);
                await Task.Delay(200);
            }

            WindowInfo? fresh = WindowEnumerator.GetWindowInfo(window.Handle);
            if (fresh is null)
            {
                Notify("Ventana cerrada", "La ventana seleccionada ya no está abierta.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            SelectedWindow = fresh;
            await StartWindowCaptureInternalAsync(fresh, RecorderMode.RecordingSelectedWindow, "Window");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopActiveRecordingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync("Grabación detenida.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetReplayBufferAsync(bool enabled, bool persistToConfig = true, bool silent = false)
    {
        CancelReplayRecovery();

        await _gate.WaitAsync();
        try
        {
            if (persistToConfig)
            {
                _configService.Current.ReplayBuffer.Enabled = enabled;
                _configService.Save();
            }

            MonitorInfo? monitor = enabled ? ResolveLiveMonitor() : SelectedMonitor;
            EngineOperationResult result = await _engine.SetReplayBufferAsync(enabled, monitor, _configService.Current);
            if (!result.Success)
            {
                if (!silent)
                {
                    Notify("Clip instantáneo", result.Message, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                }
                else if (enabled && _configService.Current.ReplayBuffer.Enabled)
                {
                    ScheduleReplayRecovery(TimeSpan.FromSeconds(4), remainingAttempts: 4, silent: true);
                }
                return;
            }

            _isReplayArmed = enabled;
            PublishState();
            if (!silent)
            {
                Notify(
                    "Clip instantáneo",
                    result.Message,
                    isError: false,
                    enabled ? SoundCue.ToggleOn : SoundCue.ToggleOff,
                    tone: enabled ? OverlayTone.Success : OverlayTone.Info,
                    showOverlay: false);
            }

            if (enabled && result.NeedsHealthRecheck)
            {
                ScheduleReplayRecovery(TimeSpan.FromSeconds(5), remainingAttempts: 4, silent: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task HandleDisplayOrSessionChangedAsync()
    {
        if (_disposed)
        {
            return;
        }

        CancelReplayRecovery();

        await _gate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            MonitorInfo? live = ResolveLiveMonitor();
            if (!_configService.Current.ReplayBuffer.Enabled || _mode != RecorderMode.Idle || live is null)
            {
                return;
            }

            if (_isReplayArmed && _engine.IsReplayHealthyForMonitor(live))
            {
                return;
            }

            EngineOperationResult result = await _engine.SetReplayBufferAsync(true, live, _configService.Current);
            if (result.Success)
            {
                _isReplayArmed = true;
                PublishState();
                if (result.NeedsHealthRecheck)
                {
                    ScheduleReplayRecovery(TimeSpan.FromSeconds(5), remainingAttempts: 3, silent: true);
                }
            }
            else
            {
                _isReplayArmed = false;
                PublishState();
                ScheduleReplayRecovery(TimeSpan.FromSeconds(3), remainingAttempts: 3, silent: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private MonitorInfo? ResolveLiveMonitor()
    {
        IReadOnlyList<MonitorInfo> monitors = WindowEnumerator.GetMonitors();
        if (monitors.Count == 0)
        {
            return null;
        }

        string? preferred = _configService.Current.PreferredMonitorDeviceName;
        string? currentName = SelectedMonitor?.DeviceName;

        MonitorInfo resolved = monitors.FirstOrDefault(m => m.DeviceName == preferred)
            ?? monitors.FirstOrDefault(m => m.DeviceName == currentName)
            ?? monitors.FirstOrDefault(m => m.IsPrimary)
            ?? monitors[0];

        SelectedMonitor = resolved;
        return resolved;
    }

    private void CancelReplayRecovery()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _replayRecoveryCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignorar si ya fue cancelado.
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void ScheduleReplayRecovery(TimeSpan delay, int remainingAttempts, bool silent, string? lastFailureReason = null)
    {
        if (_disposed || remainingAttempts <= 0 || !_configService.Current.ReplayBuffer.Enabled)
        {
            return;
        }

        CancelReplayRecovery();
        var cts = new CancellationTokenSource();
        _replayRecoveryCts = cts;
        CancellationToken token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed)
                {
                    return;
                }

                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested || _disposed ||
                        !_configService.Current.ReplayBuffer.Enabled || _mode != RecorderMode.Idle)
                    {
                        return;
                    }

                    MonitorInfo? live = ResolveLiveMonitor();
                    if (live is null)
                    {
                        ScheduleNextOrNotify(remainingAttempts - 1, silent, lastFailureReason ?? "No se detectó ningún monitor activo.");
                        return;
                    }

                    EngineOperationResult result = await _engine.SetReplayBufferAsync(true, live, _configService.Current)
                        .ConfigureAwait(false);

                    if (result.Success)
                    {
                        _isReplayArmed = true;
                        PublishState();

                        if (result.NeedsHealthRecheck && remainingAttempts > 1)
                        {
                            ScheduleReplayRecovery(TimeSpan.FromSeconds(5), remainingAttempts - 1, silent: true);
                        }
                    }
                    else
                    {
                        _isReplayArmed = false;
                        PublishState();
                        ScheduleNextOrNotify(remainingAttempts - 1, silent, result.Message);
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Recuperación cancelada.
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !_disposed)
                {
                    ScheduleNextOrNotify(remainingAttempts - 1, silent, ex.Message);
                }
            }
        }, token);
    }

    private void ScheduleNextOrNotify(int nextAttempts, bool silent, string failureReason)
    {
        if (nextAttempts > 0 && _configService.Current.ReplayBuffer.Enabled)
        {
            ScheduleReplayRecovery(TimeSpan.FromSeconds(4), nextAttempts, silent, failureReason);
            return;
        }

        if (!silent)
        {
            Notify("Clip instantáneo detenido", failureReason, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
        }
    }

    public async Task SaveReplayClipAsync()
    {
        string outputPath;
        await _gate.WaitAsync();
        try
        {
            if (!_isReplayArmed)
            {
                Notify("Clip instantáneo desactivado", "Activa \"Clip instantáneo\" para poder guardar los últimos segundos.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            if (_mode != RecorderMode.Idle)
            {
                Notify("Grabación en curso", "Detén la grabación actual para guardar un clip instantáneo.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            if (!ValidateOutputStorage(_configService.Current.OutputDirectory, MinReplaySaveFreeBytes, out string? storageError))
            {
                Notify("No se pudo guardar el clip", storageError!, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
                return;
            }

            outputPath = BuildOutputPath("Replay");
        }
        finally
        {
            _gate.Release();
        }

        EngineOperationResult result = await _engine.SaveReplayClipAsync(outputPath);
        bool hasFile = File.Exists(outputPath);

        if (result.Success && hasFile)
        {
            ClipSaved?.Invoke(this, new ClipSavedEventArgs(outputPath, result.SavedDurationSeconds));
        }

        int titleSeconds = result.SavedDurationSeconds is { } sec
            ? Math.Max(1, (int)Math.Round(sec))
            : _configService.Current.ReplayBuffer.DurationSeconds;

        string title = result.Success
            ? $"Clip guardado ({titleSeconds} s)"
            : "Clip instantáneo";

        Notify(
            title,
            result.Message,
            isError: !result.Success,
            result.Success ? SoundCue.ClipSaved : SoundCue.Error,
            targetPath: result.Success ? (hasFile ? outputPath : _configService.Current.OutputDirectory) : null,
            targetIsFile: hasFile,
            tone: result.Success ? OverlayTone.Success : OverlayTone.Warning);
    }

    public void UpdateReplayBufferDuration(int durationSeconds)
    {
        _engine.UpdateReplayBufferDuration(durationSeconds);
    }

    public async Task RefreshReplayBufferIfArmedAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_isReplayArmed || _mode != RecorderMode.Idle)
            {
                return;
            }

            MonitorInfo? monitor = SelectedMonitor ?? WindowEnumerator.GetMonitors().FirstOrDefault();
            EngineOperationResult result = await _engine.SetReplayBufferAsync(true, monitor, _configService.Current);
            if (!result.Success)
            {
                _isReplayArmed = false;
                PublishState();
                Notify("Clip instantáneo", result.Message, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartWindowCaptureInternalAsync(WindowInfo window, RecorderMode targetMode, string prefix)
    {
        if (NativeMethods.IsIconic(window.Handle))
        {
            Notify("Ventana minimizada", "La ventana está minimizada. Restáurala antes de grabar.", isError: true, SoundCue.Error, tone: OverlayTone.Warning);
            return;
        }

        if (!ValidateOutputStorage(_configService.Current.OutputDirectory, MinDirectRecordingFreeBytes, out string? storageError))
        {
            Notify("No se puede grabar", storageError!, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
            return;
        }

        RaiseRecordingStarting();
        Task? startSoundTask = _configService.Current.PlayFeedbackSounds
            ? SoundFeedbackService.PlayAsync(SoundCue.StartRecording, _configService.Current.NotificationSoundPack, drainDelayMs: 80)
            : null;

        string outputPath = BuildOutputPath(prefix);
        EngineOperationResult result = await _engine.StartWindowRecordingAsync(
            window,
            _configService.Current,
            outputPath,
            waitBeforeAudioStart: startSoundTask);

        if (!result.Success)
        {
            Notify("Error al grabar ventana", result.Message, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
            return;
        }

        _mode = targetMode;
        _recordedWindowBaseLabel = $"{window.Title} ({window.ProcessName})";
        _targetLabel = _recordedWindowBaseLabel;
        _startedAt = DateTimeOffset.UtcNow;
        _recordedWindowHandle = window.Handle;
        _lastOutputPath = outputPath;
        _windowTracker.WatchWindow(window.Handle);

        PublishState();
        Notify("Grabando ventana", result.Message, isError: false, SoundCue.None, tone: OverlayTone.Recording, showOverlay: false);
    }

    private async Task StopRecordingInternalAsync(string reasonMessage)
    {
        TimeSpan elapsed = _startedAt.HasValue ? DateTimeOffset.UtcNow - _startedAt.Value : TimeSpan.Zero;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        string durationText = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss")
            : elapsed.ToString(@"m\:ss");

        EngineOperationResult result = await _engine.StopRecordingAsync();
        string? outputPath = _lastOutputPath;
        _mode = RecorderMode.Idle;
        _targetLabel = "Sin grabación activa";
        _recordedWindowBaseLabel = string.Empty;
        _startedAt = null;
        _recordedWindowHandle = 0;
        _lastOutputPath = null;
        _windowTracker.WatchWindow(0);

        PublishState();

        bool hasFile = !string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath);
        if (result.Success && hasFile && !string.IsNullOrWhiteSpace(outputPath))
        {
            double? durationSec = result.SavedDurationSeconds ?? (elapsed.TotalSeconds > 0 ? elapsed.TotalSeconds : null);
            ClipSaved?.Invoke(this, new ClipSavedEventArgs(outputPath, durationSec));
        }

        string title = result.Success
            ? (result.WasInterrupted ? $"Grabación detenida ({durationText})" : $"Grabación finalizada ({durationText})")
            : "Error al detener";
        string message = result.Success
            ? (result.WasInterrupted ? result.Message : reasonMessage)
            : result.Message;
        OverlayTone tone = result.Success
            ? (result.WasInterrupted ? OverlayTone.Warning : OverlayTone.Success)
            : OverlayTone.Warning;

        Notify(
            title,
            message,
            isError: !result.Success,
            result.Success ? SoundCue.StopRecording : SoundCue.Error,
            targetPath: result.Success ? (hasFile ? outputPath : _configService.Current.OutputDirectory) : null,
            targetIsFile: hasFile,
            tone: tone);
    }

    private static bool ValidateOutputStorage(string folder, long minFreeBytes, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            errorMessage = "Configura una carpeta de salida válida en Atajos y General.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(folder);
            Directory.CreateDirectory(fullPath);
        }
        catch (Exception ex)
        {
            errorMessage = $"No se pudo acceder a la carpeta de salida ({ex.Message}).";
            return false;
        }

        try
        {
            string? root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrWhiteSpace(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < minFreeBytes)
                {
                    long minMb = minFreeBytes / (1024L * 1024L);
                    errorMessage = $"No hay suficiente espacio libre en {drive.Name.TrimEnd('\\')} (se requieren al menos {minMb} MB).";
                    return false;
                }
            }
        }
        catch
        {
            // No bloquear si el sistema de archivos no informa espacio libre (p. ej. unidades virtuales).
        }

        return true;
    }

    private string BuildOutputPath(string prefix)
    {
        string folder = _configService.Current.OutputDirectory;
        ConfigService.EnsureOutputDirectoryExists(folder);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string candidate = Path.Combine(folder, $"MaiTape_{prefix}_{stamp}.mp4");
        int suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, $"MaiTape_{prefix}_{stamp}_{suffix}.mp4");
            suffix++;
        }

        return candidate;
    }

    private async void OnHotkeyPressed(object? sender, HotkeyAction action)
    {
        if (_disposed) return;

        try
        {
            switch (action)
            {
                case HotkeyAction.SaveReplay:
                    await SaveReplayClipAsync();
                    break;
                case HotkeyAction.ToggleFullscreen:
                    await ToggleFullscreenAsync();
                    break;
                case HotkeyAction.ToggleActiveWindow:
                    await ToggleActiveWindowAsync();
                    break;
                case HotkeyAction.ToggleSelectedWindow:
                    if (_mode == RecorderMode.RecordingSelectedWindow)
                    {
                        await ToggleSelectedWindowAsync();
                    }
                    else
                    {
                        RaiseWindowPickerRequested();
                    }
                    break;
                case HotkeyAction.ToggleOverlay:
                    RaiseOverlayToggleRequested();
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar si se cerró la aplicación durante la acción.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("RecorderCoordinator.OnHotkeyPressed", ex);
        }
    }

    private async void OnForegroundWindowChanged(object? sender, WindowInfo? info)
    {
        if (_disposed || _mode != RecorderMode.RecordingActiveWindow || _recordedWindowHandle == 0)
        {
            return;
        }

        if (info is not null && IsIgnoredForegroundWindow(info.Handle))
        {
            return;
        }

        try
        {
            if (info is null && NativeMethods.IsIconic(_recordedWindowHandle))
            {
                await _gate.WaitAsync();
                try
                {
                    if (_mode == RecorderMode.RecordingActiveWindow && NativeMethods.IsIconic(_recordedWindowHandle))
                    {
                        await StopRecordingInternalAsync("La ventana activa se minimizó. Grabación detenida.");
                    }
                }
                finally
                {
                    _gate.Release();
                }
                return;
            }

            // Si cambió el foco a otra ventana real distinta a la grabada, detenemos automáticamente.
            if (info is not null && info.Handle != _recordedWindowHandle)
            {
                await _gate.WaitAsync();
                try
                {
                    if (_mode == RecorderMode.RecordingActiveWindow && info.Handle != _recordedWindowHandle)
                    {
                        await StopRecordingInternalAsync($"Ventana activa cambió a \"{info.Title}\". Grabación detenida.");
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar al cerrar.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("RecorderCoordinator.OnForegroundWindowChanged", ex);
        }
    }

    private async void OnWatchedWindowClosed(object? sender, nint closedHandle)
    {
        if (_disposed || _recordedWindowHandle == 0 || closedHandle != _recordedWindowHandle)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync();
            try
            {
                if (_mode is RecorderMode.RecordingActiveWindow or RecorderMode.RecordingSelectedWindow
                    && _recordedWindowHandle == closedHandle)
                {
                    await StopRecordingInternalAsync("La ventana grabada se cerró. Grabación detenida.");
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar al cerrar.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("RecorderCoordinator.OnWatchedWindowClosed", ex);
        }
    }

    private async void OnWatchedWindowMinimizedChanged(object? sender, (nint Handle, bool IsMinimized) args)
    {
        if (_disposed || _recordedWindowHandle == 0 || args.Handle != _recordedWindowHandle)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync();
            try
            {
                if (_recordedWindowHandle != args.Handle)
                {
                    return;
                }

                if (_mode == RecorderMode.RecordingActiveWindow && args.IsMinimized)
                {
                    await StopRecordingInternalAsync("La ventana activa se minimizó. Grabación detenida.");
                }
                else if (_mode == RecorderMode.RecordingSelectedWindow)
                {
                    _targetLabel = args.IsMinimized
                        ? $"{_recordedWindowBaseLabel} · Minimizada"
                        : _recordedWindowBaseLabel;
                    PublishState();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar al cerrar.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("RecorderCoordinator.OnWatchedWindowMinimizedChanged", ex);
        }
    }

    private void OnEngineUnexpectedlyStopped(object? sender, string reason)
    {
        if (_disposed) return;

        if (_syncContext is not null)
        {
            _syncContext.Post(_ => _ = HandleUnexpectedStopAsync(reason), null);
        }
        else
        {
            _ = HandleUnexpectedStopAsync(reason);
        }
    }

    private async Task HandleUnexpectedStopAsync(string reason)
    {
        if (_disposed) return;

        await _gate.WaitAsync();
        try
        {
            if (_mode != RecorderMode.Idle)
            {
                await StopRecordingInternalAsync(reason);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnEngineReplayUnexpectedlyStopped(object? sender, string reason)
    {
        if (_disposed) return;

        if (_syncContext is not null)
        {
            _syncContext.Post(_ => _ = HandleReplayUnexpectedStopAsync(reason), null);
        }
        else
        {
            _ = HandleReplayUnexpectedStopAsync(reason);
        }
    }

    private async Task HandleReplayUnexpectedStopAsync(string reason)
    {
        if (_disposed) return;

        await _gate.WaitAsync();
        try
        {
            if (_isReplayArmed)
            {
                _isReplayArmed = false;
                PublishState();
            }

            if (_configService.Current.ReplayBuffer.Enabled)
            {
                ScheduleReplayRecovery(TimeSpan.FromSeconds(2), remainingAttempts: 4, silent: false, lastFailureReason: reason);
            }
            else
            {
                Notify("Clip instantáneo detenido", reason, isError: true, SoundCue.Error, tone: OverlayTone.Warning);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void PublishState()
    {
        RecorderSnapshot snapshot = CurrentSnapshot;
        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed)
                {
                    StateChanged?.Invoke(this, snapshot);
                }
            }, null);
            return;
        }

        StateChanged?.Invoke(this, snapshot);
    }

    private void RaiseWindowPickerRequested()
    {
        if (_disposed) return;

        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed)
                {
                    WindowPickerRequested?.Invoke(this, EventArgs.Empty);
                }
            }, null);
            return;
        }

        WindowPickerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseOverlayToggleRequested()
    {
        if (_disposed) return;

        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed)
                {
                    OverlayToggleRequested?.Invoke(this, EventArgs.Empty);
                }
            }, null);
            return;
        }

        OverlayToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseRecordingStarting()
    {
        if (_disposed) return;

        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Send(_ =>
            {
                if (!_disposed)
                {
                    RecordingStarting?.Invoke(this, EventArgs.Empty);
                }
            }, null);
            return;
        }

        RecordingStarting?.Invoke(this, EventArgs.Empty);
    }

    private void Notify(
        string title,
        string message,
        bool isError = false,
        SoundCue sound = SoundCue.None,
        string? targetPath = null,
        bool targetIsFile = false,
        OverlayTone tone = OverlayTone.Info,
        bool showOverlay = true)
    {
        var payload = new NotificationPayload(title, message, isError, sound, targetPath, targetIsFile, tone, showOverlay);
        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed)
                {
                    NotificationRequested?.Invoke(this, payload);
                }
            }, null);
            return;
        }

        NotificationRequested?.Invoke(this, payload);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelReplayRecovery();

        _hotkeyManager.HotkeyPressed -= OnHotkeyPressed;
        _windowTracker.ForegroundWindowChanged -= OnForegroundWindowChanged;
        _windowTracker.WatchedWindowClosed -= OnWatchedWindowClosed;
        _windowTracker.WatchedWindowMinimizedChanged -= OnWatchedWindowMinimizedChanged;
        _engine.RecordingUnexpectedlyStopped -= OnEngineUnexpectedlyStopped;
        _engine.ReplayBufferUnexpectedlyStopped -= OnEngineReplayUnexpectedlyStopped;

        if (_mode != RecorderMode.Idle)
        {
            try
            {
                _engine.StopRecordingAsync().Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Ignorar errores al cerrar la aplicación.
            }
        }

        _engine.Dispose();
        _gate.Dispose();
    }
}
