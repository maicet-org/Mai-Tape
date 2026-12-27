using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;

namespace MaiTape.UI.Services;

public enum OverlayToastIcon
{
    None,
    Compress,
    Copy,
    Folder,
    Check
}

public sealed record OverlayToastAction(
    OverlayToastIcon Icon,
    Action Callback,
    string ToolTip,
    bool CloseOnInvoke = true,
    OverlayToastIcon InvokedIcon = OverlayToastIcon.None,
    string? InvokedToolTip = null,
    bool IsBlocked = false,
    string? BlockedMessage = null);

public sealed class OverlayToastService
{
    private readonly Dispatcher _dispatcher;
    private OverlayToastWindow? _activeToast;

    public OverlayToastService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Show(
        string title,
        string message,
        OverlayTone tone,
        OverlayCorner corner,
        string? targetPath = null,
        bool targetIsFile = false,
        IReadOnlyList<OverlayToastAction>? actions = null)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_activeToast is not null)
            {
                _activeToast.Close();
                _activeToast = null;
            }

            var toast = new OverlayToastWindow(title, message, tone, corner, targetPath, targetIsFile, actions);
            toast.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeToast, toast))
                {
                    _activeToast = null;
                }
            };

            _activeToast = toast;
            toast.Show();
        });
    }

    public void UpdateActionBlockedState(OverlayToastIcon icon, bool isBlocked, string? blockedMessage = null)
    {
        _dispatcher.BeginInvoke(() =>
        {
            _activeToast?.UpdateActionBlockedState(icon, isBlocked, blockedMessage);
        });
    }

    public void CloseCurrentImmediate()
    {
        void CloseCore()
        {
            if (_activeToast is not null)
            {
                try { _activeToast.Close(); } catch { }
                _activeToast = null;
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

    public void CloseCurrent()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _activeToast?.Close();
            _activeToast = null;
        });
    }
}
