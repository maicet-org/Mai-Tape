using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MaiTape.Core.Config;

namespace MaiTape.UI.Controls;

public partial class HotkeyBox : UserControl
{
    public static event EventHandler<bool>? AnyCaptureStateChanged;

    public static readonly DependencyProperty BindingProperty = DependencyProperty.Register(
        nameof(Binding),
        typeof(HotkeyBinding),
        typeof(HotkeyBox),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBindingChanged));

    public static readonly DependencyProperty ConflictMessageProperty = DependencyProperty.Register(
        nameof(ConflictMessage),
        typeof(string),
        typeof(HotkeyBox),
        new PropertyMetadata(null, OnConflictChanged));

    private bool _isCapturing;
    private Window? _hookedWindow;
    private string? _hintMessage;

    public HotkeyBinding? Binding
    {
        get => (HotkeyBinding?)GetValue(BindingProperty);
        set => SetValue(BindingProperty, value);
    }

    public string? ConflictMessage
    {
        get => (string?)GetValue(ConflictMessageProperty);
        set => SetValue(ConflictMessageProperty, value);
    }

    public HotkeyBox()
    {
        InitializeComponent();
        UpdateVisual();
    }

    private static void OnBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((HotkeyBox)d).UpdateVisual();

    private static void OnConflictChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((HotkeyBox)d).UpdateVisual();

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, ClearButton))
        {
            return;
        }

        BeginCapture();
        e.Handled = true;
    }

    private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        EndCapture();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        EndCapture();
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        EndCapture();
        Binding = new HotkeyBinding();
        UpdateVisual();
    }

    private void BeginCapture()
    {
        if (_isCapturing)
        {
            Focus();
            Keyboard.Focus(this);
            return;
        }

        _isCapturing = true;
        _hintMessage = null;

        _hookedWindow = Window.GetWindow(this);
        if (_hookedWindow is not null)
        {
            _hookedWindow.PreviewKeyDown += OnWindowPreviewKeyDown;
            _hookedWindow.PreviewKeyUp += OnWindowPreviewKeyUp;
            _hookedWindow.PreviewMouseDown += OnWindowPreviewMouseDown;
            _hookedWindow.Deactivated += OnWindowDeactivated;
        }

        AnyCaptureStateChanged?.Invoke(this, true);

        Focus();
        Keyboard.Focus(this);
        UpdateVisual();
    }

    private void EndCapture()
    {
        if (!_isCapturing)
        {
            return;
        }

        _isCapturing = false;
        _hintMessage = null;

        if (_hookedWindow is not null)
        {
            _hookedWindow.PreviewKeyDown -= OnWindowPreviewKeyDown;
            _hookedWindow.PreviewKeyUp -= OnWindowPreviewKeyUp;
            _hookedWindow.PreviewMouseDown -= OnWindowPreviewMouseDown;
            _hookedWindow.Deactivated -= OnWindowDeactivated;
            _hookedWindow = null;
        }

        AnyCaptureStateChanged?.Invoke(this, false);
        UpdateVisual();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        EndCapture();
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, this))
        {
            return;
        }

        EndCapture();
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_isCapturing)
        {
            return;
        }

        e.Handled = true;
        UpdateVisual();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isCapturing)
        {
            return;
        }

        e.Handled = true;
        Key key = ResolveKey(e);

        if (key == Key.Escape)
        {
            EndCapture();
            return;
        }

        HotkeyModifiers modifiers = GetCurrentModifiers();

        if (key is Key.Back or Key.Delete && modifiers == HotkeyModifiers.None)
        {
            Binding = new HotkeyBinding();
            EndCapture();
            return;
        }

        if (IsModifierKey(key))
        {
            _hintMessage = null;
            UpdateVisual();
            return;
        }

        bool isSingleAllowed = key is
            (>= Key.F1 and <= Key.F24) or
            Key.PrintScreen or
            Key.Pause or
            Key.Insert or
            Key.Home or
            Key.End or
            Key.PageUp or
            Key.PageDown or
            Key.Scroll or
            (>= Key.NumPad0 and <= Key.NumPad9) or
            Key.Multiply or
            Key.Add or
            Key.Subtract or
            Key.Decimal or
            Key.Divide;

        if (modifiers == HotkeyModifiers.None && !isSingleAllowed)
        {
            _hintMessage = "Combina esa tecla con Ctrl, Alt o Shift (o usa F1–F24 / NumPad).";
            UpdateVisual();
            return;
        }

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            return;
        }

        Binding = new HotkeyBinding(modifiers, vk);
        EndCapture();
    }

    private static Key ResolveKey(KeyEventArgs e)
    {
        if (e.Key == Key.System) return e.SystemKey;
        if (e.Key == Key.DeadCharProcessed) return e.DeadCharProcessedKey;
        if (e.Key == Key.ImeProcessed) return e.ImeProcessedKey;
        return e.Key;
    }

    private static HotkeyModifiers GetCurrentModifiers()
    {
        HotkeyModifiers modifiers = HotkeyModifiers.None;
        ModifierKeys pressed = Keyboard.Modifiers;

        if (pressed.HasFlag(ModifierKeys.Control)) modifiers |= HotkeyModifiers.Control;
        if (pressed.HasFlag(ModifierKeys.Alt)) modifiers |= HotkeyModifiers.Alt;
        if (pressed.HasFlag(ModifierKeys.Shift)) modifiers |= HotkeyModifiers.Shift;
        if (pressed.HasFlag(ModifierKeys.Windows) ||
            Keyboard.IsKeyDown(Key.LWin) ||
            Keyboard.IsKeyDown(Key.RWin))
        {
            modifiers |= HotkeyModifiers.Win;
        }

        return modifiers;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject target)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, target))
            {
                return true;
            }

            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static string FormatLiveModifiers(HotkeyModifiers modifiers)
    {
        if (modifiers == HotkeyModifiers.None)
        {
            return "Presiona teclas...";
        }

        var parts = new List<string>(5);
        if (modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add("...");
        return string.Join(" + ", parts);
    }

    private void UpdateVisual()
    {
        if (_isCapturing)
        {
            DisplayLabel.Text = FormatLiveModifiers(GetCurrentModifiers());
            DisplayLabel.Foreground = (Brush)FindResource("AccentFocusBrush");
            InputBorder.Background = (Brush)FindResource("AccentFocusSoftBrush");
            InputBorder.BorderBrush = (Brush)FindResource("AccentFocusBrush");
            ClearButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            HotkeyBinding current = Binding ?? new HotkeyBinding();
            DisplayLabel.Text = current.DisplayText;
            DisplayLabel.Foreground = current.IsEmpty
                ? (Brush)FindResource("TextMutedBrush")
                : (Brush)FindResource("TextPrimaryBrush");

            bool hasConflict = !string.IsNullOrWhiteSpace(ConflictMessage);
            InputBorder.Background = (Brush)FindResource("BgInputBrush");
            InputBorder.BorderBrush = hasConflict
                ? (Brush)FindResource("StatusWarningBrush")
                : (Brush)FindResource("BorderStrongBrush");

            ClearButton.Visibility = current.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        }

        string? message = _isCapturing ? _hintMessage : ConflictMessage;
        if (!string.IsNullOrWhiteSpace(message))
        {
            ConflictLabel.Text = message;
            ConflictLabel.Visibility = Visibility.Visible;
        }
        else
        {
            ConflictLabel.Visibility = Visibility.Collapsed;
        }
    }
}
