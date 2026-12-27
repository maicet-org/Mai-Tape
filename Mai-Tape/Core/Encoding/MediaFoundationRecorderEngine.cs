using System.Diagnostics;
using System.IO;
using MaiTape.Core.Capture;
using MaiTape.Core.Config;
using MaiTape.Core.State;
using MaiTape.Core.System;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Windows.Graphics.Capture;

namespace MaiTape.Core.Encoding;

public sealed class MediaFoundationRecorderEngine : IRecorderEngine
{
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _saveReplayGate = new(1, 1);

    private CaptureSession? _activeSession;
    private CaptureSession? _replaySession;
    private bool _replayWanted;
    private MonitorInfo? _replayMonitor;
    private AppConfig? _replayConfigSnapshot;
    private bool _disposed;

    public bool IsEngineImplemented => true;

    public event EventHandler<string>? RecordingUnexpectedlyStopped;
    public event EventHandler<string>? ReplayBufferUnexpectedlyStopped;

    public Task<EngineOperationResult> StartMonitorRecordingAsync(
        MonitorInfo monitor,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null)
    {
        if (!WgcInterop.IsSupported())
        {
            return Task.FromResult(new EngineOperationResult(
                false,
                "La captura de pantalla no es compatible con esta versión de Windows."));
        }

        return StartSessionAsync(
            monitor.Handle,
            targetWindowHandle: 0,
            () => WgcInterop.CreateItemForMonitor(monitor.Handle),
            config,
            outputFilePath,
            targetSummary: monitor.DisplayName,
            waitBeforeAudioStart);
    }

    public Task<EngineOperationResult> StartWindowRecordingAsync(
        WindowInfo window,
        AppConfig config,
        string outputFilePath,
        Task? waitBeforeAudioStart = null)
    {
        if (!WgcInterop.IsSupported())
        {
            return Task.FromResult(new EngineOperationResult(
                false,
                "La captura de ventanas no es compatible con esta versión de Windows."));
        }

        if (!NativeMethods.IsWindow(window.Handle))
        {
            return Task.FromResult(new EngineOperationResult(
                false,
                "La ventana seleccionada ya no está abierta."));
        }

        if (NativeMethods.IsIconic(window.Handle))
        {
            return Task.FromResult(new EngineOperationResult(
                false,
                "La ventana está minimizada. Restáurala antes de grabar."));
        }

        return StartSessionAsync(
            monitorHandle: null,
            targetWindowHandle: window.Handle,
            () => WgcInterop.CreateItemForWindow(window.Handle),
            config,
            outputFilePath,
            targetSummary: window.Title,
            waitBeforeAudioStart);
    }

    public async Task<EngineOperationResult> StopRecordingAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string? replayResumeError = null;
        EngineOperationResult result;

        await _sessionGate.WaitAsync();
        try
        {
            if (_activeSession is null)
            {
                return new EngineOperationResult(true, "No había ninguna grabación activa.");
            }

            CaptureSession session = _activeSession;
            _activeSession = null;

            result = await Task.Run(() => session.StopAndFinalize());

            if (_replayWanted && _replaySession is null && _replayConfigSnapshot is not null)
            {
                (CaptureSession? resumed, EngineOperationResult resumeResult) = await StartReplaySessionInternalAsync(
                    _replayMonitor,
                    _replayConfigSnapshot);

                if (resumeResult.Success && resumed is not null)
                {
                    _replaySession = resumed;
                }
                else
                {
                    _replayWanted = false;
                    replayResumeError = $"No se pudo reanudar el clip instantáneo: {resumeResult.Message}";
                }
            }
        }
        finally
        {
            _sessionGate.Release();
        }

        if (replayResumeError is not null)
        {
            OnReplayUnexpectedStop(replayResumeError);
        }

        return result;
    }

    public async Task<EngineOperationResult> SetReplayBufferAsync(bool enabled, MonitorInfo? monitor, AppConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _sessionGate.WaitAsync();
        try
        {
            if (!enabled)
            {
                _replayWanted = false;
                _replayMonitor = null;
                _replayConfigSnapshot = null;
                await StopReplaySessionLockedAsync();
                return new EngineOperationResult(true, "Clip instantáneo desactivado.");
            }

            if (!WgcInterop.IsSupported())
            {
                return new EngineOperationResult(
                    false,
                    "La captura de pantalla no es compatible con esta versión de Windows.");
            }

            MonitorInfo? targetMonitor = monitor ?? WindowEnumerator.GetMonitors().FirstOrDefault();
            if (targetMonitor is null)
            {
                return new EngineOperationResult(
                    false,
                    "No se detectó ningún monitor activo para armar el clip instantáneo.");
            }

            _replayWanted = true;
            _replayMonitor = targetMonitor;
            _replayConfigSnapshot = CloneConfig(config);

            if (_activeSession is not null)
            {
                return new EngineOperationResult(
                    true,
                    $"Clip instantáneo armado ({_replayConfigSnapshot.ReplayBuffer.DurationSeconds} s). Se activará al finalizar la grabación actual.");
            }

            await StopReplaySessionLockedAsync();

            (CaptureSession? session, EngineOperationResult result) = await StartReplaySessionInternalAsync(
                _replayMonitor,
                _replayConfigSnapshot);

            if (!result.Success || session is null)
            {
                _replayWanted = false;
                return result;
            }

            _replaySession = session;
            return result;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<EngineOperationResult> SaveReplayClipAsync(string outputFilePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _saveReplayGate.WaitAsync();
        try
        {
            CaptureSession? session;
            int requestedDurationSeconds;
            int keyframeIntervalSeconds;

            await _sessionGate.WaitAsync();
            try
            {
                if (_activeSession is not null)
                {
                    return new EngineOperationResult(
                        false,
                        "No se puede guardar un clip instantáneo mientras hay una grabación directa en curso.");
                }

                if (_replaySession is null || _replayConfigSnapshot is null)
                {
                    return new EngineOperationResult(
                        false,
                        "El clip instantáneo no está activo en este momento.");
                }

                session = _replaySession;
                requestedDurationSeconds = _replayConfigSnapshot.ReplayBuffer.DurationSeconds;
                keyframeIntervalSeconds = _replayConfigSnapshot.Video.KeyframeIntervalSeconds;
            }
            finally
            {
                _sessionGate.Release();
            }

            int waitMs = Math.Clamp((keyframeIntervalSeconds + 1) * 1000, 1200, 3000);
            ReplayBufferSnapshot? snapshot = await session
                .CaptureReplaySnapshotAsync(requestedDurationSeconds, TimeSpan.FromMilliseconds(waitMs))
                .ConfigureAwait(false);

            if (snapshot is null || snapshot.Fragments.Count == 0)
            {
                return new EngineOperationResult(
                    false,
                    "Todavía se están reuniendo los primeros segundos de video. Inténtalo de nuevo en un momento.");
            }

            ReplayRemuxResult remuxResult = await Task
                .Run(() => ReplayMp4Remuxer.RemuxToFile(snapshot, requestedDurationSeconds, outputFilePath))
                .ConfigureAwait(false);

            if (!remuxResult.Success)
            {
                return new EngineOperationResult(
                    false,
                    remuxResult.ErrorMessage ?? "No se pudo guardar el clip instantáneo.");
            }

            string fileName = Path.GetFileName(outputFilePath);
            int roundedSec = Math.Max(1, (int)Math.Round(remuxResult.DurationSeconds));
            return new EngineOperationResult(
                true,
                $"Clip guardado en \"{fileName}\" ({roundedSec} s).",
                remuxResult.DurationSeconds);
        }
        finally
        {
            _saveReplayGate.Release();
        }
    }

    public void UpdateReplayBufferDuration(int durationSeconds)
    {
        if (_disposed)
        {
            return;
        }

        int clamped = Math.Clamp(durationSeconds, 10, 180);
        if (_replayConfigSnapshot is not null)
        {
            _replayConfigSnapshot.ReplayBuffer.DurationSeconds = clamped;
        }

        _replaySession?.UpdateReplayDuration(clamped);
    }

    public bool IsReplayHealthyForMonitor(MonitorInfo monitor)
    {
        if (_disposed)
        {
            return false;
        }

        if (!_sessionGate.Wait(0))
        {
            return false;
        }

        try
        {
            if (_replaySession is null || _replayMonitor is null || _replayConfigSnapshot is null)
            {
                return false;
            }

            if (_replaySession.HasError)
            {
                return false;
            }

            bool sameMonitor =
                string.Equals(_replayMonitor.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase) &&
                _replayMonitor.Handle == monitor.Handle &&
                _replayMonitor.Width == monitor.Width &&
                _replayMonitor.Height == monitor.Height;

            if (!sameMonitor)
            {
                return false;
            }

            bool wantsAudio = _replayConfigSnapshot.Audio.CaptureSystemAudio || _replayConfigSnapshot.Audio.CaptureMicrophone;
            if (wantsAudio && !_replaySession.HasAudioSource)
            {
                return false;
            }

            if (_replaySession.CaptureWidth <= 800 && _replaySession.CaptureHeight <= 600)
            {
                return false;
            }

            return true;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<EngineOperationResult> StartSessionAsync(
        nint? monitorHandle,
        nint targetWindowHandle,
        Func<GraphicsCaptureItem> createCaptureItem,
        AppConfig config,
        string outputFilePath,
        string targetSummary,
        Task? waitBeforeAudioStart)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _sessionGate.WaitAsync();
        try
        {
            if (_activeSession is not null)
            {
                CaptureSession previous = _activeSession;
                _activeSession = null;
                await Task.Run(() => previous.StopAndFinalize());
            }

            if (_replaySession is not null)
            {
                await StopReplaySessionLockedAsync();
            }

            (CaptureSession? session, EngineOperationResult result) = await Task.Run(() =>
                TryCreateAndStartDirectSession(
                    monitorHandle,
                    targetWindowHandle,
                    createCaptureItem,
                    config,
                    outputFilePath,
                    targetSummary,
                    waitBeforeAudioStart,
                    OnSessionUnexpectedStop));

            if (!result.Success || session is null)
            {
                if (_replayWanted && _replaySession is null && _replayConfigSnapshot is not null)
                {
                    (CaptureSession? restored, EngineOperationResult restoreResult) = await StartReplaySessionInternalAsync(
                        _replayMonitor,
                        _replayConfigSnapshot);

                    if (restoreResult.Success && restored is not null)
                    {
                        _replaySession = restored;
                    }
                    else
                    {
                        _replayWanted = false;
                    }
                }

                return result;
            }

            _activeSession = session;
            return result;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<(CaptureSession? Session, EngineOperationResult Result)> StartReplaySessionInternalAsync(
        MonitorInfo? monitor,
        AppConfig config)
    {
        MonitorInfo? targetMonitor = monitor ?? WindowEnumerator.GetMonitors().FirstOrDefault();
        if (targetMonitor is null)
        {
            return (null, new EngineOperationResult(false, "No se detectó ningún monitor activo."));
        }

        return await Task.Run(() => TryCreateAndStartReplaySession(
            targetMonitor.Handle,
            () => WgcInterop.CreateItemForMonitor(targetMonitor.Handle),
            config,
            targetMonitor.DisplayName,
            OnReplayUnexpectedStop));
    }

    private async Task StopReplaySessionLockedAsync()
    {
        if (_replaySession is null)
        {
            return;
        }

        CaptureSession replay = _replaySession;
        _replaySession = null;
        await Task.Run(() => replay.StopSilently());
    }

    private static (CaptureSession? Session, EngineOperationResult Result) TryCreateAndStartDirectSession(
        nint? monitorHandle,
        nint targetWindowHandle,
        Func<GraphicsCaptureItem> createCaptureItem,
        AppConfig config,
        string outputFilePath,
        string targetSummary,
        Task? waitBeforeAudioStart,
        Action<string> onUnexpectedStop)
    {
        CaptureSession? session = null;
        try
        {
            session = CaptureSession.StartDirect(monitorHandle, targetWindowHandle, createCaptureItem, config, outputFilePath, waitBeforeAudioStart, onUnexpectedStop);
            string msg = session.BuildStartMessage(config.Video.Fps, targetSummary);
            return (session, new EngineOperationResult(true, msg));
        }
        catch (Exception ex)
        {
            session?.Dispose();
            TryDeleteEmptyFile(outputFilePath);
            return (null, new EngineOperationResult(false, $"No se pudo iniciar la grabación: {ex.Message}"));
        }
    }

    private static (CaptureSession? Session, EngineOperationResult Result) TryCreateAndStartReplaySession(
        nint monitorHandle,
        Func<GraphicsCaptureItem> createCaptureItem,
        AppConfig config,
        string targetSummary,
        Action<string> onUnexpectedStop)
    {
        CaptureSession? session = null;
        try
        {
            session = CaptureSession.StartReplay(monitorHandle, createCaptureItem, config, onUnexpectedStop);
            string msg = session.BuildReplayStartMessage(config.ReplayBuffer.DurationSeconds, config.Video.Fps, targetSummary);
            bool wantsAudio = config.Audio.CaptureSystemAudio || config.Audio.CaptureMicrophone;
            bool needsHealthRecheck = (wantsAudio && !session.HasAudioSource)
                || (session.CaptureWidth <= 800 && session.CaptureHeight <= 600);
            return (session, new EngineOperationResult(true, msg, NeedsHealthRecheck: needsHealthRecheck));
        }
        catch (Exception ex)
        {
            session?.Dispose();
            return (null, new EngineOperationResult(false, $"No se pudo iniciar el clip instantáneo: {ex.Message}"));
        }
    }

    private void OnSessionUnexpectedStop(string reason)
    {
        if (_disposed) return;
        RecordingUnexpectedlyStopped?.Invoke(this, reason);
    }

    private async void OnReplayUnexpectedStop(string reason)
    {
        if (_disposed) return;

        try
        {
            await _sessionGate.WaitAsync();
            try
            {
                _replayWanted = false;
                await StopReplaySessionLockedAsync();
            }
            catch
            {
                // Ignorar errores al limpiar la sesión detenida.
            }
            finally
            {
                _sessionGate.Release();
            }

            if (!_disposed)
            {
                ReplayBufferUnexpectedlyStopped?.Invoke(this, reason);
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar si el motor ya fue liberado al cerrar la aplicación.
        }
        catch (Exception ex)
        {
            CrashLogger.Log("MediaFoundationRecorderEngine.OnReplayUnexpectedStop", ex);
        }
    }

    private static AppConfig CloneConfig(AppConfig source)
    {
        return new AppConfig
        {
            OutputDirectory = source.OutputDirectory,
            PreferredMonitorDeviceName = source.PreferredMonitorDeviceName,
            Video = new VideoSettings
            {
                Fps = source.Video.Fps,
                ResolutionScale = source.Video.ResolutionScale,
                RateControl = source.Video.RateControl,
                BitrateKbps = source.Video.BitrateKbps,
                QualityLevel = source.Video.QualityLevel,
                Encoder = source.Video.Encoder,
                KeyframeIntervalSeconds = source.Video.KeyframeIntervalSeconds,
                CaptureCursor = source.Video.CaptureCursor
            },
            Audio = new AudioSettings
            {
                CaptureSystemAudio = source.Audio.CaptureSystemAudio,
                SystemAudioVolume = source.Audio.SystemAudioVolume,
                CaptureMicrophone = source.Audio.CaptureMicrophone,
                MicrophoneVolume = source.Audio.MicrophoneVolume,
                AudioBitrateKbps = source.Audio.AudioBitrateKbps
            },
            ReplayBuffer = new ReplayBufferSettings
            {
                Enabled = source.ReplayBuffer.Enabled,
                DurationSeconds = source.ReplayBuffer.DurationSeconds
            }
        };
    }

    private static void TryDeleteEmptyFile(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == 0)
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignorar si no se puede limpiar el archivo temporal.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _sessionGate.Wait(TimeSpan.FromSeconds(5));
        try
        {
            if (_activeSession is not null)
            {
                CaptureSession session = _activeSession;
                _activeSession = null;
                session.StopAndFinalize();
            }

            if (_replaySession is not null)
            {
                CaptureSession replay = _replaySession;
                _replaySession = null;
                replay.StopSilently();
            }
        }
        finally
        {
            if (_sessionGate.CurrentCount == 0)
            {
                _sessionGate.Release();
            }
            _sessionGate.Dispose();
        }

        _saveReplayGate.Dispose();
    }

    private sealed class CaptureSession : IDisposable
    {
        private const long HnsPerSecond = 10_000_000L;
        private const int AudioChunkFrames = 960; // 20 ms a 48 kHz
        private const int GpuRingCount = 4;

        private readonly string? _outputFilePath;
        private readonly int _fps;
        private readonly ID3D11Device _d3dDevice;
        private readonly ID3D11DeviceContext _d3dContext;
        private readonly IVideoCaptureSource _videoCapture;
        private readonly WasapiAudioCapture? _audioCapture;
        private readonly MediaFoundationMp4Writer _mp4Writer;
        private readonly ReplayBuffer? _replayBuffer;
        private readonly ReplayFragmentInterceptStream? _interceptStream;
        private readonly MFByteStream? _mfByteStream;
        private readonly ID3D11Texture2D[] _gpuRingTextures;
        private readonly CancellationTokenSource _cts = new();
        private readonly Stopwatch _clock = new();

        private readonly Action<string> _onUnexpectedStop;
        private Thread? _videoThread;
        private Thread? _audioThread;
        private int _stoppingFlag;
        private int _unexpectedNotified;
        private string? _pumpError;
        private bool _disposed;

        public string? AudioWarning => _audioCapture?.WarningMessage;
        public bool HasAudioSource => _audioCapture is not null && _audioCapture.HasActiveSource;
        public bool HasError => Volatile.Read(ref _pumpError) is not null;
        public int CaptureWidth => _videoCapture.CaptureWidth;
        public int CaptureHeight => _videoCapture.CaptureHeight;

        private CaptureSession(
            string? outputFilePath,
            int fps,
            ID3D11Device d3dDevice,
            ID3D11DeviceContext d3dContext,
            IVideoCaptureSource videoCapture,
            WasapiAudioCapture? audioCapture,
            MediaFoundationMp4Writer mp4Writer,
            ReplayBuffer? replayBuffer,
            ReplayFragmentInterceptStream? interceptStream,
            MFByteStream? mfByteStream,
            ID3D11Texture2D[] gpuRingTextures,
            Action<string> onUnexpectedStop)
        {
            _outputFilePath = outputFilePath;
            _fps = fps;
            _d3dDevice = d3dDevice;
            _d3dContext = d3dContext;
            _videoCapture = videoCapture;
            _audioCapture = audioCapture;
            _mp4Writer = mp4Writer;
            _replayBuffer = replayBuffer;
            _interceptStream = interceptStream;
            _mfByteStream = mfByteStream;
            _gpuRingTextures = gpuRingTextures;
            _onUnexpectedStop = onUnexpectedStop;
        }

        public static CaptureSession StartDirect(
            nint? monitorHandle,
            nint targetWindowHandle,
            Func<GraphicsCaptureItem> createCaptureItem,
            AppConfig config,
            string outputFilePath,
            Task? waitBeforeAudioStart,
            Action<string> onUnexpectedStop)
        {
            string? folder = Path.GetDirectoryName(outputFilePath);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            return StartCore(
                monitorHandle,
                targetWindowHandle,
                createCaptureItem,
                config,
                outputFilePath,
                isReplay: false,
                waitBeforeAudioStart,
                onUnexpectedStop);
        }

        public static CaptureSession StartReplay(
            nint monitorHandle,
            Func<GraphicsCaptureItem> createCaptureItem,
            AppConfig config,
            Action<string> onUnexpectedStop)
        {
            return StartCore(
                monitorHandle,
                targetWindowHandle: 0,
                createCaptureItem,
                config,
                outputFilePath: null,
                isReplay: true,
                waitBeforeAudioStart: null,
                onUnexpectedStop);
        }

        private static CaptureSession StartCore(
            nint? monitorHandle,
            nint targetWindowHandle,
            Func<GraphicsCaptureItem> createCaptureItem,
            AppConfig config,
            string? outputFilePath,
            bool isReplay,
            Task? waitBeforeAudioStart,
            Action<string> onUnexpectedStop)
        {
            int fps = Math.Clamp(config.Video.Fps, 15, 240);

            ID3D11Device? d3dDevice = null;
            ID3D11DeviceContext? d3dContext = null;
            IVideoCaptureSource? videoCapture = null;
            WasapiAudioCapture? audioCapture = null;
            MediaFoundationMp4Writer? mp4Writer = null;
            ReplayBuffer? replayBuffer = null;
            ReplayFragmentInterceptStream? interceptStream = null;
            MFByteStream? mfByteStream = null;
            ID3D11Texture2D[] ringTextures = Array.Empty<ID3D11Texture2D>();

            try
            {
                if (monitorHandle is { } hMonitor &&
                    DxgiDesktopCapture.TryCreate(
                        hMonitor,
                        config.Video.CaptureCursor,
                        out ID3D11Device? dxgiDevice,
                        out ID3D11DeviceContext? dxgiContext,
                        out DxgiDesktopCapture? dxgiCapture))
                {
                    d3dDevice = dxgiDevice;
                    d3dContext = dxgiContext;
                    videoCapture = dxgiCapture;
                }
                else
                {
                    (d3dDevice, d3dContext) = CreateMultithreadedD3D11Device();

                    GraphicsCaptureItem item = createCaptureItem();
                    videoCapture = new WgcVideoCapture(
                        d3dDevice,
                        d3dContext,
                        item,
                        config.Video.CaptureCursor,
                        notifyClosedOnResize: monitorHandle.HasValue,
                        targetWindowHandle: targetWindowHandle);
                }

                bool wantsAudio = config.Audio.CaptureSystemAudio || config.Audio.CaptureMicrophone;
                if (wantsAudio)
                {
                    audioCapture = new WasapiAudioCapture(config.Audio);
                }

                bool hasAudio = audioCapture is not null && audioCapture.HasActiveSource;

                if (isReplay)
                {
                    replayBuffer = new ReplayBuffer(config.ReplayBuffer.DurationSeconds);
                    interceptStream = new ReplayFragmentInterceptStream(replayBuffer);
                    mfByteStream = new MFByteStream(interceptStream, disposeStream: false);
                    using (IMFAttributes? bsAttrs = mfByteStream.QueryInterfaceOrNull<IMFAttributes>())
                    {
                        if (bsAttrs is not null)
                        {
                            bsAttrs.Set(ByteStreamAttributeKeys.ContentType, "video/mp4");
                            bsAttrs.Set(ByteStreamAttributeKeys.OriginName, "replay.mp4");
                        }
                    }

                    mp4Writer = new MediaFoundationMp4Writer(
                        d3dDevice,
                        d3dContext,
                        mfByteStream,
                        videoCapture.CaptureWidth,
                        videoCapture.CaptureHeight,
                        config.Video,
                        config.Audio,
                        hasAudio,
                        onBeforeReset: interceptStream.Reset);
                }
                else
                {
                    mp4Writer = new MediaFoundationMp4Writer(
                        d3dDevice,
                        d3dContext,
                        outputFilePath!,
                        videoCapture.CaptureWidth,
                        videoCapture.CaptureHeight,
                        config.Video,
                        config.Audio,
                        hasAudio);
                }

                int ringCount = mp4Writer.IsHardwareAccelerated ? GpuRingCount : 1;
                ringTextures = CreateSubmissionRing(
                    d3dDevice,
                    videoCapture.CaptureWidth,
                    videoCapture.CaptureHeight,
                    ringCount);

                var session = new CaptureSession(
                    outputFilePath,
                    fps,
                    d3dDevice,
                    d3dContext,
                    videoCapture,
                    audioCapture,
                    mp4Writer,
                    replayBuffer,
                    interceptStream,
                    mfByteStream,
                    ringTextures,
                    onUnexpectedStop);

                session.BeginPumps(waitBeforeAudioStart);
                return session;
            }
            catch
            {
                foreach (ID3D11Texture2D tex in ringTextures)
                {
                    try { tex.Dispose(); } catch { }
                }

                try { mp4Writer?.Dispose(); } catch { }
                try { mfByteStream?.Dispose(); } catch { }
                try { interceptStream?.Dispose(); } catch { }
                try { replayBuffer?.Clear(); } catch { }
                try { audioCapture?.Dispose(); } catch { }
                try { videoCapture?.Dispose(); } catch { }
                try { d3dContext?.Dispose(); } catch { }
                try { d3dDevice?.Dispose(); } catch { }
                throw;
            }
        }

        public string BuildStartMessage(int fps, string targetSummary)
        {
            string backend = _mp4Writer.BackendLabel;
            string resolution = $"{_mp4Writer.OutputWidth}×{_mp4Writer.OutputHeight}";
            string message = _mp4Writer.UsedCpuFallback
                ? $"Grabando \"{targetSummary}\" a {fps} FPS ({resolution}) con procesador (respaldo automático)."
                : $"Grabando \"{targetSummary}\" a {fps} FPS ({resolution}) con {backend}.";

            if (!string.IsNullOrWhiteSpace(AudioWarning))
            {
                message = $"{message} {AudioWarning}";
            }

            return message;
        }

        public string BuildReplayStartMessage(int durationSeconds, int fps, string targetSummary)
        {
            string backend = _mp4Writer.BackendLabel;
            string resolution = $"{_mp4Writer.OutputWidth}×{_mp4Writer.OutputHeight}";
            string message = _mp4Writer.UsedCpuFallback
                ? $"Clip instantáneo listo ({durationSeconds} s) en \"{targetSummary}\" a {fps} FPS ({resolution}) con procesador (respaldo automático)."
                : $"Clip instantáneo listo ({durationSeconds} s) en \"{targetSummary}\" a {fps} FPS ({resolution}) con {backend}.";

            if (!string.IsNullOrWhiteSpace(AudioWarning))
            {
                message = $"{message} {AudioWarning}";
            }

            return message;
        }

        public void UpdateReplayDuration(int seconds)
        {
            _replayBuffer?.UpdateMaxDurationSeconds(seconds);
        }

        public async Task<ReplayBufferSnapshot?> CaptureReplaySnapshotAsync(int requestedDurationSeconds, TimeSpan flushWaitTimeout)
        {
            if (_replayBuffer is null)
            {
                return null;
            }

            long beforeSequence = _replayBuffer.CurrentSequence;
            _ = _mp4Writer.TryForceKeyFrame();

            try
            {
                await _replayBuffer
                    .WaitForNextFragmentAsync(beforeSequence, flushWaitTimeout, _cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Si se cancela mientras espera el keyframe, usamos lo que ya está en el búfer.
            }

            return _replayBuffer.TakeSnapshot(requestedDurationSeconds);
        }

        private void BeginPumps(Task? waitBeforeAudioStart)
        {
            _videoCapture.Closed += OnCaptureClosed;
            _videoCapture.WaitForFirstFrame(TimeSpan.FromMilliseconds(800), _cts.Token);

            // El tono de inicio se reproduce en paralelo con la inicialización; solo esperamos lo que falte antes de abrir WASAPI.
            if (_audioCapture is not null && _audioCapture.HasActiveSource &&
                waitBeforeAudioStart is not null && !waitBeforeAudioStart.IsCompleted)
            {
                try
                {
                    waitBeforeAudioStart.Wait(TimeSpan.FromMilliseconds(600), _cts.Token);
                }
                catch
                {
                    // Ignorar si se cancela la sesión durante el arranque.
                }
            }

            _clock.Start();
            _audioCapture?.Start();

            _videoThread = new Thread(VideoPumpLoop)
            {
                Name = _replayBuffer is not null ? "MaiTape.ReplayVideoPump" : "MaiTape.VideoPump",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _videoThread.SetApartmentState(ApartmentState.MTA);
            _videoThread.Start();

            if (_audioCapture is not null && _audioCapture.HasActiveSource)
            {
                _audioThread = new Thread(AudioPumpLoop)
                {
                    Name = _replayBuffer is not null ? "MaiTape.ReplayAudioPump" : "MaiTape.AudioPump",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _audioThread.SetApartmentState(ApartmentState.MTA);
                _audioThread.Start();
            }
        }

        private void VideoPumpLoop()
        {
            try
            {
                long frameDurationHns = Math.Max(1L, HnsPerSecond / _fps);
                long tickIndex = 0;
                int ringIndex = 0;

                while (!_cts.IsCancellationRequested)
                {
                    long targetHns = tickIndex * HnsPerSecond / _fps;
                    long nowHns = GetElapsedHns();

                    if (nowHns < targetHns)
                    {
                        double remainingMs = (targetHns - nowHns) / 10_000.0;
                        if (remainingMs >= 2.0)
                        {
                            Thread.Sleep((int)(remainingMs - 1.0));
                        }
                        else
                        {
                            Thread.SpinWait(64);
                        }
                        continue;
                    }

                    // Si el encoder se atrasó más de un intervalo completo, avanzamos la rejilla para mantener sincronía A/V.
                    long behindTicks = (nowHns - targetHns) / frameDurationHns;
                    if (behindTicks > 1)
                    {
                        tickIndex += behindTicks;
                        targetHns = tickIndex * HnsPerSecond / _fps;
                    }

                    long nextTargetHns = (tickIndex + 1) * HnsPerSecond / _fps;
                    long durationHns = Math.Max(1L, nextTargetHns - targetHns);

                    ID3D11Texture2D staging = _gpuRingTextures[ringIndex];
                    ringIndex = (ringIndex + 1) % _gpuRingTextures.Length;

                    if (_videoCapture.PumpAndCopyLatestFrameTo(staging))
                    {
                        _mp4Writer.WriteVideoFrameFromGpu(staging, targetHns, durationHns);
                    }

                    tickIndex++;
                }
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _stoppingFlag) == 0)
                {
                    string prefix = _replayBuffer is not null
                        ? "El clip instantáneo se detuvo por un error de video"
                        : "La grabación se interrumpió por un error de video";
                    NotifyUnexpectedStop($"{prefix}: {ex.Message}");
                }
            }
        }

        private void AudioPumpLoop()
        {
            try
            {
                const long chunkDurationHns = AudioChunkFrames * HnsPerSecond / WasapiAudioCapture.SampleRate;
                short[] pcmBuffer = new short[AudioChunkFrames * WasapiAudioCapture.Channels];
                long chunkIndex = 0;

                while (!_cts.IsCancellationRequested)
                {
                    long targetHns = chunkIndex * AudioChunkFrames * HnsPerSecond / WasapiAudioCapture.SampleRate;
                    long nowHns = GetElapsedHns();

                    if (nowHns < targetHns)
                    {
                        double remainingMs = (targetHns - nowHns) / 10_000.0;
                        if (remainingMs >= 2.0)
                        {
                            Thread.Sleep((int)(remainingMs - 1.0));
                        }
                        else
                        {
                            Thread.Sleep(1);
                        }
                        continue;
                    }

                    _audioCapture!.ReadMixedPcm16(pcmBuffer);
                    _mp4Writer.WriteAudioPcm16(pcmBuffer, targetHns, chunkDurationHns);
                    chunkIndex++;
                }
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _stoppingFlag) == 0)
                {
                    string prefix = _replayBuffer is not null
                        ? "El clip instantáneo se detuvo por un error de audio"
                        : "La grabación se interrumpió por un error de audio";
                    NotifyUnexpectedStop($"{prefix}: {ex.Message}");
                }
            }
        }

        private long GetElapsedHns()
            => (long)(_clock.Elapsed.Ticks * (HnsPerSecond / (double)TimeSpan.TicksPerSecond));

        private void OnCaptureClosed(object? sender, CaptureClosedEventArgs e)
        {
            if (Volatile.Read(ref _stoppingFlag) == 0)
            {
                string message = _replayBuffer is not null
                    ? e.Reason
                    : $"{e.Reason} Se guardó lo grabado hasta el momento.";
                NotifyUnexpectedStop(message);
            }
        }

        private void NotifyUnexpectedStop(string reason)
        {
            Interlocked.CompareExchange(ref _pumpError, reason, null);
            if (Interlocked.Exchange(ref _unexpectedNotified, 1) == 0)
            {
                _onUnexpectedStop(reason);
            }
        }

        public EngineOperationResult StopAndFinalize()
        {
            StopPumps();

            Exception? finalizeError = null;
            try
            {
                _mp4Writer.FinalizeAndClose();
            }
            catch (Exception ex)
            {
                finalizeError = ex;
            }

            Dispose();

            if (finalizeError is not null)
            {
                if (!string.IsNullOrWhiteSpace(_outputFilePath))
                {
                    TryDeleteEmptyFile(_outputFilePath);
                }
                return new EngineOperationResult(false, $"No se pudo finalizar el archivo MP4: {finalizeError.Message}");
            }

            if (string.IsNullOrWhiteSpace(_outputFilePath) || !File.Exists(_outputFilePath) || new FileInfo(_outputFilePath).Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(_outputFilePath))
                {
                    TryDeleteEmptyFile(_outputFilePath);
                }

                return new EngineOperationResult(
                    false,
                    _pumpError ?? "No se generó ningún fotograma válido para guardar el video.");
            }

            if (_pumpError is not null)
            {
                return new EngineOperationResult(true, _pumpError, WasInterrupted: true);
            }

            return new EngineOperationResult(true, "Grabación guardada correctamente.");
        }

        public void StopSilently()
        {
            StopPumps();
            try
            {
                _mp4Writer.FinalizeAndClose();
            }
            catch
            {
                // Al detener el clip instantáneo en silencio ignoramos errores de cierre del sink.
            }

            Dispose();
        }

        private void StopPumps()
        {
            Interlocked.Exchange(ref _stoppingFlag, 1);
            _videoCapture.Closed -= OnCaptureClosed;
            _cts.Cancel();

            try { _videoThread?.Join(TimeSpan.FromSeconds(5)); } catch { }
            try { _audioThread?.Join(TimeSpan.FromSeconds(3)); } catch { }

            _videoCapture.StopCapture();
            try { _audioCapture?.Stop(); } catch { }
        }

        private static (ID3D11Device Device, ID3D11DeviceContext Context) CreateMultithreadedD3D11Device()
        {
            FeatureLevel[] levels =
            [
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            ];

            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;

            try
            {
                D3D11.D3D11CreateDevice(
                    null!,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    levels,
                    out device,
                    out context).CheckError();
            }
            catch
            {
                device?.Dispose();
                context?.Dispose();

                D3D11.D3D11CreateDevice(
                    null!,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    levels,
                    out device,
                    out context).CheckError();
            }

            using ID3D11Multithread? multithread = device!.QueryInterfaceOrNull<ID3D11Multithread>();
            multithread?.SetMultithreadProtected(true);

            return (device, context!);
        }

        private static ID3D11Texture2D[] CreateSubmissionRing(ID3D11Device device, int width, int height, int count)
        {
            var desc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };

            var ring = new ID3D11Texture2D[count];
            for (int i = 0; i < count; i++)
            {
                ring[i] = device.CreateTexture2D(desc);
            }

            return ring;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            StopPumps();

            try { _mp4Writer.Dispose(); } catch { }
            try { _mfByteStream?.Dispose(); } catch { }
            try { _interceptStream?.Dispose(); } catch { }
            try { _replayBuffer?.Clear(); } catch { }
            try { _audioCapture?.Dispose(); } catch { }
            try { _videoCapture.Dispose(); } catch { }

            foreach (ID3D11Texture2D tex in _gpuRingTextures)
            {
                try { tex.Dispose(); } catch { }
            }

            try { _d3dContext.Dispose(); } catch { }
            try { _d3dDevice.Dispose(); } catch { }
            _cts.Dispose();
        }
    }
}
