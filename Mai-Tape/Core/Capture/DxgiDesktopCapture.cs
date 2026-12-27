using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using DxgiResultCode = Vortice.DXGI.ResultCode;

namespace MaiTape.Core.Capture;

internal sealed unsafe class DxgiDesktopCapture : IVideoCaptureSource
{
    private const uint PointerShapeMonochrome = 1;
    private const uint PointerShapeColor = 2;
    private const uint PointerShapeMaskedColor = 4;

    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly IDXGIOutput1 _dxgiOutput1;
    private readonly ID3D11Texture2D _desktopTexture;
    private readonly bool _captureCursor;
    private readonly int _rawWidth;
    private readonly int _rawHeight;

    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _cursorStagingTexture;
    private int _cursorStagingWidth;
    private int _cursorStagingHeight;

    private byte[] _pointerShapeBuffer = Array.Empty<byte>();
    private int _pointerShapeLength;
    private OutduplPointerShapeInfo _pointerShapeInfo;
    private bool _hasPointerShape;
    private bool _cursorVisible;
    private int _cursorX;
    private int _cursorY;

    private readonly long _startTicks = Stopwatch.GetTimestamp();
    private long _duplicationLostSinceTicks;
    private bool _hasAnyFrame;
    private long _lastRecreateAttemptTicks;
    private int _stoppedFlag;
    private int _closedNotified;
    private bool _disposed;

    public int CaptureWidth { get; }
    public int CaptureHeight { get; }

    public event EventHandler<CaptureClosedEventArgs>? Closed;

    private DxgiDesktopCapture(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        IDXGIOutput1 dxgiOutput1,
        IDXGIOutputDuplication duplication,
        int rawWidth,
        int rawHeight,
        bool captureCursor)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _dxgiOutput1 = dxgiOutput1;
        _duplication = duplication;
        _rawWidth = rawWidth;
        _rawHeight = rawHeight;
        _captureCursor = captureCursor;

        CaptureWidth = Math.Max(64, rawWidth & ~1);
        CaptureHeight = Math.Max(64, rawHeight & ~1);

        var desc = new Texture2DDescription
        {
            Width = (uint)CaptureWidth,
            Height = (uint)CaptureHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        _desktopTexture = _d3dDevice.CreateTexture2D(desc);
        using ID3D11RenderTargetView rtv = _d3dDevice.CreateRenderTargetView(_desktopTexture);
        _d3dContext.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));

        if (_captureCursor)
        {
            EnsureCursorStagingTexture(128, 128);
        }
    }

    public static bool TryCreate(
        nint monitorHandle,
        bool captureCursor,
        [NotNullWhen(true)] out ID3D11Device? device,
        [NotNullWhen(true)] out ID3D11DeviceContext? context,
        [NotNullWhen(true)] out DxgiDesktopCapture? capture)
    {
        device = null;
        context = null;
        capture = null;

        if (monitorHandle == 0)
        {
            return false;
        }

        IDXGIFactory1? factory = null;
        IDXGIAdapter1? matchedAdapter = null;
        IDXGIOutput? matchedOutput = null;
        IDXGIOutput1? output1 = null;
        IDXGIOutputDuplication? duplication = null;

        try
        {
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

            for (uint adapterIndex = 0; factory.EnumAdapters1(adapterIndex, out IDXGIAdapter1 adapter).Success; adapterIndex++)
            {
                bool foundOnAdapter = false;
                try
                {
                    for (uint outputIndex = 0; adapter.EnumOutputs(outputIndex, out IDXGIOutput output).Success; outputIndex++)
                    {
                        bool keepOutput = false;
                        try
                        {
                            OutputDescription desc = output.Description;
                            if (desc.AttachedToDesktop && desc.Monitor == monitorHandle)
                            {
                                matchedAdapter = adapter;
                                matchedOutput = output;
                                foundOnAdapter = true;
                                keepOutput = true;
                                break;
                            }
                        }
                        finally
                        {
                            if (!keepOutput)
                            {
                                output.Dispose();
                            }
                        }
                    }

                    if (foundOnAdapter)
                    {
                        break;
                    }
                }
                finally
                {
                    if (!foundOnAdapter)
                    {
                        adapter.Dispose();
                    }
                }
            }

            if (matchedAdapter is null || matchedOutput is null)
            {
                return false;
            }

            (device, context) = CreateMultithreadedDeviceForAdapter(matchedAdapter);

            output1 = matchedOutput.QueryInterface<IDXGIOutput1>();
            duplication = output1.DuplicateOutput(device);

            OutduplDescription dupDesc = duplication.Description;
            Format modeFormat = dupDesc.ModeDescription.Format;
            if (modeFormat != Format.B8G8R8A8_UNorm && modeFormat != Format.B8G8R8A8_UNorm_SRgb)
            {
                // Para modos HDR (10/16 bits), usamos el respaldo de WGC que realiza tonemapping a SDR.
                duplication.Dispose();
                output1.Dispose();
                context.Dispose();
                device.Dispose();
                device = null;
                context = null;
                return false;
            }

            int width = (int)dupDesc.ModeDescription.Width;
            int height = (int)dupDesc.ModeDescription.Height;
            if (width <= 0 || height <= 0)
            {
                RawRect bounds = matchedOutput.Description.DesktopCoordinates;
                width = Math.Abs(bounds.Right - bounds.Left);
                height = Math.Abs(bounds.Bottom - bounds.Top);
            }

            if (width <= 0 || height <= 0)
            {
                duplication.Dispose();
                output1.Dispose();
                context.Dispose();
                device.Dispose();
                device = null;
                context = null;
                return false;
            }

            capture = new DxgiDesktopCapture(device, context, output1, duplication, width, height, captureCursor);
            output1 = null;
            duplication = null;
            return true;
        }
        catch
        {
            try { duplication?.Dispose(); } catch { }
            try { output1?.Dispose(); } catch { }
            try { context?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            device = null;
            context = null;
            capture = null;
            return false;
        }
        finally
        {
            try { matchedOutput?.Dispose(); } catch { }
            try { matchedAdapter?.Dispose(); } catch { }
            try { factory?.Dispose(); } catch { }
        }
    }

    public bool WaitForFirstFrame(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested &&
               !_disposed &&
               Volatile.Read(ref _stoppedFlag) == 0 &&
               sw.Elapsed < timeout)
        {
            if (TryAcquireOnce(timeoutMs: 50) && _hasAnyFrame)
            {
                return true;
            }
        }

        return _hasAnyFrame;
    }

    public bool PumpAndCopyLatestFrameTo(ID3D11Texture2D destination)
    {
        if (_disposed || Volatile.Read(ref _stoppedFlag) != 0)
        {
            return false;
        }

        // Drenar hasta 4 cuadros pendientes para tomar siempre el más reciente del escritorio.
        for (int i = 0; i < 4; i++)
        {
            if (!TryAcquireOnce(timeoutMs: 0))
            {
                break;
            }
        }

        if (!_hasAnyFrame && (Stopwatch.GetTimestamp() - _startTicks) >= Stopwatch.Frequency * 5)
        {
            NotifyClosed("El monitor no entregó fotogramas de video.", isResolutionOrDisplayChange: true);
            return false;
        }

        _d3dContext.CopyResource(destination, _desktopTexture);

        if (_captureCursor && _cursorVisible && _hasPointerShape)
        {
            CompositeCursorOnto(destination);
        }

        return true;
    }

    public void StopCapture()
    {
        if (Interlocked.Exchange(ref _stoppedFlag, 1) != 0)
        {
            return;
        }

        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopCapture();

        try { _cursorStagingTexture?.Dispose(); } catch { }
        try { _desktopTexture.Dispose(); } catch { }
        try { _dxgiOutput1.Dispose(); } catch { }
        _pointerShapeBuffer = Array.Empty<byte>();
    }

    private bool TryAcquireOnce(uint timeoutMs)
    {
        if (_duplication is null)
        {
            TryRecreateDuplication();
            return false;
        }

        IDXGIResource? desktopResource = null;
        bool frameAcquired = false;

        try
        {
            SharpGen.Runtime.Result result = _duplication.AcquireNextFrame(
                timeoutMs,
                out OutduplFrameInfo frameInfo,
                out desktopResource);

            if (result == DxgiResultCode.WaitTimeout)
            {
                return false;
            }

            if (result == DxgiResultCode.DeviceRemoved || result == DxgiResultCode.DeviceReset)
            {
                NotifyClosed("El controlador gráfico se reinició o dejó de responder.", isResolutionOrDisplayChange: true);
                return false;
            }

            if (result == DxgiResultCode.AccessLost || result == DxgiResultCode.InvalidCall)
            {
                HandleDuplicationLost();
                return false;
            }

            if (result.Failure)
            {
                return false;
            }

            frameAcquired = true;

            if (_captureCursor && frameInfo.LastMouseUpdateTime != 0)
            {
                _cursorVisible = frameInfo.PointerPosition.Visible;
                _cursorX = frameInfo.PointerPosition.Position.X;
                _cursorY = frameInfo.PointerPosition.Position.Y;

                if (frameInfo.PointerShapeBufferSize > 0)
                {
                    ReadPointerShape((int)frameInfo.PointerShapeBufferSize);
                }
            }

            if ((!_hasAnyFrame || frameInfo.LastPresentTime != 0) && desktopResource is not null)
            {
                using ID3D11Texture2D frameTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                Texture2DDescription srcDesc = frameTex.Description;
                int copyW = Math.Min(CaptureWidth, (int)srcDesc.Width);
                int copyH = Math.Min(CaptureHeight, (int)srcDesc.Height);

                if (copyW > 0 && copyH > 0)
                {
                    var box = new Box(0, 0, 0, copyW, copyH, 1);
                    _d3dContext.CopySubresourceRegion(_desktopTexture, 0, 0, 0, 0, frameTex, 0, box);
                    _hasAnyFrame = true;
                }
            }

            return true;
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            if (ex.ResultCode == DxgiResultCode.DeviceRemoved || ex.ResultCode == DxgiResultCode.DeviceReset)
            {
                NotifyClosed("El controlador gráfico se reinició o dejó de responder.", isResolutionOrDisplayChange: true);
            }
            else if (ex.ResultCode == DxgiResultCode.AccessLost || ex.ResultCode == DxgiResultCode.InvalidCall)
            {
                HandleDuplicationLost();
            }

            return false;
        }
        finally
        {
            if (frameAcquired)
            {
                try { _duplication?.ReleaseFrame(); } catch { }
            }

            desktopResource?.Dispose();
        }
    }

    private void ReadPointerShape(int requiredSize)
    {
        if (_duplication is null || requiredSize <= 0)
        {
            return;
        }

        if (_pointerShapeBuffer.Length < requiredSize)
        {
            _pointerShapeBuffer = new byte[Math.Max(requiredSize, 4096)];
        }

        fixed (byte* ptr = _pointerShapeBuffer)
        {
            SharpGen.Runtime.Result hr = _duplication.GetFramePointerShape(
                (uint)_pointerShapeBuffer.Length,
                (nint)ptr,
                out uint bytesWritten,
                out OutduplPointerShapeInfo shapeInfo);

            if (hr.Success && bytesWritten > 0)
            {
                _pointerShapeLength = (int)bytesWritten;
                _pointerShapeInfo = shapeInfo;
                _hasPointerShape = true;
            }
        }
    }

    private void HandleDuplicationLost()
    {
        if (_duplicationLostSinceTicks == 0)
        {
            _duplicationLostSinceTicks = Stopwatch.GetTimestamp();
        }

        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
        TryRecreateDuplication();
    }

    private void TryRecreateDuplication()
    {
        if (_disposed || Volatile.Read(ref _stoppedFlag) != 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_lastRecreateAttemptTicks != 0 &&
            (now - _lastRecreateAttemptTicks) < (Stopwatch.Frequency / 2))
        {
            return;
        }

        _lastRecreateAttemptTicks = now;

        try
        {
            OutputDescription desc = _dxgiOutput1.Description;
            if (!desc.AttachedToDesktop)
            {
                NotifyClosed("El monitor se desconectó o dejó de estar activo.", isResolutionOrDisplayChange: true);
                return;
            }

            IDXGIOutputDuplication recreated = _dxgiOutput1.DuplicateOutput(_d3dDevice);
            OutduplDescription dupDesc = recreated.Description;
            if (dupDesc.ModeDescription.Format != Format.B8G8R8A8_UNorm &&
                dupDesc.ModeDescription.Format != Format.B8G8R8A8_UNorm_SRgb)
            {
                recreated.Dispose();
                NotifyClosed("Cambió el formato de color del monitor.", isResolutionOrDisplayChange: true);
                return;
            }

            int newW = (int)dupDesc.ModeDescription.Width;
            int newH = (int)dupDesc.ModeDescription.Height;
            if (newW > 0 && newH > 0 && (newW != _rawWidth || newH != _rawHeight))
            {
                recreated.Dispose();
                NotifyClosed($"La resolución del monitor cambió de {_rawWidth}×{_rawHeight} a {newW}×{newH}.", isResolutionOrDisplayChange: true);
                return;
            }

            _duplication = recreated;
            _duplicationLostSinceTicks = 0;
        }
        catch (Exception ex)
        {
            const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
            const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);

            if (ex.HResult == DxgiErrorDeviceRemoved || ex.HResult == DxgiErrorDeviceReset)
            {
                NotifyClosed("El controlador gráfico se reinició o dejó de responder.", isResolutionOrDisplayChange: true);
            }
            else if (_duplicationLostSinceTicks != 0 &&
                     (now - _duplicationLostSinceTicks) >= Stopwatch.Frequency * 4)
            {
                NotifyClosed("No se pudo recuperar la captura del monitor.", isResolutionOrDisplayChange: true);
            }
            // E_ACCESSDENIED (ej. pantalla bloqueada con Win+L o UAC) es transitorio: seguimos reintentando hasta 4 s.
        }
    }

    private void NotifyClosed(string reason, bool isResolutionOrDisplayChange)
    {
        if (Volatile.Read(ref _stoppedFlag) == 0 && !_disposed &&
            Interlocked.Exchange(ref _closedNotified, 1) == 0)
        {
            Closed?.Invoke(this, new CaptureClosedEventArgs(reason, isResolutionOrDisplayChange));
        }
    }

    private void CompositeCursorOnto(ID3D11Texture2D destination)
    {
        int shapeWidth = (int)_pointerShapeInfo.Width;
        int shapeHeight = _pointerShapeInfo.Type == PointerShapeMonochrome
            ? (int)_pointerShapeInfo.Height / 2
            : (int)_pointerShapeInfo.Height;
        int shapePitch = (int)_pointerShapeInfo.Pitch;

        if (shapeWidth <= 0 || shapeHeight <= 0 || shapePitch <= 0 || _pointerShapeLength <= 0)
        {
            return;
        }

        int dstLeft = Math.Max(0, _cursorX);
        int dstTop = Math.Max(0, _cursorY);
        int dstRight = Math.Min(CaptureWidth, _cursorX + shapeWidth);
        int dstBottom = Math.Min(CaptureHeight, _cursorY + shapeHeight);

        int drawWidth = dstRight - dstLeft;
        int drawHeight = dstBottom - dstTop;
        if (drawWidth <= 0 || drawHeight <= 0)
        {
            return;
        }

        EnsureCursorStagingTexture(drawWidth, drawHeight);
        if (_cursorStagingTexture is null)
        {
            return;
        }

        var copyFromDstBox = new Box(dstLeft, dstTop, 0, dstRight, dstBottom, 1);
        _d3dContext.CopySubresourceRegion(_cursorStagingTexture, 0, 0, 0, 0, destination, 0, copyFromDstBox);

        MappedSubresource mapped = _d3dContext.Map(_cursorStagingTexture, 0, MapMode.ReadWrite);
        try
        {
            byte* dstBase = (byte*)mapped.DataPointer;
            int dstPitch = (int)mapped.RowPitch;
            int srcOffsetX = dstLeft - _cursorX;
            int srcOffsetY = dstTop - _cursorY;

            uint shapeType = (uint)_pointerShapeInfo.Type;
            if (shapeType == PointerShapeMonochrome)
            {
                BlendMonochromeCursor(dstBase, dstPitch, srcOffsetX, srcOffsetY, drawWidth, drawHeight, shapeHeight, shapePitch);
            }
            else if (shapeType == PointerShapeColor)
            {
                BlendColorCursor(dstBase, dstPitch, srcOffsetX, srcOffsetY, drawWidth, drawHeight, shapePitch);
            }
            else if (shapeType == PointerShapeMaskedColor)
            {
                BlendMaskedColorCursor(dstBase, dstPitch, srcOffsetX, srcOffsetY, drawWidth, drawHeight, shapePitch);
            }
        }
        finally
        {
            _d3dContext.Unmap(_cursorStagingTexture, 0);
        }

        var copyBackBox = new Box(0, 0, 0, drawWidth, drawHeight, 1);
        _d3dContext.CopySubresourceRegion(destination, 0, (uint)dstLeft, (uint)dstTop, 0, _cursorStagingTexture, 0, copyBackBox);
    }

    private void BlendMonochromeCursor(
        byte* dstBase,
        int dstPitch,
        int srcOffsetX,
        int srcOffsetY,
        int drawWidth,
        int drawHeight,
        int cursorHeight,
        int shapePitch)
    {
        for (int row = 0; row < drawHeight; row++)
        {
            int sy = srcOffsetY + row;
            int andRowOffset = sy * shapePitch;
            int xorRowOffset = (sy + cursorHeight) * shapePitch;
            if (xorRowOffset + ((srcOffsetX + drawWidth - 1) >> 3) >= _pointerShapeLength)
            {
                break;
            }

            uint* dstRow = (uint*)(dstBase + (long)row * dstPitch);
            for (int col = 0; col < drawWidth; col++)
            {
                int sx = srcOffsetX + col;
                int byteIdx = sx >> 3;
                int bitShift = 7 - (sx & 7);

                int andBit = (_pointerShapeBuffer[andRowOffset + byteIdx] >> bitShift) & 1;
                int xorBit = (_pointerShapeBuffer[xorRowOffset + byteIdx] >> bitShift) & 1;

                if (andBit == 0 && xorBit == 0)
                {
                    dstRow[col] = 0xFF000000u;
                }
                else if (andBit == 0 && xorBit == 1)
                {
                    dstRow[col] = 0xFFFFFFFFu;
                }
                else if (andBit == 1 && xorBit == 1)
                {
                    dstRow[col] = (dstRow[col] ^ 0x00FFFFFFu) | 0xFF000000u;
                }
            }
        }
    }

    private void BlendColorCursor(
        byte* dstBase,
        int dstPitch,
        int srcOffsetX,
        int srcOffsetY,
        int drawWidth,
        int drawHeight,
        int shapePitch)
    {
        for (int row = 0; row < drawHeight; row++)
        {
            int sy = srcOffsetY + row;
            int srcRowOffset = sy * shapePitch;
            if (srcRowOffset + (srcOffsetX + drawWidth) * 4 > _pointerShapeLength)
            {
                break;
            }

            byte* dstRow = dstBase + (long)row * dstPitch;
            for (int col = 0; col < drawWidth; col++)
            {
                int si = srcRowOffset + (srcOffsetX + col) * 4;
                byte sb = _pointerShapeBuffer[si];
                byte sg = _pointerShapeBuffer[si + 1];
                byte sr = _pointerShapeBuffer[si + 2];
                byte sa = _pointerShapeBuffer[si + 3];

                if (sa == 0)
                {
                    continue;
                }

                int di = col * 4;
                if (sa == 255)
                {
                    dstRow[di] = sb;
                    dstRow[di + 1] = sg;
                    dstRow[di + 2] = sr;
                    dstRow[di + 3] = 255;
                }
                else
                {
                    int invA = 255 - sa;
                    dstRow[di] = (byte)Math.Min(255, (sb * sa + dstRow[di] * invA + 127) / 255);
                    dstRow[di + 1] = (byte)Math.Min(255, (sg * sa + dstRow[di + 1] * invA + 127) / 255);
                    dstRow[di + 2] = (byte)Math.Min(255, (sr * sa + dstRow[di + 2] * invA + 127) / 255);
                    dstRow[di + 3] = 255;
                }
            }
        }
    }

    private void BlendMaskedColorCursor(
        byte* dstBase,
        int dstPitch,
        int srcOffsetX,
        int srcOffsetY,
        int drawWidth,
        int drawHeight,
        int shapePitch)
    {
        for (int row = 0; row < drawHeight; row++)
        {
            int sy = srcOffsetY + row;
            int srcRowOffset = sy * shapePitch;
            if (srcRowOffset + (srcOffsetX + drawWidth) * 4 > _pointerShapeLength)
            {
                break;
            }

            byte* dstRow = dstBase + (long)row * dstPitch;
            for (int col = 0; col < drawWidth; col++)
            {
                int si = srcRowOffset + (srcOffsetX + col) * 4;
                byte sb = _pointerShapeBuffer[si];
                byte sg = _pointerShapeBuffer[si + 1];
                byte sr = _pointerShapeBuffer[si + 2];
                byte mask = _pointerShapeBuffer[si + 3];
                int di = col * 4;

                if (mask == 0)
                {
                    dstRow[di] = sb;
                    dstRow[di + 1] = sg;
                    dstRow[di + 2] = sr;
                    dstRow[di + 3] = 255;
                }
                else
                {
                    dstRow[di] ^= sb;
                    dstRow[di + 1] ^= sg;
                    dstRow[di + 2] ^= sr;
                    dstRow[di + 3] = 255;
                }
            }
        }
    }

    private void EnsureCursorStagingTexture(int width, int height)
    {
        if (_cursorStagingTexture is not null &&
            width <= _cursorStagingWidth &&
            height <= _cursorStagingHeight)
        {
            return;
        }

        try { _cursorStagingTexture?.Dispose(); } catch { }

        _cursorStagingWidth = Math.Max(width, 128);
        _cursorStagingHeight = Math.Max(height, 128);

        var stagingDesc = new Texture2DDescription
        {
            Width = (uint)_cursorStagingWidth,
            Height = (uint)_cursorStagingHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read | CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None
        };

        _cursorStagingTexture = _d3dDevice.CreateTexture2D(stagingDesc);
    }

    private static (ID3D11Device Device, ID3D11DeviceContext Context) CreateMultithreadedDeviceForAdapter(IDXGIAdapter1 adapter)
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
                adapter,
                DriverType.Unknown,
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
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                levels,
                out device,
                out context).CheckError();
        }

        using ID3D11Multithread? multithread = device!.QueryInterfaceOrNull<ID3D11Multithread>();
        multithread?.SetMultithreadProtected(true);

        return (device, context!);
    }
}
