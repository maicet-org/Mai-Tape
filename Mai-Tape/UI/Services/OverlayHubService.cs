using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;
using MaiTape.UI.ViewModels;

namespace MaiTape.UI.Services;

public sealed class OverlayHubService
{
    private readonly Dispatcher _dispatcher;
    private OverlayHubWindow? _activeOverlay;

    public bool IsOpen => _activeOverlay is not null;

    public OverlayHubService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Toggle(
        MainViewModel viewModel,
        RecorderCoordinator coordinator,
        ConfigService configService,
        Action openMainWindow)
    {
        void ToggleCore()
        {
            if (_activeOverlay is not null)
            {
                _activeOverlay.CloseWithFade(restoreFocus: true);
                return;
            }

            nint prevHwnd = CaptureExternalForegroundHandle();
            WindowInfo? prevInfo = prevHwnd != 0
                ? WindowEnumerator.GetWindowInfo(prevHwnd, includeIcon: false)
                : null;

            var overlay = new OverlayHubWindow(viewModel, coordinator, configService, openMainWindow, prevHwnd, prevInfo);
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeOverlay, overlay))
                {
                    _activeOverlay = null;
                }
            };

            _activeOverlay = overlay;
            overlay.ShowAndFocus();
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            ToggleCore();
        }
        else
        {
            _dispatcher.BeginInvoke(ToggleCore);
        }
    }

    public void CloseImmediate()
    {
        void CloseCore()
        {
            if (_activeOverlay is not null)
            {
                OverlayHubWindow overlay = _activeOverlay;
                _activeOverlay = null;
                try
                {
                    overlay.CloseImmediate(restoreFocus: false);
                }
                catch
                {
                    // Ignorar si ya fue cerrado.
                }
            }
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            CloseCore();
        }
        else
        {
            try
            {
                _dispatcher.Invoke(CloseCore);
            }
            catch
            {
                // Ignorar si el dispatcher está cerrándose.
            }
        }
    }

    private static nint CaptureExternalForegroundHandle()
    {
        nint hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == 0)
        {
            return 0;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root != 0)
        {
            hwnd = root;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if ((int)pid == Environment.ProcessId)
        {
            return 0;
        }

        return NativeMethods.IsWindow(hwnd) ? hwnd : 0;
    }
}
