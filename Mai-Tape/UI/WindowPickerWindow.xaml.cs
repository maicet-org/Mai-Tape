using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MaiTape.Core.System;

namespace MaiTape.UI;

public partial class WindowPickerWindow : Window
{
    private readonly List<WindowInfo> _allWindows = new();
    private bool _isClosing;

    public event EventHandler<WindowInfo>? WindowSelected;

    public WindowPickerWindow()
    {
        InitializeComponent();
        LoadWindows();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            _ = NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        }
    }

    public void ShowAndFocus()
    {
        Show();
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            _ = NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            _ = NativeMethods.BringWindowToTop(hwnd);
            _ = NativeMethods.SetForegroundWindow(hwnd);
        }

        Activate();
        FilterTextBox.Focus();
    }

    private void LoadWindows()
    {
        _allWindows.Clear();
        _allWindows.AddRange(WindowEnumerator.GetOpenWindows(excludeCurrentProcess: true));
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string query = FilterTextBox.Text?.Trim() ?? string.Empty;
        List<WindowInfo> filtered = string.IsNullOrEmpty(query)
            ? _allWindows
            : _allWindows
                .Where(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        WindowsListBox.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            WindowsListBox.SelectedIndex = 0;
            WindowsListBox.Visibility = Visibility.Visible;
            EmptyStateText.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowsListBox.Visibility = Visibility.Collapsed;
            EmptyStateText.Visibility = Visibility.Visible;
        }
    }

    private void ConfirmSelection(WindowInfo? info)
    {
        if (_isClosing || info is null)
        {
            return;
        }

        _isClosing = true;
        Close();
        WindowSelected?.Invoke(this, info);
    }

    private void SafeClose()
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        Close();
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
        => ApplyFilter();

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        LoadWindows();
        FilterTextBox.Focus();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
        => SafeClose();

    private void OnWindowDeactivated(object sender, EventArgs e)
        => SafeClose();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose();
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ConfirmSelection(WindowsListBox.SelectedItem as WindowInfo);
            return;
        }

        if (e.Key == Key.Down && WindowsListBox.Items.Count > 0)
        {
            e.Handled = true;
            int next = Math.Min(WindowsListBox.Items.Count - 1, WindowsListBox.SelectedIndex + 1);
            WindowsListBox.SelectedIndex = next;
            WindowsListBox.ScrollIntoView(WindowsListBox.SelectedItem);
            return;
        }

        if (e.Key == Key.Up && WindowsListBox.Items.Count > 0)
        {
            e.Handled = true;
            int prev = Math.Max(0, WindowsListBox.SelectedIndex - 1);
            WindowsListBox.SelectedIndex = prev;
            WindowsListBox.ScrollIntoView(WindowsListBox.SelectedItem);
        }
    }

    private void OnListMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        DependencyObject? current = source;
        while (current is not null && current is not ListBoxItem)
        {
            current = VisualTreeHelper.GetParent(current);
        }

        if (current is ListBoxItem { DataContext: WindowInfo info })
        {
            e.Handled = true;
            ConfirmSelection(info);
        }
    }
}
