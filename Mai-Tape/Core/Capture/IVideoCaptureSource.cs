using Vortice.Direct3D11;

namespace MaiTape.Core.Capture;

internal sealed class CaptureClosedEventArgs(string reason, bool isResolutionOrDisplayChange) : EventArgs
{
    public string Reason { get; } = reason;
    public bool IsResolutionOrDisplayChange { get; } = isResolutionOrDisplayChange;
}

internal interface IVideoCaptureSource : IDisposable
{
    int CaptureWidth { get; }
    int CaptureHeight { get; }

    event EventHandler<CaptureClosedEventArgs>? Closed;

    bool WaitForFirstFrame(TimeSpan timeout, CancellationToken cancellationToken);
    bool PumpAndCopyLatestFrameTo(ID3D11Texture2D destination);
    void StopCapture();
}
