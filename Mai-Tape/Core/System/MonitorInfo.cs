namespace MaiTape.Core.System;

public sealed class MonitorInfo
{
    public nint Handle { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsPrimary { get; init; }

    public string ResolutionLabel => $"{Width}×{Height}";

    public override string ToString() => DisplayName;
}
