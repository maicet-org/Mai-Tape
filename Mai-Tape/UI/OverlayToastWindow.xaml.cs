using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;

namespace MaiTape.UI;

public partial class OverlayToastWindow : Window
{
    private static readonly SolidColorBrush CardNormalBackground = CreateFrozenBrush(22, 26, 33);
    private static readonly SolidColorBrush CardNormalBorder = CreateFrozenBrush(46, 53, 69);
    private static readonly SolidColorBrush CardHoverBackground = CreateFrozenBrush(28, 33, 43);
    private static readonly SolidColorBrush CardHoverBorder = CreateFrozenBrush(64, 75, 97);
    private static readonly SolidColorBrush ToneSuccessBrush = CreateFrozenBrush(62, 207, 142);
    private static readonly SolidColorBrush ToneRecordingBrush = CreateFrozenBrush(239, 68, 68);
    private static readonly SolidColorBrush ToneWarningBrush = CreateFrozenBrush(245, 158, 11);
    private static readonly SolidColorBrush ToneInfoBrush = CreateFrozenBrush(91, 141, 239);

    private readonly DispatcherTimer _autoCloseTimer;
    private readonly string? _targetPath;
    private readonly bool _targetIsFile;
    private readonly OverlayCorner _corner;
    private bool _isClosing;

    public OverlayToastWindow(
        string title,
        string message,
        OverlayTone tone,
        OverlayCorner corner,
        string? targetPath,
        bool targetIsFile)
    {
        InitializeComponent();

        _corner = corner;
        _targetPath = targetPath;
        _targetIsFile = targetIsFile;

        TitleText.Text = title;
        MessageText.Text = message;
        ToneDot.Fill = ResolveToneBrush(tone);

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            CardBorder.Cursor = Cursors.Hand;
            ActionHintText.Text = targetIsFile && File.Exists(targetPath)
                ? "Haz clic para ver el archivo →"
                : "Haz clic para abrir la carpeta →";
            ActionHintText.Visibility = Visibility.Visible;
        }

        _autoCloseTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(3.8)
        };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            FadeOutAndClose();
        };

        Loaded += OnLoaded;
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

    public void FadeOutAndClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _autoCloseTimer.Stop();

        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionAtCorner();

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fadeIn);
        _autoCloseTimer.Start();
    }

    private void PositionAtCorner()
    {
        Rect workArea = SystemParameters.WorkArea;
        const double edgeOffset = 8.0; // CardBorder ya tiene Margin="10" para la sombra.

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

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == DismissButton || string.IsNullOrWhiteSpace(_targetPath))
        {
            return;
        }

        try
        {
            if (_targetIsFile && File.Exists(_targetPath))
            {
                ClipsLibraryService.RevealInExplorer(_targetPath);
            }
            else
            {
                string? folder = _targetIsFile ? Path.GetDirectoryName(_targetPath) : _targetPath;
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    ClipsLibraryService.OpenFolder(folder);
                }
            }
        }
        catch
        {
            // Ignorar si Explorer no está disponible o la ruta fue eliminada.
        }

        FadeOutAndClose();
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        _autoCloseTimer.Stop();
        if (!string.IsNullOrWhiteSpace(_targetPath))
        {
            CardBorder.Background = CardHoverBackground;
            CardBorder.BorderBrush = CardHoverBorder;
        }
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        CardBorder.Background = CardNormalBackground;
        CardBorder.BorderBrush = CardNormalBorder;

        if (!_isClosing)
        {
            _autoCloseTimer.Interval = TimeSpan.FromSeconds(1.8);
            _autoCloseTimer.Start();
        }
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        FadeOutAndClose();
    }

    private static SolidColorBrush ResolveToneBrush(OverlayTone tone) => tone switch
    {
        OverlayTone.Success => ToneSuccessBrush,
        OverlayTone.Recording => ToneRecordingBrush,
        OverlayTone.Warning => ToneWarningBrush,
        _ => ToneInfoBrush
    };

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
