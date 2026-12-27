using System.Windows.Threading;

namespace MaiTape.Core.System;

public sealed class ActiveWindowTracker : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.WinEventDelegate _winEventCallback;
    private readonly DispatcherTimer _watchedWindowTimer;

    private nint _hookHandle;
    private nint _watchedHandle;
    private bool _watchedWasMinimized;
    private bool _disposed;

    public WindowInfo? CurrentForegroundWindow { get; private set; }

    public event EventHandler<WindowInfo?>? ForegroundWindowChanged;
    public event EventHandler<nint>? WatchedWindowClosed;
    public event EventHandler<(nint Handle, bool IsMinimized)>? WatchedWindowMinimizedChanged;

    public ActiveWindowTracker(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        // Mantener referencia viva en el campo evita que el GC recolecte el delegado nativo.
        _winEventCallback = OnWinEvent;

        _watchedWindowTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _watchedWindowTimer.Tick += OnWatchedTimerTick;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hookHandle != 0) return;

        _hookHandle = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            0,
            _winEventCallback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);

        RefreshForegroundNow();
    }

    public void Stop()
    {
        if (_hookHandle != 0)
        {
            _ = NativeMethods.UnhookWinEvent(_hookHandle);
            _hookHandle = 0;
        }

        WatchWindow(0);
    }

    public void WatchWindow(nint hwnd)
    {
        _watchedHandle = hwnd;
        _watchedWasMinimized = hwnd != 0 && NativeMethods.IsIconic(hwnd);
        if (hwnd != 0 && !_disposed)
        {
            _watchedWindowTimer.Start();
        }
        else
        {
            _watchedWindowTimer.Stop();
        }
    }

    public void RefreshForegroundNow()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        UpdateForeground(fg);
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            return;
        }

        _dispatcher.BeginInvoke(() => UpdateForeground(hwnd));
    }

    private void UpdateForeground(nint hwnd)
    {
        if (_disposed) return;

        if (hwnd == 0)
        {
            hwnd = NativeMethods.GetForegroundWindow();
        }

        WindowInfo? info = hwnd != 0 ? WindowEnumerator.GetWindowInfo(hwnd, includeIcon: false) : null;
        CurrentForegroundWindow = info;
        ForegroundWindowChanged?.Invoke(this, info);
    }

    private void OnWatchedTimerTick(object? sender, EventArgs e)
    {
        if (_watchedHandle == 0)
        {
            _watchedWindowTimer.Stop();
            return;
        }

        if (!NativeMethods.IsWindow(_watchedHandle))
        {
            nint closed = _watchedHandle;
            WatchWindow(0);
            WatchedWindowClosed?.Invoke(this, closed);
            return;
        }

        bool isMinimized = NativeMethods.IsIconic(_watchedHandle);
        if (isMinimized != _watchedWasMinimized)
        {
            _watchedWasMinimized = isMinimized;
            WatchedWindowMinimizedChanged?.Invoke(this, (_watchedHandle, isMinimized));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _watchedWindowTimer.Tick -= OnWatchedTimerTick;
        Stop();
    }
}
