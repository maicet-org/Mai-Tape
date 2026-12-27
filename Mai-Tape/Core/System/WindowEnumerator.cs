using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace MaiTape.Core.System;

public static class WindowEnumerator
{
    private static readonly HashSet<string> IgnoredClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    };

    public static IReadOnlyList<WindowInfo> GetOpenWindows(bool excludeCurrentProcess = true)
    {
        int currentPid = Environment.ProcessId;
        var results = new List<WindowInfo>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (IsCapturableWindow(hwnd, currentPid, excludeCurrentProcess))
            {
                WindowInfo? info = BuildWindowInfo(hwnd);
                if (info is not null)
                {
                    results.Add(info);
                }
            }

            return true;
        }, 0);

        return results;
    }

    public static WindowInfo? GetForegroundWindowInfo()
    {
        nint hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == 0)
        {
            return null;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root != 0)
        {
            hwnd = root;
        }

        return GetWindowInfo(hwnd);
    }

    public static WindowInfo? GetWindowInfo(nint hwnd, bool includeIcon = true)
    {
        if (hwnd == 0 || !NativeMethods.IsWindow(hwnd))
        {
            return null;
        }

        if (IsShellClass(hwnd))
        {
            return null;
        }

        return BuildWindowInfo(hwnd, allowEmptyTitle: false, includeIcon: includeIcon);
    }

    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var raw = new List<(nint Handle, NativeMethods.MONITORINFOEX Info)>();

        NativeMethods.EnumDisplayMonitors(0, 0, (nint hMonitor, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var info = new NativeMethods.MONITORINFOEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
            };

            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
            {
                raw.Add((hMonitor, info));
            }

            return true;
        }, 0);

        raw.Sort((a, b) =>
        {
            bool aPrimary = (a.Info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
            bool bPrimary = (b.Info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
            if (aPrimary != bPrimary) return bPrimary.CompareTo(aPrimary);
            int leftCompare = a.Info.rcMonitor.Left.CompareTo(b.Info.rcMonitor.Left);
            return leftCompare != 0 ? leftCompare : a.Info.rcMonitor.Top.CompareTo(b.Info.rcMonitor.Top);
        });

        var monitors = new List<MonitorInfo>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            (nint handle, NativeMethods.MONITORINFOEX info) = raw[i];
            bool isPrimary = (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
            int width = info.rcMonitor.Width;
            int height = info.rcMonitor.Height;
            string primaryTag = isPrimary ? " (Principal)" : string.Empty;

            monitors.Add(new MonitorInfo
            {
                Handle = handle,
                DeviceName = info.szDevice,
                Width = width,
                Height = height,
                IsPrimary = isPrimary,
                DisplayName = $"Monitor {i + 1} — {width}×{height}{primaryTag}"
            });
        }

        return monitors;
    }

    private static bool IsCapturableWindow(nint hwnd, int currentPid, bool excludeCurrentProcess)
    {
        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
            && cloaked != 0)
        {
            return false;
        }

        if (IsShellClass(hwnd))
        {
            return false;
        }

        if (excludeCurrentProcess)
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if ((int)pid == currentPid)
            {
                return false;
            }
        }

        int textLen = NativeMethods.GetWindowTextLength(hwnd);
        if (textLen <= 0)
        {
            return false;
        }

        bool isMinimized = NativeMethods.IsIconic(hwnd);
        if (!isMinimized && NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
        {
            if (rect.Width < 40 || rect.Height < 40)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsShellClass(nint hwnd)
    {
        char[] classBuffer = new char[256];
        int len = NativeMethods.GetClassName(hwnd, classBuffer, classBuffer.Length);
        if (len <= 0)
        {
            return false;
        }

        string className = new(classBuffer, 0, len);
        return IgnoredClassNames.Contains(className);
    }

    private static WindowInfo? BuildWindowInfo(nint hwnd, bool allowEmptyTitle = false, bool includeIcon = true)
    {
        int len = NativeMethods.GetWindowTextLength(hwnd);
        string title = string.Empty;
        if (len > 0)
        {
            char[] buffer = new char[len + 1];
            int copied = NativeMethods.GetWindowText(hwnd, buffer, buffer.Length);
            if (copied > 0)
            {
                title = new string(buffer, 0, copied).Trim();
            }
        }

        if (!allowEmptyTitle && string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        (string processName, string? executablePath) = TryGetProcessDetails((int)pid);

        NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect);
        bool isMinimized = NativeMethods.IsIconic(hwnd);

        ImageSource? icon = includeIcon ? TryGetWindowIcon(hwnd, executablePath) : null;

        return new WindowInfo
        {
            Handle = hwnd,
            Title = title,
            ProcessName = processName,
            ProcessId = (int)pid,
            IsMinimized = isMinimized,
            Width = rect.Width,
            Height = rect.Height,
            Icon = icon
        };
    }

    private static (string ProcessName, string? ExecutablePath) TryGetProcessDetails(int pid)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            string name = proc.ProcessName;
            string? exePath = null;
            try
            {
                exePath = proc.MainModule?.FileName;
            }
            catch
            {
                // Procesos elevados o protegidos no exponen MainModule.
            }

            return (name, exePath);
        }
        catch
        {
            return ("Proceso", null);
        }
    }

    private static ImageSource? TryGetWindowIcon(nint hwnd, string? executablePath)
    {
        nint hIcon = 0;

        if (NativeMethods.SendMessageTimeout(
                hwnd,
                NativeMethods.WM_GETICON,
                NativeMethods.ICON_SMALL2,
                0,
                NativeMethods.SMTO_ABORTIFHUNG,
                40,
                out nint result) != 0 && result != 0)
        {
            hIcon = result;
        }
        else if (NativeMethods.SendMessageTimeout(
                hwnd,
                NativeMethods.WM_GETICON,
                NativeMethods.ICON_SMALL,
                0,
                NativeMethods.SMTO_ABORTIFHUNG,
                40,
                out result) != 0 && result != 0)
        {
            hIcon = result;
        }
        else if (NativeMethods.SendMessageTimeout(
                hwnd,
                NativeMethods.WM_GETICON,
                NativeMethods.ICON_BIG,
                0,
                NativeMethods.SMTO_ABORTIFHUNG,
                40,
                out result) != 0 && result != 0)
        {
            hIcon = result;
        }

        if (hIcon == 0)
        {
            hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICONSM);
        }

        if (hIcon == 0)
        {
            hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON);
        }

        if (hIcon != 0)
        {
            return ConvertHIconToFrozenBitmapSource(hIcon);
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                using Drawing.Icon? extracted = Drawing.Icon.ExtractAssociatedIcon(executablePath);
                if (extracted is not null)
                {
                    return ConvertHIconToFrozenBitmapSource(extracted.Handle);
                }
            }
            catch
            {
                // Ignoramos errores al leer recursos de íconos en ejecutables bloqueados.
            }
        }

        return null;
    }

    private static BitmapSource? ConvertHIconToFrozenBitmapSource(nint hIcon)
    {
        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(20, 20));
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }
}
