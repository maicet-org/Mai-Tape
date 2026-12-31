namespace MaiTape.Core.State;

public enum RecorderMode
{
    Idle,
    RecordingFullscreen,
    RecordingActiveWindow,
    RecordingSelectedWindow
}

public enum TrayStatus
{
    Idle,
    ReplayArmed,
    Recording
}

public enum OverlayTone
{
    Info,
    Success,
    Recording,
    Warning
}

public sealed record RecorderSnapshot(
    RecorderMode Mode,
    bool IsReplayArmed,
    string TargetLabel,
    DateTimeOffset? StartedAt,
    bool IsEngineImplemented,
    nint TargetWindowHandle = 0)
{
    public TrayStatus TrayStatus => Mode != RecorderMode.Idle
        ? TrayStatus.Recording
        : IsReplayArmed ? TrayStatus.ReplayArmed : TrayStatus.Idle;
}
