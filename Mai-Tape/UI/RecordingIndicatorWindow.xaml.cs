using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;

namespace MaiTape.UI;

public partial class RecordingIndicatorWindow : Window
{
    private readonly DispatcherTimer _elapsedTimer;
    private DateTimeOffset? _startedAt;
    private OverlayCorner _corner = OverlayCorner.TopRight;
    private nint _targetWindowHandle;
    private bool _wasManuallyPositioned;
    private bool _isDragging;
    private int _dragOffsetX;
    private int _dragOffsetY;
    private bool _isClosed;

    public event EventHandler? StopRequested;
    public event EventHandler? OpenOverlayRequested;

    public RecordingIndicatorWindow()
    {
        InitializeComponent();

        _elapsedTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _elapsedTimer.Tick += (_, _) => UpdateElapsedText();

        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;
        Closed += OnWindowClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            _ = NativeMethods.SetWindowLong(
                hwnd,
                NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);

            _ = NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        }
    }

    public void UpdateState(
        DateTimeOffset? startedAt,
        string targetLabel,
        RecorderMode mode,
        OverlayCorner corner,
        string overlayHotkeyDisplay,
        nint targetWindowHandle)
    {
        if (_isClosed)
        {
            return;
        }

        bool cornerChanged = _corner != corner;
        bool targetChanged = _targetWindowHandle != targetWindowHandle;

        _startedAt = startedAt;
        _corner = corner;
        _targetWindowHandle = targetWindowHandle;

        if (mode == RecorderMode.RecordingSelectedWindow)
        {
            string label = string.IsNullOrWhiteSpace(targetLabel) ? "Ventana elegida" : targetLabel;
            SeparatorDot.Visibility = Visibility.Visible;
            ModeHintText.Visibility = Visibility.Visible;
            ModeHintText.Text = label;
            ModeHintText.ToolTip = label;
        }
        else
        {
            SeparatorDot.Visibility = Visibility.Collapsed;
            ModeHintText.Visibility = Visibility.Collapsed;
            ModeHintText.Text = string.Empty;
            ModeHintText.ToolTip = null;
        }

        OverlayButton.ToolTip = string.IsNullOrWhiteSpace(overlayHotkeyDisplay) || overlayHotkeyDisplay == "Sin asignar"
            ? "Abrir overlay"
            : $"Abrir overlay ({overlayHotkeyDisplay})";

        UpdateElapsedText();

        if (_startedAt.HasValue)
        {
            if (!_elapsedTimer.IsEnabled)
            {
                _elapsedTimer.Start();
            }
        }
        else
        {
            _elapsedTimer.Stop();
        }

        if (cornerChanged)
        {
            _wasManuallyPositioned = false;
        }

        if (IsLoaded && !_wasManuallyPositioned && (cornerChanged || targetChanged))
        {
            PositionAtCorner();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateElapsedText();
        if (!_wasManuallyPositioned)
        {
            PositionAtCorner();
        }

        if (_startedAt.HasValue && !_elapsedTimer.IsEnabled)
        {
            _elapsedTimer.Start();
        }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded && !_isClosed && !_wasManuallyPositioned && !_isDragging)
        {
            PositionAtCorner();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _elapsedTimer.Stop();
        try
        {
            PulseStoryboard.Storyboard.Stop(RecordingDot);
        }
        catch
        {
            // Ignorar si el storyboard ya fue detenido.
        }
    }

    private void UpdateElapsedText()
    {
        if (!_startedAt.HasValue)
        {
            ElapsedText.Text = "00:00";
            return;
        }

        TimeSpan elapsed = DateTimeOffset.UtcNow - _startedAt.Value;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        ElapsedText.Text = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"hh\:mm\:ss")
            : elapsed.ToString(@"mm\:ss");
    }

    private void PositionAtCorner()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        nint hMonitor = ResolveTargetMonitor();

        if (hMonitor != 0 && hwnd != 0)
        {
            var info = new NativeMethods.MONITORINFOEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
            };

            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
            {
                double scaleX = 1.0;
                double scaleY = 1.0;
                if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0
                    && dpiX > 0 && dpiY > 0)
                {
                    scaleX = dpiX / 96.0;
                    scaleY = dpiY / 96.0;
                }
                else
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(this);
                    scaleX = dpi.DpiScaleX;
                    scaleY = dpi.DpiScaleY;
                }

                int widthPx = Math.Max(1, (int)Math.Round(ActualWidth * scaleX));
                int heightPx = Math.Max(1, (int)Math.Round(ActualHeight * scaleY));
                int marginPx = (int)Math.Round(8.0 * Math.Max(scaleX, scaleY));

                NativeMethods.RECT work = info.rcWork;
                int x = _corner switch
                {
                    OverlayCorner.TopLeft or OverlayCorner.BottomLeft => work.Left + marginPx,
                    _ => work.Right - widthPx - marginPx
                };
                int y = _corner switch
                {
                    OverlayCorner.TopLeft or OverlayCorner.TopRight => work.Top + marginPx,
                    _ => work.Bottom - heightPx - marginPx
                };

                _ = NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOPMOST,
                    x,
                    y,
                    widthPx,
                    heightPx,
                    NativeMethods.SWP_NOACTIVATE);
                return;
            }
        }

        Rect workArea = SystemParameters.WorkArea;
        const double edgeOffset = 8.0;

        Left = _corner switch
        {
            OverlayCorner.TopLeft or OverlayCorner.BottomLeft => workArea.Left + edgeOffset,
            _ => workArea.Right - ActualWidth - edgeOffset
        };
        Top = _corner switch
        {
            OverlayCorner.TopLeft or OverlayCorner.TopRight => workArea.Top + edgeOffset,
            _ => workArea.Bottom - ActualHeight - edgeOffset
        };
    }

    private nint ResolveTargetMonitor()
    {
        if (_targetWindowHandle != 0 && NativeMethods.IsWindow(_targetWindowHandle))
        {
            nint mon = NativeMethods.MonitorFromWindow(_targetWindowHandle, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (mon != 0)
            {
                return mon;
            }
        }

        if (NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
        {
            nint mon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (mon != 0)
            {
                return mon;
            }
        }

        return 0;
    }

    private void OnPillMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsFromButton(e.OriginalSource))
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0
            || !NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)
            || !NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
        {
            return;
        }

        _isDragging = true;
        _dragOffsetX = cursor.X - rect.Left;
        _dragOffsetY = cursor.Y - rect.Top;
        PillBorder.CaptureMouse();
        e.Handled = true;
    }

    private void OnPillMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0
            || !NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)
            || !NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
        {
            return;
        }

        int newX = cursor.X - _dragOffsetX;
        int newY = cursor.Y - _dragOffsetY;
        _wasManuallyPositioned = true;

        _ = NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            newX,
            newY,
            rect.Width,
            rect.Height,
            NativeMethods.SWP_NOACTIVATE);
    }

    private void OnPillMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        PillBorder.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnPillLostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDragging = false;
    }

    private void OnOverlayClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenOverlayRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StopRequested?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsFromButton(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
