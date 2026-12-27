using System.IO;
using System.Windows;
using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.Encoding;
using MaiTape.Core.PostProcessing;
using MaiTape.Core.State;
using MaiTape.Core.System;
using MaiTape.UI;
using MaiTape.UI.Services;
using MaiTape.UI.ViewModels;

namespace MaiTape;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\MaiTape_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\MaiTape_Activate_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitHandle;

    private ConfigService? _configService;
    private HotkeyManager? _hotkeyManager;
    private ActiveWindowTracker? _windowTracker;
    private RecorderCoordinator? _coordinator;
    private TrayService? _trayService;
    private OverlayToastService? _overlayToastService;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private WindowPickerWindow? _activeWindowPicker;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            TrySignalExistingInstance();
            Shutdown(0);
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.RestoreAndActivate()),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _configService = new ConfigService();
        StartupManager.SyncIfEnabled(_configService.Current.StartWithWindows);
        _hotkeyManager = new HotkeyManager();
        _windowTracker = new ActiveWindowTracker(Dispatcher);
        _windowTracker.Start();

        var engine = new MediaFoundationRecorderEngine();
        _coordinator = new RecorderCoordinator(_configService, _hotkeyManager, _windowTracker, engine);

        var clipsService = new ClipsLibraryService();
        var discordCompressor = new DiscordCompressor();
        var updateService = new UpdateService();
        _overlayToastService = new OverlayToastService(Dispatcher);
        _mainViewModel = new MainViewModel(_configService, _coordinator, _windowTracker, clipsService, _overlayToastService, discordCompressor, updateService, ExitApplication);
        _mainWindow = new MainWindow(_mainViewModel, _configService);

        _trayService = new TrayService();
        _trayService.OpenWindowRequested += (_, _) => _mainWindow.RestoreAndActivate();
        _trayService.ToggleReplayRequested += async (_, _) =>
            await _coordinator.SetReplayBufferAsync(!_coordinator.CurrentSnapshot.IsReplayArmed);
        _trayService.OpenClipsFolderRequested += (_, _) =>
            ClipsLibraryService.OpenFolder(_configService.Current.OutputDirectory);
        _trayService.ExitRequested += (_, _) => ExitApplication();

        _coordinator.StateChanged += (_, snapshot) => _trayService.UpdateState(snapshot);
        _coordinator.RecordingStarting += (_, _) => _overlayToastService.CloseCurrentImmediate();
        _coordinator.WindowPickerRequested += OnWindowPickerRequested;
        _coordinator.NotificationRequested += (_, payload) =>
        {
            bool isRecording = _coordinator.CurrentSnapshot.Mode != RecorderMode.Idle;
            if (isRecording)
            {
                return;
            }

            _trayService.PlayFeedback(payload.Sound, _configService.Current.PlayFeedbackSounds, _configService.Current.NotificationSoundPack);
            if (_configService.Current.ShowNotifications && payload.ShowOverlay)
            {
                IReadOnlyList<OverlayToastAction>? actions = null;
                if (payload.TargetIsFile && !string.IsNullOrWhiteSpace(payload.TargetPath) && File.Exists(payload.TargetPath))
                {
                    actions = _mainViewModel.BuildClipToastActions(payload.TargetPath, includeDiscordCompress: true);
                }

                _overlayToastService.Show(
                    payload.Title,
                    payload.Message,
                    payload.Tone,
                    _configService.Current.OverlayCorner,
                    payload.TargetPath,
                    payload.TargetIsFile,
                    actions);
            }
        };

        await _coordinator.InitializeAsync();
        _trayService.UpdateState(_coordinator.CurrentSnapshot);

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            || _configService.Current.StartMinimizedToTray;

        MainWindow = _mainWindow;
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void OnWindowPickerRequested(object? sender, EventArgs e)
    {
        if (_activeWindowPicker is not null)
        {
            try { _activeWindowPicker.Close(); } catch { }
            _activeWindowPicker = null;
            return;
        }

        if (_coordinator is null || _mainViewModel is null)
        {
            return;
        }

        var picker = new WindowPickerWindow();
        _activeWindowPicker = picker;
        picker.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindowPicker, picker))
            {
                _activeWindowPicker = null;
            }
        };
        picker.WindowSelected += (_, picked) =>
        {
            _mainViewModel.SelectedWindow = picked;
            _ = _coordinator.StartSelectedWindowAsync(picked);
        };
        picker.ShowAndFocus();
    }

    private void ExitApplication()
    {
        _mainWindow?.ForceClose();
        Shutdown(0);
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using EventWaitHandle existing = EventWaitHandle.OpenExisting(ActivateEventName);
            existing.Set();
        }
        catch
        {
            // Ignorar si la otra instancia está cerrándose en este instante.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLogger.Log("DispatcherUnhandledException", e.Exception);
        e.Handled = true;

        if (_overlayToastService is not null && _configService?.Current.ShowNotifications == true)
        {
            _overlayToastService.Show(
                "Error inesperado",
                "Ocurrió un problema interno. Se registró el detalle en %AppData%\\Mai-Tape\\logs\\error.log.",
                OverlayTone.Warning,
                _configService.Current.OverlayCorner);
        }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            CrashLogger.Log("AppDomain.UnhandledException", ex);
        }
        else
        {
            CrashLogger.LogMessage("AppDomain.UnhandledException", e.ExceptionObject?.ToString() ?? "Excepción desconocida.");
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLogger.Log("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        _activateWaitHandle?.Unregister(null);
        _activateEvent?.Dispose();

        try { _activeWindowPicker?.Close(); } catch { }
        _activeWindowPicker = null;

        _overlayToastService?.CloseCurrent();
        _trayService?.Dispose();
        _mainViewModel?.Dispose();
        _coordinator?.Dispose();
        _windowTracker?.Dispose();
        _hotkeyManager?.Dispose();

        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignorar si no poseemos el mutex (ej. segunda instancia que cerró rápido).
            }

            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
