using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;

namespace MaiTape.UI.Services;

public sealed class RecordingIndicatorService
{
    private readonly Dispatcher _dispatcher;
    private RecordingIndicatorWindow? _activeWindow;

    public event EventHandler? StopRequested;
    public event EventHandler? OpenOverlayRequested;

    public RecordingIndicatorService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void SyncState(
        RecorderSnapshot snapshot,
        bool showIndicator,
        OverlayCorner corner,
        string overlayHotkeyDisplay)
    {
        // Regla estricta: visible únicamente en modos de grabación de ventana, nunca en pantalla completa.
        bool shouldShow = showIndicator
            && (snapshot.Mode == RecorderMode.RecordingActiveWindow
                || snapshot.Mode == RecorderMode.RecordingSelectedWindow);

        void Apply()
        {
            if (!shouldShow)
            {
                CloseCore();
                return;
            }

            if (_activeWindow is null)
            {
                var window = new RecordingIndicatorWindow();
                window.StopRequested += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);
                window.OpenOverlayRequested += (_, _) => OpenOverlayRequested?.Invoke(this, EventArgs.Empty);
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeWindow, window))
                    {
                        _activeWindow = null;
                    }
                };

                _activeWindow = window;
                window.UpdateState(
                    snapshot.StartedAt,
                    snapshot.TargetLabel,
                    snapshot.Mode,
                    corner,
                    overlayHotkeyDisplay,
                    snapshot.TargetWindowHandle);
                window.Show();
                return;
            }

            _activeWindow.UpdateState(
                snapshot.StartedAt,
                snapshot.TargetLabel,
                snapshot.Mode,
                corner,
                overlayHotkeyDisplay,
                snapshot.TargetWindowHandle);
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _dispatcher.BeginInvoke(Apply);
        }
    }

    public void HideImmediate()
    {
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

    private void CloseCore()
    {
        if (_activeWindow is not null)
        {
            RecordingIndicatorWindow window = _activeWindow;
            _activeWindow = null;
            try
            {
                window.Close();
            }
            catch
            {
                // Ignorar si la ventana ya fue cerrada.
            }
        }
    }
}
