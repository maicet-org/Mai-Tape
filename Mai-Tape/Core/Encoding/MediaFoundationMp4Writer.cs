using System.IO;
using System.Runtime.InteropServices;
using MaiTape.Core.Capture;
using MaiTape.Core.Config;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace MaiTape.Core.Encoding;

internal sealed unsafe class MediaFoundationMp4Writer : IDisposable
{
    private static readonly Guid CodecApiInterfaceGuid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid CodecApiAvEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CodecApiAvEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    private static readonly Guid CodecApiAvEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CodecApiAvEncMpvGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CodecApiAvEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const uint RateControlCbr = 0;
    private const uint RateControlPeakConstrainedVbr = 1;
    private const uint RateControlUnconstrainedVbr = 2;
    private const uint RateControlQuality = 3;

    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly ReaderWriterLockSlim _writeLock = new();
    private readonly int _captureWidth;
    private readonly int _captureHeight;
    private readonly int _outputWidth;
    private readonly int _outputHeight;
    private readonly string? _outputFilePath;
    private readonly IMFByteStream? _outputByteStream;
    private readonly Action? _onBeforeReset;

    private IMFDXGIDeviceManager? _dxgiManager;
    private IMFSinkWriter? _sinkWriter;
    private ID3D11Texture2D? _cpuStagingTexture;
    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;
    private bool _hasAnySample;
    private bool _finalized;
    private bool _mfStarted;
    private bool _disposed;

    public bool IsHardwareAccelerated { get; private set; }
    public bool UsedCpuFallback { get; private set; }
    public string BackendLabel => IsHardwareAccelerated ? "tarjeta gráfica" : "procesador";
    public int OutputWidth => _outputWidth;
    public int OutputHeight => _outputHeight;

    public MediaFoundationMp4Writer(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        string outputFilePath,
        int captureWidth,
        int captureHeight,
        VideoSettings videoSettings,
        AudioSettings audioSettings,
        bool hasAudio)
        : this(
            d3dDevice,
            d3dContext,
            outputFilePath,
            outputByteStream: null,
            captureWidth,
            captureHeight,
            videoSettings,
            audioSettings,
            hasAudio,
            onBeforeReset: null)
    {
    }

    public MediaFoundationMp4Writer(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        IMFByteStream outputByteStream,
        int captureWidth,
        int captureHeight,
        VideoSettings videoSettings,
        AudioSettings audioSettings,
        bool hasAudio,
        Action? onBeforeReset = null)
        : this(
            d3dDevice,
            d3dContext,
            outputFilePath: null,
            outputByteStream,
            captureWidth,
            captureHeight,
            videoSettings,
            audioSettings,
            hasAudio,
            onBeforeReset)
    {
    }

    private MediaFoundationMp4Writer(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        string? outputFilePath,
        IMFByteStream? outputByteStream,
        int captureWidth,
        int captureHeight,
        VideoSettings videoSettings,
        AudioSettings audioSettings,
        bool hasAudio,
        Action? onBeforeReset)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _outputFilePath = outputFilePath;
        _outputByteStream = outputByteStream;
        _onBeforeReset = onBeforeReset;
        _captureWidth = captureWidth;
        _captureHeight = captureHeight;
        (_outputWidth, _outputHeight) = CalculateOutputSize(captureWidth, captureHeight, videoSettings.ResolutionScale);

        MediaFactory.MFStartup(true).CheckError();
        _mfStarted = true;

        try
        {
            InitializeWriter(videoSettings, audioSettings, hasAudio);
        }
        catch
        {
            CleanupResources();
            if (_mfStarted)
            {
                _mfStarted = false;
                MediaFactory.MFShutdown();
            }
            throw;
        }
    }

    public static (int Width, int Height) CalculateOutputSize(int captureWidth, int captureHeight, ResolutionScale scale)
    {
        int targetHeight = scale switch
        {
            ResolutionScale.P1080 => 1080,
            ResolutionScale.P720 => 720,
            ResolutionScale.P480 => 480,
            _ => captureHeight
        };

        if (scale == ResolutionScale.Native || captureHeight <= targetHeight)
        {
            return (Math.Max(64, captureWidth & ~1), Math.Max(64, captureHeight & ~1));
        }

        double ratio = (double)targetHeight / captureHeight;
        int scaledWidth = (int)Math.Round(captureWidth * ratio);
        int evenWidth = Math.Max(64, scaledWidth & ~1);
        int evenHeight = Math.Max(64, targetHeight & ~1);
        return (evenWidth, evenHeight);
    }

    public static int MapSupportedAacBitrateKbps(int configuredKbps) => configuredKbps switch
    {
        <= 96 => 96,
        <= 128 => 128,
        <= 160 => 160,
        _ => 192
    };

    private void InitializeWriter(VideoSettings videoSettings, AudioSettings audioSettings, bool hasAudio)
    {
        if (videoSettings.Encoder == EncoderPreference.Software)
        {
            ConfigureWriter(useHardware: false, videoSettings, audioSettings, hasAudio);
            IsHardwareAccelerated = false;
            return;
        }

        try
        {
            ConfigureWriter(useHardware: true, videoSettings, audioSettings, hasAudio);
            IsHardwareAccelerated = true;
        }
        catch
        {
            CleanupWriterOnly();
            TryDeletePartialFile();
            _onBeforeReset?.Invoke();

            ConfigureWriter(useHardware: false, videoSettings, audioSettings, hasAudio);
            IsHardwareAccelerated = false;
            UsedCpuFallback = true;
        }
    }

    private void ConfigureWriter(bool useHardware, VideoSettings videoSettings, AudioSettings audioSettings, bool hasAudio)
    {
        int fps = Math.Clamp(videoSettings.Fps, 15, 240);
        uint bitrateBps = (uint)Math.Clamp(videoSettings.BitrateKbps, 500, 100000) * 1000u;

        using IMFAttributes writerAttributes = MediaFactory.MFCreateAttributes(_outputByteStream is not null ? 5u : 4u);
        writerAttributes.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, useHardware ? 1u : 0u);
        writerAttributes.Set(SinkWriterAttributeKeys.DisableThrottling, 1u);
        if (_outputByteStream is not null)
        {
            writerAttributes.Set(TranscodeAttributeKeys.TranscodeContainertype, TranscodeContainerTypeGuids.Fmpeg4);
        }

        if (useHardware)
        {
            _dxgiManager = MediaFactory.MFCreateDXGIDeviceManager();
            _dxgiManager.ResetDevice(_d3dDevice).CheckError();
            writerAttributes.DxgiManager = _dxgiManager;
        }
        else
        {
            EnsureCpuStagingTexture();
        }

        if (_outputByteStream is not null)
        {
            try
            {
                ConfigureSinkWriterFromByteStream(writerAttributes, fps, bitrateBps, videoSettings, audioSettings, hasAudio);
            }
            catch
            {
                CleanupSinkWriterKeepDxgi();
                _onBeforeReset?.Invoke();
                ConfigureSinkWriterFromFMpeg4MediaSink(writerAttributes, fps, bitrateBps, videoSettings, audioSettings, hasAudio);
            }
            return;
        }

        _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(_outputFilePath!, null!, writerAttributes);

        // 1. Flujo de salida H.264
        try
        {
            AddVideoOutputStream(_sinkWriter, fps, bitrateBps, includeHighProfile: true);
        }
        catch
        {
            // Reintentar sin forzar perfil High si el driver/encoder no lo acepta de entrada.
            _sinkWriter.Dispose();
            _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(_outputFilePath!, null!, writerAttributes);
            AddVideoOutputStream(_sinkWriter, fps, bitrateBps, includeHighProfile: false);
        }

        // 2. Flujo de entrada sin comprimir (ARGB32/RGB32 desde la textura WGC)
        SetVideoInputType(_sinkWriter, _videoStreamIndex, useHardware, fps);

        // 3. Parámetros de control de tasa y GOP vía ICodecAPI (best-effort)
        TryConfigureVideoCodecApi(_sinkWriter, _videoStreamIndex, videoSettings, fps, bitrateBps);

        // 4. Flujo de audio AAC opcional
        if (hasAudio)
        {
            int aacBitrateKbps = MapSupportedAacBitrateKbps(audioSettings.AudioBitrateKbps);
            AddAudioStream(_sinkWriter, aacBitrateKbps);
        }

        _sinkWriter.BeginWriting();
    }

    private void ConfigureSinkWriterFromByteStream(
        IMFAttributes writerAttributes,
        int fps,
        uint bitrateBps,
        VideoSettings videoSettings,
        AudioSettings audioSettings,
        bool hasAudio)
    {
        _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(null!, _outputByteStream!, writerAttributes);

        try
        {
            AddVideoOutputStream(_sinkWriter, fps, bitrateBps, includeHighProfile: true);
        }
        catch
        {
            _sinkWriter.Dispose();
            _sinkWriter = null;
            _onBeforeReset?.Invoke();
            _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(null!, _outputByteStream!, writerAttributes);
            AddVideoOutputStream(_sinkWriter, fps, bitrateBps, includeHighProfile: false);
        }

        SetVideoInputType(_sinkWriter, _videoStreamIndex, _dxgiManager is not null, fps);
        TryConfigureVideoCodecApi(_sinkWriter, _videoStreamIndex, videoSettings, fps, bitrateBps);

        if (hasAudio)
        {
            int aacBitrateKbps = MapSupportedAacBitrateKbps(audioSettings.AudioBitrateKbps);
            AddAudioStream(_sinkWriter, aacBitrateKbps);
        }

        _sinkWriter.BeginWriting();
    }

    private void ConfigureSinkWriterFromFMpeg4MediaSink(
        IMFAttributes writerAttributes,
        int fps,
        uint bitrateBps,
        VideoSettings videoSettings,
        AudioSettings audioSettings,
        bool hasAudio)
    {
        using IMFMediaType videoOutType = CreateVideoOutputMediaType(fps, bitrateBps, includeHighProfile: true);
        IMFMediaType? audioOutType = null;
        IMFMediaSink? mediaSink = null;

        try
        {
            if (hasAudio)
            {
                int aacBitrateKbps = MapSupportedAacBitrateKbps(audioSettings.AudioBitrateKbps);
                audioOutType = CreateAudioOutputMediaType(aacBitrateKbps);
            }

            MediaFactory.MFCreateFMPEG4MediaSink(_outputByteStream!, videoOutType, audioOutType!, out mediaSink).CheckError();
            _sinkWriter = MediaFactory.MFCreateSinkWriterFromMediaSink(mediaSink, writerAttributes);
            _videoStreamIndex = 0;
            _audioStreamIndex = hasAudio ? 1 : -1;

            SetVideoInputType(_sinkWriter, _videoStreamIndex, _dxgiManager is not null, fps);
            TryConfigureVideoCodecApi(_sinkWriter, _videoStreamIndex, videoSettings, fps, bitrateBps);

            if (hasAudio)
            {
                SetAudioInputPcmType(_sinkWriter, _audioStreamIndex);
            }

            _sinkWriter.BeginWriting();
        }
        finally
        {
            mediaSink?.Dispose();
            audioOutType?.Dispose();
        }
    }

    private IMFMediaType CreateVideoOutputMediaType(int fps, uint bitrateBps, bool includeHighProfile)
    {
        IMFMediaType outType = MediaFactory.MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        outType.Set(MediaTypeAttributeKeys.AvgBitrate, bitrateBps);
        outType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        outType.Set(MediaTypeAttributeKeys.FrameSize, MediaFactory.PackSize((uint)_outputWidth, (uint)_outputHeight));
        outType.Set(MediaTypeAttributeKeys.FrameRate, MediaFactory.PackRatio(fps, 1));
        outType.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFactory.PackRatio(1, 1));
        if (includeHighProfile)
        {
            outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 100u); // H.264 High Profile
        }

        return outType;
    }

    private static IMFMediaType CreateAudioOutputMediaType(int aacBitrateKbps)
    {
        uint bytesPerSec = (uint)(aacBitrateKbps * 1000 / 8);

        IMFMediaType outType = MediaFactory.MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
        outType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
        outType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, (uint)WasapiAudioCapture.BitsPerSample);
        outType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)WasapiAudioCapture.SampleRate);
        outType.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)WasapiAudioCapture.Channels);
        outType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, bytesPerSec);
        outType.Set(MediaTypeAttributeKeys.AacPayloadType, 0u);
        outType.Set(MediaTypeAttributeKeys.AacAudioProfileLevelIndication, 0x29u);
        return outType;
    }

    private void AddVideoOutputStream(IMFSinkWriter writer, int fps, uint bitrateBps, bool includeHighProfile)
    {
        using IMFMediaType outType = CreateVideoOutputMediaType(fps, bitrateBps, includeHighProfile);
        _videoStreamIndex = writer.AddStream(outType);
    }

    private void SetVideoInputType(IMFSinkWriter writer, int streamIndex, bool useHardware, int fps)
    {
        Guid[] candidateFormats = useHardware
            ? [VideoFormatGuids.Argb32, VideoFormatGuids.Rgb32]
            : [VideoFormatGuids.Rgb32, VideoFormatGuids.Argb32];

        Exception? lastError = null;
        foreach (Guid subtype in candidateFormats)
        {
            try
            {
                using IMFMediaType inType = MediaFactory.MFCreateMediaType();
                inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                inType.Set(MediaTypeAttributeKeys.Subtype, subtype);
                inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                inType.Set(MediaTypeAttributeKeys.FrameSize, MediaFactory.PackSize((uint)_captureWidth, (uint)_captureHeight));
                inType.Set(MediaTypeAttributeKeys.FrameRate, MediaFactory.PackRatio(fps, 1));
                inType.Set(MediaTypeAttributeKeys.PixelAspectRatio, MediaFactory.PackRatio(1, 1));
                inType.Set(MediaTypeAttributeKeys.DefaultStride, (uint)(_captureWidth * 4));
                inType.Set(MediaTypeAttributeKeys.AllSamplesIndependent, 1u);
                inType.Set(MediaTypeAttributeKeys.FixedSizeSamples, 1u);

                writer.SetInputMediaType(streamIndex, inType, null!);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("No se pudo configurar el formato de entrada de video.");
    }

    private void AddAudioStream(IMFSinkWriter writer, int aacBitrateKbps)
    {
        using IMFMediaType outType = CreateAudioOutputMediaType(aacBitrateKbps);
        _audioStreamIndex = writer.AddStream(outType);
        SetAudioInputPcmType(writer, _audioStreamIndex);
    }

    private static void SetAudioInputPcmType(IMFSinkWriter writer, int audioStreamIndex)
    {
        int blockAlign = WasapiAudioCapture.Channels * (WasapiAudioCapture.BitsPerSample / 8);
        int avgBytesPerSecPcm = WasapiAudioCapture.SampleRate * blockAlign;

        using IMFMediaType inType = MediaFactory.MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
        inType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Pcm);
        inType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, (uint)WasapiAudioCapture.BitsPerSample);
        inType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)WasapiAudioCapture.SampleRate);
        inType.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)WasapiAudioCapture.Channels);
        inType.Set(MediaTypeAttributeKeys.AudioBlockAlignment, (uint)blockAlign);
        inType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)avgBytesPerSecPcm);

        writer.SetInputMediaType(audioStreamIndex, inType, null!);
    }

    private static void TryConfigureVideoCodecApi(
        IMFSinkWriter writer,
        int streamIndex,
        VideoSettings settings,
        int fps,
        uint bitrateBps)
    {
        nint codecApiPtr = 0;
        try
        {
            codecApiPtr = writer.GetServiceForStream(streamIndex, Guid.Empty, CodecApiInterfaceGuid);
            if (codecApiPtr == 0)
            {
                return;
            }

            var codecApi = (ICodecApi)Marshal.GetObjectForIUnknown(codecApiPtr);
            try
            {
                uint rateControl = settings.RateControl switch
                {
                    RateControlMode.Cbr => RateControlCbr,
                    RateControlMode.Quality => RateControlQuality,
                    _ => RateControlPeakConstrainedVbr
                };

                TrySetCodecUInt32(codecApi, CodecApiAvEncCommonRateControlMode, rateControl);

                if (settings.RateControl == RateControlMode.Quality)
                {
                    uint quality = (uint)Math.Clamp(settings.QualityLevel, 1, 100);
                    TrySetCodecUInt32(codecApi, CodecApiAvEncCommonQuality, quality);
                }
                else
                {
                    TrySetCodecUInt32(codecApi, CodecApiAvEncCommonMeanBitRate, bitrateBps);
                }

                uint gopFrames = (uint)Math.Max(1, fps * Math.Clamp(settings.KeyframeIntervalSeconds, 1, 10));
                TrySetCodecUInt32(codecApi, CodecApiAvEncMpvGopSize, gopFrames);
            }
            finally
            {
                Marshal.ReleaseComObject(codecApi);
            }
        }
        catch
        {
            // No todos los encoders MFT implementan ICodecAPI en tiempo de SinkWriter; ignoramos de forma segura.
        }
        finally
        {
            if (codecApiPtr != 0)
            {
                Marshal.Release(codecApiPtr);
            }
        }
    }

    private static void TrySetCodecUInt32(ICodecApi codecApi, Guid apiGuid, uint value)
    {
        try
        {
            var variant = new PropVariantUInt32
            {
                vt = 19, // VT_UI4
                ulVal = value
            };
            Guid guid = apiGuid;
            _ = codecApi.SetValue(ref guid, ref variant);
        }
        catch
        {
            // Ignorar propiedades individuales no soportadas por el driver.
        }
    }

    private void EnsureCpuStagingTexture()
    {
        if (_cpuStagingTexture is not null)
        {
            return;
        }

        var stagingDesc = new Texture2DDescription
        {
            Width = (uint)_captureWidth,
            Height = (uint)_captureHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        _cpuStagingTexture = _d3dDevice.CreateTexture2D(stagingDesc);
    }

    public bool TryForceKeyFrame()
    {
        _writeLock.EnterReadLock();
        try
        {
            if (_disposed || _finalized || _sinkWriter is null || _videoStreamIndex < 0)
            {
                return false;
            }

            nint codecApiPtr = 0;
            try
            {
                codecApiPtr = _sinkWriter.GetServiceForStream(_videoStreamIndex, Guid.Empty, CodecApiInterfaceGuid);
                if (codecApiPtr == 0)
                {
                    return false;
                }

                var codecApi = (ICodecApi)Marshal.GetObjectForIUnknown(codecApiPtr);
                try
                {
                    var variant = new PropVariantUInt32
                    {
                        vt = 19, // VT_UI4
                        ulVal = 1u
                    };
                    Guid guid = CodecApiAvEncVideoForceKeyFrame;
                    return codecApi.SetValue(ref guid, ref variant) >= 0;
                }
                finally
                {
                    Marshal.ReleaseComObject(codecApi);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (codecApiPtr != 0)
                {
                    Marshal.Release(codecApiPtr);
                }
            }
        }
        finally
        {
            _writeLock.ExitReadLock();
        }
    }

    public void WriteVideoFrameFromGpu(ID3D11Texture2D sourceTexture, long timestampHns, long durationHns)
    {
        if (_disposed || _finalized || _sinkWriter is null || _videoStreamIndex < 0)
        {
            return;
        }

        if (IsHardwareAccelerated)
        {
            using IMFMediaBuffer buffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                typeof(ID3D11Texture2D).GUID,
                sourceTexture,
                0,
                bottomUpWhenLinear: false);

            using (IMF2DBuffer buffer2d = buffer.QueryInterface<IMF2DBuffer>())
            {
                buffer.CurrentLength = buffer2d.ContiguousLength;
            }

            using IMFSample sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            sample.SampleTime = timestampHns;
            sample.SampleDuration = durationHns;

            _writeLock.EnterReadLock();
            try
            {
                if (_disposed || _finalized || _sinkWriter is null) return;
                _sinkWriter.WriteSample(_videoStreamIndex, sample);
                Volatile.Write(ref _hasAnySample, true);
            }
            finally
            {
                _writeLock.ExitReadLock();
            }

            return;
        }

        int rowBytes = _captureWidth * 4;
        int totalBytes = rowBytes * _captureHeight;
        using IMFMediaBuffer cpuBuffer = MediaFactory.MFCreateMemoryBuffer(totalBytes);

        if (_disposed || _cpuStagingTexture is null) return;

        _d3dContext.CopyResource(_cpuStagingTexture, sourceTexture);
        MappedSubresource mapped = _d3dContext.Map(_cpuStagingTexture, 0, MapMode.Read);
        try
        {
            cpuBuffer.Lock(out nint dstPtr, out _, out _);
            try
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                byte* dstBase = (byte*)dstPtr;
                int srcPitch = (int)mapped.RowPitch;

                for (int y = 0; y < _captureHeight; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (long)y * srcPitch,
                        dstBase + (long)y * rowBytes,
                        rowBytes,
                        rowBytes);
                }
            }
            finally
            {
                cpuBuffer.Unlock();
            }
        }
        finally
        {
            _d3dContext.Unmap(_cpuStagingTexture, 0);
        }

        cpuBuffer.CurrentLength = totalBytes;

        using IMFSample cpuSample = MediaFactory.MFCreateSample();
        cpuSample.AddBuffer(cpuBuffer);
        cpuSample.SampleTime = timestampHns;
        cpuSample.SampleDuration = durationHns;

        _writeLock.EnterReadLock();
        try
        {
            if (_disposed || _finalized || _sinkWriter is null) return;
            _sinkWriter.WriteSample(_videoStreamIndex, cpuSample);
            Volatile.Write(ref _hasAnySample, true);
        }
        finally
        {
            _writeLock.ExitReadLock();
        }
    }

    public void WriteAudioPcm16(ReadOnlySpan<short> pcm16, long timestampHns, long durationHns)
    {
        if (_disposed || _finalized || _sinkWriter is null || _audioStreamIndex < 0 || pcm16.IsEmpty)
        {
            return;
        }

        int byteCount = pcm16.Length * sizeof(short);
        using IMFMediaBuffer buffer = MediaFactory.MFCreateMemoryBuffer(byteCount);
        buffer.Lock(out nint dstPtr, out _, out _);
        try
        {
            fixed (short* srcPtr = pcm16)
            {
                Buffer.MemoryCopy(srcPtr, (void*)dstPtr, byteCount, byteCount);
            }
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = byteCount;

        using IMFSample sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = timestampHns;
        sample.SampleDuration = durationHns;

        _writeLock.EnterReadLock();
        try
        {
            if (_disposed || _finalized || _sinkWriter is null) return;
            _sinkWriter.WriteSample(_audioStreamIndex, sample);
            Volatile.Write(ref _hasAnySample, true);
        }
        finally
        {
            _writeLock.ExitReadLock();
        }
    }

    public void FinalizeAndClose()
    {
        _writeLock.EnterWriteLock();
        try
        {
            if (_finalized || _disposed)
            {
                return;
            }

            _finalized = true;
            if (_sinkWriter is not null && Volatile.Read(ref _hasAnySample))
            {
                _sinkWriter.Finalize();
            }
        }
        finally
        {
            _writeLock.ExitWriteLock();
        }

        CleanupResources();
    }

    private void TryDeletePartialFile()
    {
        if (string.IsNullOrWhiteSpace(_outputFilePath))
        {
            return;
        }

        try
        {
            if (File.Exists(_outputFilePath))
            {
                File.Delete(_outputFilePath);
            }
        }
        catch
        {
            // Ignorar si otro proceso bloqueó el archivo temporal.
        }
    }

    private void CleanupSinkWriterKeepDxgi()
    {
        try { _sinkWriter?.Dispose(); } catch { }
        _sinkWriter = null;
    }

    private void CleanupWriterOnly()
    {
        CleanupSinkWriterKeepDxgi();

        try { _dxgiManager?.Dispose(); } catch { }
        _dxgiManager = null;
    }

    private void CleanupResources()
    {
        CleanupWriterOnly();
        try { _cpuStagingTexture?.Dispose(); } catch { }
        _cpuStagingTexture = null;
    }

    public void Dispose()
    {
        _writeLock.EnterWriteLock();
        try
        {
            if (_disposed) return;
            _disposed = true;

            CleanupResources();
        }
        finally
        {
            _writeLock.ExitWriteLock();
        }

        if (_mfStarted)
        {
            _mfStarted = false;
            try { MediaFactory.MFShutdown(); } catch { }
        }

        _writeLock.Dispose();
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantUInt32
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint ulVal;
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecApi
    {
        [PreserveSig] int IsSupported([In] ref Guid api);
        [PreserveSig] int IsModifiable([In] ref Guid api);
        [PreserveSig] int GetParameterRange([In] ref Guid api, [Out] out PropVariantUInt32 valueMin, [Out] out PropVariantUInt32 valueMax, [Out] out PropVariantUInt32 steppingDelta);
        [PreserveSig] int GetParameterValues([In] ref Guid api, out nint values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue([In] ref Guid api, [Out] out PropVariantUInt32 value);
        [PreserveSig] int GetValue([In] ref Guid api, [Out] out PropVariantUInt32 value);
        [PreserveSig] int SetValue([In] ref Guid api, [In] ref PropVariantUInt32 value);
    }
}
