using System.Windows.Media;

namespace MaiTape.Core.System;

public sealed class WindowInfo
{
    public nint Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public int ProcessId { get; init; }
    public bool IsMinimized { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public ImageSource? Icon { get; init; }

    public string Subtitle => IsMinimized
        ? $"{ProcessName} · Minimizada"
        : $"{ProcessName} · {Width}×{Height}";
}
