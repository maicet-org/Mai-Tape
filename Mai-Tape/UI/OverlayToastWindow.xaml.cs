using System.IO;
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
using MaiTape.UI.Services;
using WpfPath = System.Windows.Shapes.Path;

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
    private static readonly SolidColorBrush ActionIconBrush = CreateFrozenBrush(230, 233, 240);
    private static readonly SolidColorBrush ActionBlockedIconBrush = CreateFrozenBrush(88, 96, 112);

    private sealed class ActionButtonEntry
    {
        public required OverlayToastAction Action { get; init; }
        public required Button Button { get; init; }
        public bool IsBlocked { get; set; }
        public string? BlockedMessage { get; set; }
        public bool IsInvoked { get; set; }
    }

    private readonly DispatcherTimer _autoCloseTimer;
    private readonly List<ActionButtonEntry> _actionEntries = [];
    private readonly string? _targetPath;
    private readonly bool _targetIsFile;
    private readonly bool _hasActions;
    private readonly OverlayCorner _corner;
    private bool _isClosing;

    public OverlayToastWindow(
        string title,
        string message,
        OverlayTone tone,
        OverlayCorner corner,
        string? targetPath,
        bool targetIsFile,
        IReadOnlyList<OverlayToastAction>? actions = null)
    {
        InitializeComponent();

        _corner = corner;
        _targetPath = targetPath;
        _targetIsFile = targetIsFile;
        _hasActions = actions is { Count: > 0 };

        TitleText.Text = title;
        MessageText.Text = message;
        ToneDot.Fill = ResolveToneBrush(tone);

        if (_hasActions && actions is not null)
        {
            BuildActionButtons(actions);
            ActionsPanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(targetPath))
            {
                CardBorder.Cursor = Cursors.Hand;
            }
        }
        else if (!string.IsNullOrWhiteSpace(targetPath))
        {
            CardBorder.Cursor = Cursors.Hand;
            ActionHintText.Text = targetIsFile && File.Exists(targetPath)
                ? "Haz clic para ver el archivo →"
                : "Haz clic para abrir la carpeta →";
            ActionHintText.Visibility = Visibility.Visible;
        }

        _autoCloseTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = _hasActions ? TimeSpan.FromSeconds(5.5) : TimeSpan.FromSeconds(3.8)
        };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            FadeOutAndClose();
        };

        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;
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

    public void UpdateActionBlockedState(OverlayToastIcon icon, bool isBlocked, string? blockedMessage = null)
    {
        foreach (ActionButtonEntry entry in _actionEntries)
        {
            if (entry.Action.Icon != icon || entry.IsInvoked)
            {
                continue;
            }

            entry.IsBlocked = isBlocked;
            entry.BlockedMessage = isBlocked ? blockedMessage : null;
            ApplyActionVisual(entry);
        }

        if (!isBlocked && BlockedNoticeText.Visibility == Visibility.Visible)
        {
            BlockedNoticeText.Visibility = Visibility.Collapsed;
        }
    }

    private void BuildActionButtons(IReadOnlyList<OverlayToastAction> actions)
    {
        var buttonStyle = (Style)FindResource("ToastActionButtonStyle");

        for (int i = 0; i < actions.Count; i++)
        {
            OverlayToastAction action = actions[i];
            var btn = new Button
            {
                Style = buttonStyle,
                Focusable = false,
                IsTabStop = false,
                Margin = i < actions.Count - 1 ? new Thickness(0, 0, 6, 0) : new Thickness(0)
            };

            var entry = new ActionButtonEntry
            {
                Action = action,
                Button = btn,
                IsBlocked = action.IsBlocked,
                BlockedMessage = action.BlockedMessage
            };

            ApplyActionVisual(entry);

            btn.Click += (_, e) =>
            {
                e.Handled = true;

                if (entry.IsInvoked)
                {
                    return;
                }

                if (entry.IsBlocked)
                {
                    _autoCloseTimer.Stop();
                    BlockedNoticeText.Text = entry.BlockedMessage ?? "Compresión en curso...";
                    BlockedNoticeText.Visibility = Visibility.Visible;

                    if (!IsMouseOver && !_isClosing)
                    {
                        _autoCloseTimer.Interval = TimeSpan.FromSeconds(2.5);
                        _autoCloseTimer.Start();
                    }

                    return;
                }

                _autoCloseTimer.Stop();

                try
                {
                    entry.Action.Callback();
                }
                catch (Exception ex)
                {
                    CrashLogger.Log("OverlayToastWindow.Action", ex);
                }

                if (entry.Action.CloseOnInvoke)
                {
                    FadeOutAndClose();
                    return;
                }

                if (entry.Action.InvokedIcon != OverlayToastIcon.None)
                {
                    entry.IsInvoked = true;
                    ApplyActionVisual(entry);
                }

                if (!IsMouseOver && !_isClosing)
                {
                    _autoCloseTimer.Interval = TimeSpan.FromSeconds(2.2);
                    _autoCloseTimer.Start();
                }
            };

            _actionEntries.Add(entry);
            ActionsPanel.Children.Add(btn);
        }
    }

    private static void ApplyActionVisual(ActionButtonEntry entry)
    {
        if (entry.IsInvoked)
        {
            entry.Button.Tag = "Invoked";
            Brush stroke = entry.Action.InvokedIcon == OverlayToastIcon.Check
                ? ToneSuccessBrush
                : ActionIconBrush;
            entry.Button.Content = CreateActionIcon(entry.Action.InvokedIcon, stroke);
            entry.Button.ToolTip = entry.Action.InvokedToolTip ?? entry.Action.ToolTip;
            return;
        }

        if (entry.IsBlocked)
        {
            entry.Button.Tag = "Blocked";
            entry.Button.Content = CreateActionIcon(entry.Action.Icon, ActionBlockedIconBrush);
            entry.Button.ToolTip = entry.BlockedMessage ?? "Compresión en curso...";
            return;
        }

        entry.Button.Tag = null;
        entry.Button.Content = CreateActionIcon(entry.Action.Icon, ActionIconBrush);
        entry.Button.ToolTip = entry.Action.ToolTip;
    }

    private static FrameworkElement CreateActionIcon(OverlayToastIcon icon, Brush stroke)
    {
        string pathData = icon switch
        {
            OverlayToastIcon.Compress => "M 8,2.5 L 8,13.5 M 1.5,8 L 5.5,8 M 3.5,5.5 L 5.5,8 L 3.5,10.5 M 14.5,8 L 10.5,8 M 12.5,5.5 L 10.5,8 L 12.5,10.5",
            OverlayToastIcon.Copy => "M 5.5,5.5 L 13,5.5 L 13,13.5 L 5.5,13.5 Z M 3,10.5 L 3,3 L 10.5,3",
            OverlayToastIcon.Folder => "M 2,4.5 C 2,3.7 2.7,3 3.5,3 L 6.5,3 L 8,4.5 L 12.5,4.5 C 13.3,4.5 14,5.2 14,6 L 14,12 C 14,12.8 13.3,13.5 12.5,13.5 L 3.5,13.5 C 2.7,13.5 2,12.8 2,12 Z",
            OverlayToastIcon.Check => "M 3,8.5 L 6.5,12 L 13,4.5",
            _ => string.Empty
        };

        var canvas = new Canvas
        {
            Width = 16,
            Height = 16
        };

        if (!string.IsNullOrEmpty(pathData))
        {
            canvas.Children.Add(new WpfPath
            {
                Data = Geometry.Parse(pathData),
                Stroke = stroke,
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        return new Viewbox
        {
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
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

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded && !_isClosing)
        {
            PositionAtCorner();
        }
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
        if (IsFromButton(e.OriginalSource) || string.IsNullOrWhiteSpace(_targetPath))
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
            _autoCloseTimer.Interval = _hasActions ? TimeSpan.FromSeconds(2.2) : TimeSpan.FromSeconds(1.8);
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
