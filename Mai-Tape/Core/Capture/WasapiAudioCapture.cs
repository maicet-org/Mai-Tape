using MaiTape.Core.Config;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // WasapiLoopbackCapture y WasapiCapture siguen siendo estables y síncronos en NAudio 3.3.0.

namespace MaiTape.Core.Capture;

internal sealed class WasapiAudioCapture : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;

    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient? _notificationClient;
    private readonly ManagedAudioChannel? _systemChannel;
    private readonly ManagedAudioChannel? _micChannel;
    private readonly float _systemVolume;
    private readonly float _micVolume;
    private readonly SemaphoreSlim _recoverySignal = new(0, 1);
    private readonly CancellationTokenSource _recoveryCts = new();

    private int _systemReconnectRequested;
    private int _micReconnectRequested;
    private Task? _recoveryTask;
    private float[] _mixScratch = Array.Empty<float>();
    private float[] _sourceScratch = Array.Empty<float>();
    private bool _started;
    private bool _disposed;

    public bool HasActiveSource =>
        (_systemChannel?.IsConnected == true) || (_micChannel?.IsConnected == true);

    public string? WarningMessage { get; }

    public WasapiAudioCapture(AudioSettings settings)
    {
        _systemVolume = (float)Math.Clamp(settings.SystemAudioVolume, 0.0, 2.0);
        _micVolume = (float)Math.Clamp(settings.MicrophoneVolume, 0.0, 2.0);

        var warnings = new List<string>();
        _enumerator = new MMDeviceEnumerator();

        if (settings.CaptureSystemAudio)
        {
            _systemChannel = new ManagedAudioChannel(
                isLoopback: true,
                onNeedsReconnect: () => RequestReconnect(system: true, mic: false));

            string? err = _systemChannel.TryAttachOrSwap(_enumerator);
            if (!string.IsNullOrWhiteSpace(err))
            {
                warnings.Add($"No se pudo abrir el sonido de la PC ({err}).");
            }
        }

        if (settings.CaptureMicrophone)
        {
            _micChannel = new ManagedAudioChannel(
                isLoopback: false,
                onNeedsReconnect: () => RequestReconnect(system: false, mic: true));

            string? err = _micChannel.TryAttachOrSwap(_enumerator);
            if (!string.IsNullOrWhiteSpace(err))
            {
                warnings.Add($"No se pudo abrir el micrófono ({err}).");
            }
        }

        try
        {
            _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notificationClient.DeviceStateChanged += OnDeviceStateChanged;
            _notificationClient.DeviceAdded += OnDeviceAdded;
            _notificationClient.DeviceRemoved += OnDeviceRemoved;
            _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;
        }
        catch
        {
            // Si el registro de notificaciones falla, la reconexión periódica seguirá cubriendo canales desconectados.
        }

        if (warnings.Count > 0)
        {
            WarningMessage = string.Join(" ", warnings);
        }
    }

    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        _started = true;
        _systemChannel?.Start();
        _micChannel?.Start();

        _recoveryTask = Task.Run(() => RecoveryLoopAsync(_recoveryCts.Token));
    }

    public void Stop()
    {
        _started = false;
        _systemChannel?.Stop();
        _micChannel?.Stop();
    }

    public void ReadMixedPcm16(Span<short> interleavedStereo)
    {
        if (interleavedStereo.IsEmpty)
        {
            return;
        }

        int sampleCount = interleavedStereo.Length;
        if (_mixScratch.Length < sampleCount)
        {
            _mixScratch = new float[sampleCount];
            _sourceScratch = new float[sampleCount];
        }

        Span<float> mix = _mixScratch.AsSpan(0, sampleCount);
        Span<float> src = _sourceScratch.AsSpan(0, sampleCount);
        mix.Clear();

        if (_systemChannel is not null && _systemVolume > 0.0001f)
        {
            _systemChannel.ReadStereo48k(src);
            for (int i = 0; i < sampleCount; i++)
            {
                mix[i] += src[i] * _systemVolume;
            }
        }
        else
        {
            _systemChannel?.DiscardAvailable(sampleCount);
        }

        if (_micChannel is not null && _micVolume > 0.0001f)
        {
            _micChannel.ReadStereo48k(src);
            for (int i = 0; i < sampleCount; i++)
            {
                mix[i] += src[i] * _micVolume;
            }
        }
        else
        {
            _micChannel?.DiscardAvailable(sampleCount);
        }

        for (int i = 0; i < sampleCount; i++)
        {
            float clamped = Math.Clamp(mix[i], -1.0f, 1.0f);
            interleavedStereo[i] = (short)Math.Round(clamped * 32767.0f);
        }
    }

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
        => OnEndpointChanged(null);

    private void OnDeviceAdded(object? sender, DeviceNotificationEventArgs e)
        => OnEndpointChanged(null);

    private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs e)
        => OnEndpointChanged(null);

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        if (e.Role is Role.Multimedia or Role.Console or Role.Communications)
        {
            OnEndpointChanged(e.Flow);
        }
    }

    private void OnEndpointChanged(DataFlow? flow)
    {
        if (_disposed)
        {
            return;
        }

        if (flow is null)
        {
            RequestReconnect(system: _systemChannel is not null, mic: _micChannel is not null);
            return;
        }

        if (flow == DataFlow.Render && _systemChannel is not null)
        {
            RequestReconnect(system: true, mic: false);
        }
        else if (flow == DataFlow.Capture && _micChannel is not null)
        {
            RequestReconnect(system: false, mic: true);
        }
        else if (flow == DataFlow.All)
        {
            RequestReconnect(system: _systemChannel is not null, mic: _micChannel is not null);
        }
    }

    private void RequestReconnect(bool system, bool mic)
    {
        if (_disposed)
        {
            return;
        }

        bool any = false;
        if (system && _systemChannel is not null)
        {
            Interlocked.Exchange(ref _systemReconnectRequested, 1);
            any = true;
        }

        if (mic && _micChannel is not null)
        {
            Interlocked.Exchange(ref _micReconnectRequested, 1);
            any = true;
        }

        if (!any)
        {
            return;
        }

        try
        {
            if (_recoverySignal.CurrentCount == 0)
            {
                _recoverySignal.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignorar si ya se está liberando.
        }
        catch (SemaphoreFullException)
        {
            // Ya hay una señal pendiente.
        }
    }

    private async Task RecoveryLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool hasDisconnected =
                    (_systemChannel is not null && !_systemChannel.IsConnected) ||
                    (_micChannel is not null && !_micChannel.IsConnected);

                TimeSpan waitTimeout = hasDisconnected
                    ? TimeSpan.FromSeconds(3)
                    : Timeout.InfiniteTimeSpan;

                bool signaled = await _recoverySignal.WaitAsync(waitTimeout, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    break;
                }

                // Debounce breve para agrupar ráfagas de eventos al conectar/desconectar dispositivos USB/Bluetooth.
                if (signaled)
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                }

                bool checkSystem = Interlocked.Exchange(ref _systemReconnectRequested, 0) != 0
                    || (_systemChannel is not null && !_systemChannel.IsConnected);
                bool checkMic = Interlocked.Exchange(ref _micReconnectRequested, 0) != 0
                    || (_micChannel is not null && !_micChannel.IsConnected);

                if (checkSystem && _systemChannel is not null && !_disposed)
                {
                    _ = _systemChannel.TryAttachOrSwap(_enumerator);
                }

                if (checkMic && _micChannel is not null && !_disposed)
                {
                    _ = _micChannel.TryAttachOrSwap(_enumerator);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cierre normal del worker de reconexión.
        }
        catch
        {
            // Nunca dejar que una excepción de enumeración de audio derribe el proceso.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _started = false;

        if (_notificationClient is not null)
        {
            _notificationClient.DeviceStateChanged -= OnDeviceStateChanged;
            _notificationClient.DeviceAdded -= OnDeviceAdded;
            _notificationClient.DeviceRemoved -= OnDeviceRemoved;
            _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged;
            try { _notificationClient.Dispose(); } catch { }
        }

        try { _recoveryCts.Cancel(); } catch { }
        try
        {
            if (_recoverySignal.CurrentCount == 0)
            {
                _recoverySignal.Release();
            }
        }
        catch { }

        try { _recoveryTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }

        _systemChannel?.Dispose();
        _micChannel?.Dispose();

        try { _enumerator.Dispose(); } catch { }
        _recoverySignal.Dispose();
        _recoveryCts.Dispose();
    }

    private sealed class ManagedAudioChannel : IDisposable
    {
        // Colchón de jitter (~25 ms) y tope de deriva (~160 ms) en muestras float intercaladas (48 kHz * 2 ch).
        private const int RingCapacitySamples = SampleRate * Channels;
        private const int JitterCushionSamples = 1200 * Channels;
        private const int MaxDriftSamples = 7680 * Channels;
        private const int TrimTargetSamples = 1920 * Channels;

        private readonly bool _isLoopback;
        private readonly Action _onNeedsReconnect;
        private readonly object _pipelineLock = new();
        private readonly object _ringLock = new();
        private readonly float[] _convertBuffer = new float[SampleRate * Channels / 10];
        private readonly float[] _ringBuffer = new float[RingCapacitySamples];

        private IWaveIn? _capture;
        private MMDevice? _device;
        private BufferedWaveProvider? _bufferedProvider;
        private ISampleProvider? _outputProvider;
        private string? _currentDeviceId;
        private int _ringHead;
        private int _ringTail;
        private int _ringCount;
        private bool _primed;
        private bool _isStarted;
        private bool _isConnected;
        private bool _disposed;

        public bool IsConnected => Volatile.Read(ref _isConnected);

        public ManagedAudioChannel(bool isLoopback, Action onNeedsReconnect)
        {
            _isLoopback = isLoopback;
            _onNeedsReconnect = onNeedsReconnect;
        }

        public string? TryAttachOrSwap(MMDeviceEnumerator enumerator)
        {
            lock (_pipelineLock)
            {
                if (_disposed)
                {
                    return null;
                }

                MMDevice? targetDevice = null;
                try
                {
                    targetDevice = ResolveDefaultDevice(enumerator);
                    string targetId = targetDevice.ID;

                    if (IsConnected &&
                        _capture is not null &&
                        string.Equals(_currentDeviceId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDevice.Dispose();
                        return null;
                    }

                    DetachCurrentLocked();

                    IWaveIn newCapture = _isLoopback
                        ? new WasapiLoopbackCapture(targetDevice)
                        : new WasapiCapture(targetDevice);

                    WaveFormat waveFormat = newCapture.WaveFormat;
                    var buffered = new BufferedWaveProvider(waveFormat, TimeSpan.FromMilliseconds(500))
                    {
                        DiscardOnBufferOverflow = true,
                        ReadFully = false
                    };

                    ISampleProvider sampleProvider = buffered.ToSampleProvider();
                    if (waveFormat.Channels != Channels)
                    {
                        sampleProvider = new StereoDownmixSampleProvider(sampleProvider);
                    }

                    if (waveFormat.SampleRate != SampleRate)
                    {
                        sampleProvider = new WdlResamplingSampleProvider(sampleProvider, SampleRate);
                    }

                    newCapture.DataAvailable += OnDataAvailable;
                    newCapture.RecordingStopped += OnRecordingStopped;

                    _device = targetDevice;
                    targetDevice = null;
                    _capture = newCapture;
                    _bufferedProvider = buffered;
                    _outputProvider = sampleProvider;
                    _currentDeviceId = targetId;

                    lock (_ringLock)
                    {
                        _primed = false;
                    }

                    if (_isStarted)
                    {
                        _capture.StartRecording();
                    }

                    Volatile.Write(ref _isConnected, true);
                    return null;
                }
                catch (Exception ex)
                {
                    try { targetDevice?.Dispose(); } catch { }
                    DetachCurrentLocked();
                    return ex.Message;
                }
            }
        }

        public void Start()
        {
            lock (_pipelineLock)
            {
                if (_disposed)
                {
                    return;
                }

                _isStarted = true;
                if (_capture is not null && IsConnected)
                {
                    try
                    {
                        _capture.StartRecording();
                    }
                    catch
                    {
                        DetachCurrentLocked();
                        _onNeedsReconnect();
                    }
                }
            }
        }

        public void Stop()
        {
            lock (_pipelineLock)
            {
                _isStarted = false;
                if (_capture is not null)
                {
                    try
                    {
                        _capture.StopRecording();
                    }
                    catch
                    {
                        // Ignorar si ya estaba detenido.
                    }
                }
            }
        }

        public void ReadStereo48k(Span<float> destination)
        {
            destination.Clear();

            lock (_ringLock)
            {
                if (!_primed)
                {
                    if (_ringCount < JitterCushionSamples)
                    {
                        return;
                    }

                    _primed = true;
                }

                if (_ringCount == 0)
                {
                    _primed = false;
                    return;
                }

                int toCopy = Math.Min(destination.Length, _ringCount);
                for (int i = 0; i < toCopy; i++)
                {
                    destination[i] = _ringBuffer[_ringHead];
                    _ringHead = (_ringHead + 1) % RingCapacitySamples;
                }

                _ringCount -= toCopy;
            }
        }

        public void DiscardAvailable(int sampleCount)
        {
            lock (_ringLock)
            {
                int drop = Math.Min(sampleCount, _ringCount);
                _ringHead = (_ringHead + drop) % RingCapacitySamples;
                _ringCount -= drop;
            }
        }

        private MMDevice ResolveDefaultDevice(MMDeviceEnumerator enumerator)
        {
            if (_isLoopback)
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }

            try
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            }
            catch
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (_disposed || e.BytesRecorded <= 0)
            {
                return;
            }

            BufferedWaveProvider? buffered = _bufferedProvider;
            ISampleProvider? output = _outputProvider;
            if (buffered is null || output is null)
            {
                return;
            }

            if (!ReferenceEquals(sender, Volatile.Read(ref _capture)))
            {
                return;
            }

            buffered.AddSamples(e.Buffer, 0, e.BytesRecorded);

            while (!_disposed && ReferenceEquals(sender, Volatile.Read(ref _capture)))
            {
                int read;
                try
                {
                    read = output.Read(_convertBuffer.AsSpan());
                }
                catch
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                // Alinear a pares estéreo completos.
                int aligned = read & ~1;
                if (aligned <= 0)
                {
                    if (read < _convertBuffer.Length)
                    {
                        break;
                    }
                    continue;
                }

                lock (_ringLock)
                {
                    for (int i = 0; i < aligned; i++)
                    {
                        if (_ringCount == RingCapacitySamples)
                        {
                            _ringHead = (_ringHead + 1) % RingCapacitySamples;
                            _ringCount--;
                        }

                        _ringBuffer[_ringTail] = _convertBuffer[i];
                        _ringTail = (_ringTail + 1) % RingCapacitySamples;
                        _ringCount++;
                    }

                    // Recorta muestras viejas si el reloj de audio acumula deriva respecto al reloj de video.
                    if (_ringCount > MaxDriftSamples)
                    {
                        int drop = (_ringCount - TrimTargetSamples) & ~1;
                        _ringHead = (_ringHead + drop) % RingCapacitySamples;
                        _ringCount -= drop;
                    }
                }

                if (read < _convertBuffer.Length)
                {
                    break;
                }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (_disposed || !_isStarted)
            {
                return;
            }

            if (!ReferenceEquals(sender, Volatile.Read(ref _capture)))
            {
                return;
            }

            // Dispositivo invalidado (desconectado o reiniciado): marcamos desconectado y pedimos reconexión.
            Volatile.Write(ref _isConnected, false);
            _onNeedsReconnect();
        }

        private void DetachCurrentLocked()
        {
            Volatile.Write(ref _isConnected, false);
            _currentDeviceId = null;

            IWaveIn? oldCapture = _capture;
            MMDevice? oldDevice = _device;
            _capture = null;
            _device = null;
            _bufferedProvider = null;
            _outputProvider = null;

            if (oldCapture is not null)
            {
                oldCapture.DataAvailable -= OnDataAvailable;
                oldCapture.RecordingStopped -= OnRecordingStopped;
                try { oldCapture.StopRecording(); } catch { }
                try { oldCapture.Dispose(); } catch { }
            }

            if (oldDevice is not null)
            {
                try { oldDevice.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            lock (_pipelineLock)
            {
                if (_disposed) return;
                _disposed = true;
                _isStarted = false;
                DetachCurrentLocked();
            }
        }
    }

    private sealed class StereoDownmixSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _srcChannels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public WaveFormat WaveFormat { get; }

        public StereoDownmixSampleProvider(ISampleProvider source)
        {
            _source = source;
            _srcChannels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, Channels);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        public int Read(Span<float> destination)
        {
            int framesRequested = destination.Length / Channels;
            if (framesRequested <= 0)
            {
                return 0;
            }

            int srcSamplesNeeded = framesRequested * _srcChannels;
            if (_sourceBuffer.Length < srcSamplesNeeded)
            {
                _sourceBuffer = new float[srcSamplesNeeded];
            }

            int srcRead = _source.Read(_sourceBuffer.AsSpan(0, srcSamplesNeeded));
            int framesRead = srcRead / _srcChannels;
            if (framesRead <= 0)
            {
                return 0;
            }

            for (int f = 0; f < framesRead; f++)
            {
                int srcBase = f * _srcChannels;
                int dstBase = f * Channels;

                if (_srcChannels == 1)
                {
                    float mono = _sourceBuffer[srcBase];
                    destination[dstBase] = mono;
                    destination[dstBase + 1] = mono;
                }
                else if (_srcChannels == 2)
                {
                    destination[dstBase] = _sourceBuffer[srcBase];
                    destination[dstBase + 1] = _sourceBuffer[srcBase + 1];
                }
                else
                {
                    // Mezcla surround estándar (5.1 / 7.1): FL/FR + centro (0.707) + surround (0.5).
                    float fl = _sourceBuffer[srcBase];
                    float fr = _sourceBuffer[srcBase + 1];
                    float center = _srcChannels >= 3 ? _sourceBuffer[srcBase + 2] * 0.7071f : 0f;
                    float sl = _srcChannels >= 5 ? _sourceBuffer[srcBase + 4] * 0.5f : 0f;
                    float sr = _srcChannels >= 6 ? _sourceBuffer[srcBase + 5] * 0.5f : 0f;

                    destination[dstBase] = Math.Clamp(fl + center + sl, -1f, 1f);
                    destination[dstBase + 1] = Math.Clamp(fr + center + sr, -1f, 1f);
                }
            }

            return framesRead * Channels;
        }
    }
}
