using MaiTape.Core.Config;
using MaiTape.Core.System;

namespace MaiTape.Core.State;

public sealed record EngineOperationResult(
    bool Success,
    string Message,
    double? SavedDurationSeconds = null,
    bool NeedsHealthRecheck = false,
    bool WasInterrupted = false);

public interface IRecorderEngine : IDisposable
{
    bool IsEngineImplemented { get; }

    event EventHandler<string>? RecordingUnexpectedlyStopped;
    event EventHandler<string>? ReplayBufferUnexpectedlyStopped;

    Task<EngineOperationResult> StartMonitorRecordingAsync(
        MonitorInfo monitor,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null);

    Task<EngineOperationResult> StartWindowRecordingAsync(
        WindowInfo window,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null);
    Task<EngineOperationResult> StopRecordingAsync();
    Task<EngineOperationResult> SetReplayBufferAsync(bool enabled, MonitorInfo? monitor, AppConfig config);
    Task<EngineOperationResult> SaveReplayClipAsync(string outputFilePath);
    void UpdateReplayBufferDuration(int durationSeconds);
    bool IsReplayHealthyForMonitor(MonitorInfo monitor);
}

public sealed class StubRecorderEngine : IRecorderEngine
{
    public bool IsEngineImplemented => false;

    public event EventHandler<string>? RecordingUnexpectedlyStopped
    {
        add { }
        remove { }
    }

    public event EventHandler<string>? ReplayBufferUnexpectedlyStopped
    {
        add { }
        remove { }
    }

    public Task<EngineOperationResult> StartMonitorRecordingAsync(
        MonitorInfo monitor,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null)
    {
        string msg = $"Grabación simulada de {monitor.DisplayName} ({config.Video.Fps} FPS). La captura real se activa en la Fase 2.";
        return Task.FromResult(new EngineOperationResult(true, msg));
    }

    public Task<EngineOperationResult> StartWindowRecordingAsync(
        WindowInfo window,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null)
    {
        string msg = $"Grabación simulada de \"{window.Title}\" ({config.Video.Fps} FPS). La captura real se activa en la Fase 2.";
        return Task.FromResult(new EngineOperationResult(true, msg));
    }

    public Task<EngineOperationResult> StopRecordingAsync()
    {
        return Task.FromResult(new EngineOperationResult(true, "Grabación simulada detenida (Fase 1)."));
    }

    public Task<EngineOperationResult> SetReplayBufferAsync(bool enabled, MonitorInfo? monitor, AppConfig config)
    {
        string msg = enabled
            ? $"Clip instantáneo listo ({config.ReplayBuffer.DurationSeconds}s) en modo prueba (Fase 1)."
            : "Clip instantáneo desactivado.";
        return Task.FromResult(new EngineOperationResult(true, msg));
    }

    public Task<EngineOperationResult> SaveReplayClipAsync(string outputFilePath)
    {
        return Task.FromResult(new EngineOperationResult(
            false,
            "El guardado real del clip instantáneo (.mp4) estará disponible en la Fase 3."));
    }

    public void UpdateReplayBufferDuration(int durationSeconds)
    {
    }

    public bool IsReplayHealthyForMonitor(MonitorInfo monitor) => false;

    public void Dispose()
    {
    }
}
