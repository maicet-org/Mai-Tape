using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;
using MaiTape.UI.ViewModels;

namespace MaiTape.UI;

public partial class OverlayHubWindow : Window
{
    private const double EdgeMargin = 16.0;
    private const double TopBarSafeY = 64.0;
    private const double DragClampMargin = 12.0;

    private readonly MainViewModel _viewModel;
    private readonly RecorderCoordinator _coordinator;
    private readonly ConfigService _configService;
    private readonly Action _openMainWindow;
    private readonly nint _previousForegroundHwnd;
    private readonly WindowInfo? _previousForegroundWindow;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _feedbackTimer;

    private bool _deactivateArmed;
    private bool _isClosing;
    private bool _restoreFocusOnClose = true;
    private nint _ownHwnd;
    private int _topZIndex = 10;

    private Border? _draggingWidget;
    private string? _draggingWidgetKey;
    private Point _dragStartCanvasPoint;
    private double _dragStartLeft;
    private double _dragStartTop;

    public OverlayHubWindow(
        MainViewModel viewModel,
        RecorderCoordinator coordinator,
        ConfigService configService,
        Action openMainWindow,
        nint previousForegroundHwnd,
        WindowInfo? previousForegroundWindow)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _coordinator = coordinator;
        _configService = configService;
        _openMainWindow = openMainWindow;
        _previousForegroundHwnd = previousForegroundHwnd;
        _previousForegroundWindow = previousForegroundWindow;

        DataContext = viewModel;

        _clockTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _feedbackTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(2.6)
        };
        _feedbackTimer.Tick += (_, _) =>
        {
            _feedbackTimer.Stop();
            FeedbackBorder.Visibility = Visibility.Collapsed;
        };

        UpdateClock();
        UpdateContextLabel();
        ApplySavedVisibility();

        _coordinator.StateChanged += OnCoordinatorStateChanged;
        Loaded += OnLoaded;
        Closed += OnWindowClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _ownHwnd = new WindowInteropHelper(this).Handle;
        if (_ownHwnd != 0)
        {
            int exStyle = NativeMethods.GetWindowLong(_ownHwnd, NativeMethods.GWL_EXSTYLE);
            _ = NativeMethods.SetWindowLong(
                _ownHwnd,
                NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_TOOLWINDOW);

            _ = NativeMethods.SetWindowDisplayAffinity(_ownHwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            _coordinator.RegisterIgnoredForegroundWindow(_ownHwnd);
            PositionOnCursorMonitor(_ownHwnd);
        }
    }

    public void ShowAndFocus()
    {
        _viewModel.RefreshClips();
        Show();

        if (_ownHwnd != 0)
        {
            PositionOnCursorMonitor(_ownHwnd);
            _ = NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            _ = NativeMethods.BringWindowToTop(_ownHwnd);
            _ = NativeMethods.SetForegroundWindow(_ownHwnd);
        }

        Activate();
        Focus();
        _deactivateArmed = true;
    }

    public void CloseWithFade(bool restoreFocus = true)
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        _deactivateArmed = false;
        _restoreFocusOnClose = restoreFocus;

        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fadeOut);
    }

    public void CloseImmediate(bool restoreFocus = false)
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        _deactivateArmed = false;
        _restoreFocusOnClose = restoreFocus;
        Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _clockTimer.Start();
        WidgetCanvas.UpdateLayout();
        ApplyAllWidgetPositions();

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fadeIn);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _clockTimer.Stop();
        _feedbackTimer.Stop();
        _coordinator.StateChanged -= OnCoordinatorStateChanged;

        if (_ownHwnd != 0)
        {
            _coordinator.UnregisterIgnoredForegroundWindow(_ownHwnd);
            _ownHwnd = 0;
        }

        if (_restoreFocusOnClose && _previousForegroundHwnd != 0 && NativeMethods.IsWindow(_previousForegroundHwnd))
        {
            _ = NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            _ = NativeMethods.BringWindowToTop(_previousForegroundHwnd);
            _ = NativeMethods.SetForegroundWindow(_previousForegroundHwnd);
        }
    }

    private void PositionOnCursorMonitor(nint hwnd)
    {
        if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            nint hMonitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (hMonitor != 0)
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };

                if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
                {
                    NativeMethods.RECT mon = info.rcMonitor;
                    _ = NativeMethods.SetWindowPos(
                        hwnd,
                        NativeMethods.HWND_TOPMOST,
                        mon.Left,
                        mon.Top,
                        mon.Width,
                        mon.Height,
                        NativeMethods.SWP_NOACTIVATE);
                    return;
                }
            }
        }

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
    }

    private void ApplySavedVisibility()
    {
        OverlaySettings settings = _configService.Current.Overlay;

        CaptureWidgetToggle.IsChecked = settings.ShowCaptureWidget;
        AudioWidgetToggle.IsChecked = settings.ShowAudioWidget;
        ClipsWidgetToggle.IsChecked = settings.ShowClipsWidget;

        CaptureWidget.Visibility = settings.ShowCaptureWidget ? Visibility.Visible : Visibility.Collapsed;
        AudioWidget.Visibility = settings.ShowAudioWidget ? Visibility.Visible : Visibility.Collapsed;
        ClipsWidget.Visibility = settings.ShowClipsWidget ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyAllWidgetPositions()
    {
        ApplyWidgetPosition("Capture", CaptureWidget, _configService.Current.Overlay.CapturePosition);
        ApplyWidgetPosition("Audio", AudioWidget, _configService.Current.Overlay.AudioPosition);
        ApplyWidgetPosition("Clips", ClipsWidget, _configService.Current.Overlay.ClipsPosition);
    }

    private void ApplyWidgetPosition(string key, Border widget, OverlayWidgetPosition saved)
    {
        if (widget.Visibility != Visibility.Visible)
        {
            return;
        }

        widget.UpdateLayout();
        (double w, double h) = MeasureWidgetSize(key, widget);
        (double canvasW, double canvasH) = GetCanvasSize();

        double x;
        double y;
        if (saved.X.HasValue && saved.Y.HasValue)
        {
            x = saved.X.Value;
            y = saved.Y.Value;
        }
        else
        {
            (x, y) = GetDefaultWidgetPosition(key, w, h, canvasW, canvasH);
        }

        SetClampedWidgetPosition(widget, x, y, w, h, canvasW, canvasH);
    }

    private static (double X, double Y) GetDefaultWidgetPosition(string key, double w, double h, double canvasW, double canvasH)
        => key switch
        {
            "Capture" => (EdgeMargin, TopBarSafeY),
            "Audio" => (EdgeMargin, Math.Max(TopBarSafeY, canvasH - h - EdgeMargin)),
            "Clips" => (Math.Max(DragClampMargin, canvasW - w - EdgeMargin), TopBarSafeY),
            _ => (EdgeMargin, TopBarSafeY)
        };

    private static (double Width, double Height) MeasureWidgetSize(string key, Border widget)
    {
        double fallbackW = key switch
        {
            "Capture" => 268,
            "Audio" => 256,
            "Clips" => 310,
            _ => 260
        };
        double fallbackH = key switch
        {
            "Capture" => 170,
            "Audio" => 136,
            "Clips" => 180,
            _ => 150
        };

        double w = widget.ActualWidth > 1 ? widget.ActualWidth : (!double.IsNaN(widget.Width) ? widget.Width : fallbackW);
        double h = widget.ActualHeight > 1 ? widget.ActualHeight : fallbackH;
        return (w, h);
    }

    private (double Width, double Height) GetCanvasSize()
    {
        double w = WidgetCanvas.ActualWidth > 1 ? WidgetCanvas.ActualWidth : (ActualWidth > 1 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double h = WidgetCanvas.ActualHeight > 1 ? WidgetCanvas.ActualHeight : (ActualHeight > 1 ? ActualHeight : SystemParameters.PrimaryScreenHeight);
        return (w, h);
    }

    private static void SetClampedWidgetPosition(Border widget, double x, double y, double w, double h, double canvasW, double canvasH)
    {
        double maxX = Math.Max(DragClampMargin, canvasW - w - DragClampMargin);
        double maxY = Math.Max(TopBarSafeY, canvasH - h - DragClampMargin);

        double clampedX = Math.Clamp(x, DragClampMargin, maxX);
        double clampedY = Math.Clamp(y, TopBarSafeY, maxY);

        Canvas.SetLeft(widget, clampedX);
        Canvas.SetTop(widget, clampedY);
    }

    private Border? ResolveWidget(string? key) => key switch
    {
        "Capture" => CaptureWidget,
        "Audio" => AudioWidget,
        "Clips" => ClipsWidget,
        _ => null
    };

    private OverlayWidgetPosition? ResolveSavedPosition(string? key) => key switch
    {
        "Capture" => _configService.Current.Overlay.CapturePosition,
        "Audio" => _configService.Current.Overlay.AudioPosition,
        "Clips" => _configService.Current.Overlay.ClipsPosition,
        _ => null
    };

    private void SetWidgetVisibility(string key, bool isVisible)
    {
        OverlaySettings settings = _configService.Current.Overlay;
        switch (key)
        {
            case "Capture":
                settings.ShowCaptureWidget = isVisible;
                CaptureWidgetToggle.IsChecked = isVisible;
                CaptureWidget.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (isVisible)
                {
                    ApplyWidgetPosition(key, CaptureWidget, settings.CapturePosition);
                    BringWidgetToFront(CaptureWidget);
                }
                break;
            case "Audio":
                settings.ShowAudioWidget = isVisible;
                AudioWidgetToggle.IsChecked = isVisible;
                AudioWidget.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (isVisible)
                {
                    ApplyWidgetPosition(key, AudioWidget, settings.AudioPosition);
                    BringWidgetToFront(AudioWidget);
                }
                break;
            case "Clips":
                settings.ShowClipsWidget = isVisible;
                ClipsWidgetToggle.IsChecked = isVisible;
                ClipsWidget.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (isVisible)
                {
                    ApplyWidgetPosition(key, ClipsWidget, settings.ClipsPosition);
                    BringWidgetToFront(ClipsWidget);
                }
                break;
        }

        _configService.Save();
    }

    private void BringWidgetToFront(Border widget)
    {
        _topZIndex++;
        Panel.SetZIndex(widget, _topZIndex);
    }

    private void UpdateClock()
    {
        ClockText.Text = DateTime.Now.ToString("HH:mm");
    }

    private void UpdateContextLabel()
    {
        if (_viewModel.IsRecording)
        {
            ContextTargetLabel.Text = $"Grabando: {_viewModel.ActiveTargetLabel}";
            ContextTargetLabel.ToolTip = ContextTargetLabel.Text;
            return;
        }

        if (_previousForegroundWindow is not null)
        {
            ContextTargetLabel.Text = $"{_previousForegroundWindow.ProcessName} — {_previousForegroundWindow.Title}";
            ContextTargetLabel.ToolTip = ContextTargetLabel.Text;
        }
        else
        {
            ContextTargetLabel.Text = "Sin ventana previa detectada";
            ContextTargetLabel.ToolTip = null;
        }
    }

    private void ShowInlineFeedback(string text)
    {
        FeedbackText.Text = text;
        FeedbackBorder.Visibility = Visibility.Visible;
        _feedbackTimer.Stop();
        _feedbackTimer.Start();
    }

    private void OnWidgetCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded && !_isClosing && _draggingWidget is null)
        {
            ApplyAllWidgetPositions();
        }
    }

    private void OnWidgetPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border widget)
        {
            BringWidgetToFront(widget);
        }
    }

    private void OnWidgetHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsFromButton(e.OriginalSource))
        {
            return;
        }

        if (sender is not FrameworkElement header || header.Tag is not string key)
        {
            return;
        }

        Border? widget = ResolveWidget(key);
        if (widget is null)
        {
            return;
        }

        BringWidgetToFront(widget);

        double currentLeft = Canvas.GetLeft(widget);
        double currentTop = Canvas.GetTop(widget);
        if (double.IsNaN(currentLeft)) currentLeft = 0;
        if (double.IsNaN(currentTop)) currentTop = TopBarSafeY;

        _draggingWidget = widget;
        _draggingWidgetKey = key;
        _dragStartCanvasPoint = e.GetPosition(WidgetCanvas);
        _dragStartLeft = currentLeft;
        _dragStartTop = currentTop;

        header.CaptureMouse();
        e.Handled = true;
    }

    private void OnWidgetHeaderMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingWidget is null || _draggingWidgetKey is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point current = e.GetPosition(WidgetCanvas);
        double targetX = _dragStartLeft + (current.X - _dragStartCanvasPoint.X);
        double targetY = _dragStartTop + (current.Y - _dragStartCanvasPoint.Y);

        (double w, double h) = MeasureWidgetSize(_draggingWidgetKey, _draggingWidget);
        (double canvasW, double canvasH) = GetCanvasSize();
        SetClampedWidgetPosition(_draggingWidget, targetX, targetY, w, h, canvasW, canvasH);
    }

    private void OnWidgetHeaderMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingWidget is null || _draggingWidgetKey is null)
        {
            return;
        }

        FinishWidgetDrag(sender as UIElement);
        e.Handled = true;
    }

    private void OnWidgetHeaderLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_draggingWidget is not null)
        {
            FinishWidgetDrag(null);
        }
    }

    private void FinishWidgetDrag(UIElement? capturedElement)
    {
        Border? widget = _draggingWidget;
        string? key = _draggingWidgetKey;
        _draggingWidget = null;
        _draggingWidgetKey = null;

        capturedElement?.ReleaseMouseCapture();

        if (widget is not null && key is not null)
        {
            OverlayWidgetPosition? saved = ResolveSavedPosition(key);
            if (saved is not null)
            {
                double x = Canvas.GetLeft(widget);
                double y = Canvas.GetTop(widget);
                if (!double.IsNaN(x) && !double.IsNaN(y))
                {
                    saved.X = Math.Round(x, 1);
                    saved.Y = Math.Round(y, 1);
                    _configService.Save();
                }
            }
        }
    }

    private void OnWidgetToggleClick(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, CaptureWidgetToggle))
        {
            SetWidgetVisibility("Capture", CaptureWidgetToggle.IsChecked == true);
        }
        else if (ReferenceEquals(sender, AudioWidgetToggle))
        {
            SetWidgetVisibility("Audio", AudioWidgetToggle.IsChecked == true);
        }
        else if (ReferenceEquals(sender, ClipsWidgetToggle))
        {
            SetWidgetVisibility("Clips", ClipsWidgetToggle.IsChecked == true);
        }
    }

    private void OnHideWidgetClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: string key })
        {
            SetWidgetVisibility(key, isVisible: false);
        }
    }

    private void OnResetLayoutClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OverlaySettings settings = _configService.Current.Overlay;
        settings.CapturePosition.X = null;
        settings.CapturePosition.Y = null;
        settings.AudioPosition.X = null;
        settings.AudioPosition.Y = null;
        settings.ClipsPosition.X = null;
        settings.ClipsPosition.Y = null;
        _configService.Save();

        ApplyAllWidgetPositions();
        ShowInlineFeedback("Posiciones restablecidas.");
    }

    private void OnCoordinatorStateChanged(object? sender, RecorderSnapshot snapshot)
    {
        if (!_isClosing)
        {
            UpdateContextLabel();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseWithFade(restoreFocus: true);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_deactivateArmed && !_isClosing)
        {
            CloseWithFade(restoreFocus: false);
        }
    }

    private void OnBackdropMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, WidgetCanvas) || ReferenceEquals(e.OriginalSource, BackdropGrid))
        {
            e.Handled = true;
            CloseWithFade(restoreFocus: true);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseWithFade(restoreFocus: true);
    }

    private void OnOpenMainWindowClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseImmediate(restoreFocus: false);
        _openMainWindow();
    }

    private async void OnStopRecordingClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await _coordinator.StopActiveRecordingAsync();
        ShowInlineFeedback("Grabación detenida.");
    }

    private void OnSaveReplayClick(object sender, RoutedEventArgs e)
    {
        ShowInlineFeedback("Guardando clip instantáneo...");
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseImmediate(restoreFocus: false);
        _ = _coordinator.ToggleFullscreenAsync();
    }

    private void OnActiveWindowClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_viewModel.IsRecordingActiveWindow)
        {
            CloseImmediate(restoreFocus: true);
            _ = _coordinator.ToggleActiveWindowAsync();
        }
        else
        {
            WindowInfo? target = _previousForegroundWindow;
            CloseImmediate(restoreFocus: false);
            _ = _coordinator.ToggleActiveWindowAsync(target);
        }
    }

    private void OnSelectWindowClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_viewModel.IsRecordingSelectedWindow)
        {
            CloseImmediate(restoreFocus: true);
            _ = _coordinator.ToggleSelectedWindowAsync();
        }
        else
        {
            CloseImmediate(restoreFocus: false);
            _coordinator.RequestWindowPicker();
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseImmediate(restoreFocus: false);
        ClipsLibraryService.OpenFolder(_viewModel.OutputDirectory);
    }

    private void OnOpenClipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItem clip })
        {
            e.Handled = true;
            CloseImmediate(restoreFocus: false);
            ClipsLibraryService.OpenClip(clip);
        }
    }

    private void OnCopyClipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItem clip })
        {
            e.Handled = true;
            bool ok = ClipsLibraryService.CopyClipToClipboard(clip);
            ShowInlineFeedback(ok
                ? $"Copiado: {clip.FileName}"
                : "No se pudo copiar el clip.");
        }
    }

    private void OnRevealClipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItem clip })
        {
            e.Handled = true;
            CloseImmediate(restoreFocus: false);
            ClipsLibraryService.RevealInExplorer(clip);
        }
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
