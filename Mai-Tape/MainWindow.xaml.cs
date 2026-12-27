using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MaiTape.Core.Config;
using MaiTape.Core.System;
using MaiTape.UI.Controls;
using MaiTape.UI.ViewModels;

namespace MaiTape;

public partial class MainWindow : Window
{
    private readonly ConfigService _configService;
    private readonly MainViewModel _viewModel;
    private HwndSource? _hwndSource;
    private bool _allowRealClose;

    public MainWindow(MainViewModel viewModel, ConfigService configService)
    {
        _configService = configService;
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        HotkeyBox.AnyCaptureStateChanged += OnHotkeyCaptureStateChanged;
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    public void RestoreAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnableDarkTitleBar();

        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        _hwndSource?.AddHook(WndProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        HotkeyBox.AnyCaptureStateChanged -= OnHotkeyCaptureStateChanged;
        _viewModel.SetHotkeyCaptureActive(false);
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private void OnHotkeyCaptureStateChanged(object? sender, bool isCapturing)
        => _viewModel.SetHotkeyCaptureActive(isCapturing);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose && _configService.Current.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
        => Close();

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_GETMINMAXINFO && lParam != 0)
        {
            nint monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != 0)
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };

                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                {
                    var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    NativeMethods.RECT work = info.rcWork;
                    NativeMethods.RECT mon = info.rcMonitor;

                    mmi.ptMaxPosition.X = Math.Abs(work.Left - mon.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(work.Top - mon.Top);
                    mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                    mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);

                    Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }

        return 0;
    }

    private void EnableDarkTitleBar()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        int useDarkMode = 1;
        int hr = NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
            ref useDarkMode,
            sizeof(int));

        if (hr != 0)
        {
            _ = NativeMethods.DwmSetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1,
                ref useDarkMode,
                sizeof(int));
        }
    }
}
