using System.Diagnostics;
using System.Runtime.InteropServices;
using MaiTape.Core.System;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace MaiTape.Core.Capture;

internal sealed class WgcVideoCapture : IVideoCaptureSource
{
    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _framePool;
    private readonly GraphicsCaptureSession _session;
    private readonly ID3D11Texture2D _canvasTexture;
    private readonly ID3D11RenderTargetView _canvasRtv;
    private readonly ManualResetEventSlim _firstFrameReady = new(false);

    private readonly bool _notifyClosedOnResize;
    private readonly nint _targetWindowHandle;
    private readonly long _startTicks = Stopwatch.GetTimestamp();

    private SizeInt32 _lastPoolSize;
    private bool _hasAnyFrame;
    private bool _wasMinimized;
    private int _stoppedFlag;
    private int _closedNotified;
    private bool _disposed;

    public int CaptureWidth { get; }
    public int CaptureHeight { get; }

    public event EventHandler<CaptureClosedEventArgs>? Closed;

    public WgcVideoCapture(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        GraphicsCaptureItem item,
        bool captureCursor,
        bool notifyClosedOnResize = false,
        nint targetWindowHandle = 0)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _item = item;
        _notifyClosedOnResize = notifyClosedOnResize;
        _targetWindowHandle = targetWindowHandle;

        SizeInt32 itemSize = item.Size;
        if (itemSize.Width <= 0 || itemSize.Height <= 0)
        {
            throw new InvalidOperationException("El origen de captura no tiene un tamaño válido.");
        }

        SizeInt32 visibleSize = ResolveVisibleContentSize(itemSize, targetWindowHandle);
        CaptureWidth = Math.Max(64, visibleSize.Width & ~1);
        CaptureHeight = Math.Max(64, visibleSize.Height & ~1);
        _lastPoolSize = itemSize;

        _winrtDevice = WgcInterop.CreateWinRtDirect3DDevice(_d3dDevice);

        var canvasDesc = new Texture2DDescription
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

        _canvasTexture = _d3dDevice.CreateTexture2D(canvasDesc);
        _canvasRtv = _d3dDevice.CreateRenderTargetView(_canvasTexture);
        _d3dContext.ClearRenderTargetView(_canvasRtv, new Color4(0f, 0f, 0f, 1f));

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            numberOfBuffers: 2,
            itemSize);

        _framePool.FrameArrived += OnFrameArrived;
        _item.Closed += OnItemClosed;

        _session = _framePool.CreateCaptureSession(_item);

        if (WgcInterop.IsCursorCaptureEnabledSupported)
        {
            try
            {
                _session.IsCursorCaptureEnabled = captureCursor;
            }
            catch
            {
                // Ignoramos si el sistema o la ventana restringe cambiar la captura del cursor.
            }
        }

        WgcInterop.TryDisableBorder(_session);

        _session.StartCapture();
    }

    public bool WaitForFirstFrame(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return _firstFrameReady.Wait(timeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Debe llamarse únicamente desde el hilo dedicado de video para evitar contención en ID3D11DeviceContext.
    /// </summary>
    public bool PumpAndCopyLatestFrameTo(ID3D11Texture2D destination)
    {
        if (_disposed || Volatile.Read(ref _stoppedFlag) != 0)
        {
            return false;
        }

        if (_targetWindowHandle != 0)
        {
            if (!NativeMethods.IsWindow(_targetWindowHandle))
            {
                NotifyClosed("La ventana grabada se cerró.", isResolutionOrDisplayChange: false);
                return false;
            }

            if (NativeMethods.IsIconic(_targetWindowHandle))
            {
                _wasMinimized = true;
                try
                {
                    while (_framePool.TryGetNextFrame() is { } pending)
                    {
                        pending.Dispose();
                    }
                }
                catch
                {
                    // Ignorar errores al drenar frames mientras la ventana está minimizada.
                }

                _d3dContext.CopyResource(destination, _canvasTexture);
                return true;
            }

            if (_wasMinimized)
            {
                _wasMinimized = false;
            }
        }

        Direct3D11CaptureFrame? latest = null;
        try
        {
            while (true)
            {
                Direct3D11CaptureFrame? next = _framePool.TryGetNextFrame();
                if (next is null)
                {
                    break;
                }

                latest?.Dispose();
                latest = next;
            }

            if (latest is not null)
            {
                SizeInt32 contentSize = latest.ContentSize;
                if (_targetWindowHandle != 0 && (contentSize.Width < 32 || contentSize.Height < 32))
                {
                    // Ignorar fotogramas transitorios diminutos durante transiciones de minimizado/restaurado.
                }
                else
                {
                    _hasAnyFrame = true;
                    if (_notifyClosedOnResize &&
                        contentSize.Width > 0 && contentSize.Height > 0 &&
                        (Math.Abs(contentSize.Width - CaptureWidth) > 2 || Math.Abs(contentSize.Height - CaptureHeight) > 2))
                    {
                        NotifyClosed($"La resolución del monitor cambió a {contentSize.Width}×{contentSize.Height}.", isResolutionOrDisplayChange: true);
                        return false;
                    }

                    if (contentSize.Width > 0 && contentSize.Height > 0 &&
                        (contentSize.Width != _lastPoolSize.Width || contentSize.Height != _lastPoolSize.Height))
                    {
                        _lastPoolSize = contentSize;
                        try
                        {
                            _framePool.Recreate(
                                _winrtDevice,
                                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                                2,
                                contentSize);
                        }
                        catch
                        {
                            // Si el pool está cerrándose, continuamos con el frame actual.
                        }
                    }

                    using ID3D11Texture2D srcTexture = WgcInterop.GetD3D11Texture2D(latest.Surface);
                    Texture2DDescription srcDesc = srcTexture.Description;

                    SizeInt32 visibleContent = ResolveVisibleContentSize(contentSize, _targetWindowHandle);
                    int contentW = visibleContent.Width > 0 ? Math.Min(visibleContent.Width, (int)srcDesc.Width) : (int)srcDesc.Width;
                    int contentH = visibleContent.Height > 0 ? Math.Min(visibleContent.Height, (int)srcDesc.Height) : (int)srcDesc.Height;
                    int copyW = Math.Min(contentW, CaptureWidth);
                    int copyH = Math.Min(contentH, CaptureHeight);

                    if (copyW > 0 && copyH > 0)
                    {
                        uint dstX = 0;
                        uint dstY = 0;
                        if (copyW < CaptureWidth || copyH < CaptureHeight)
                        {
                            _d3dContext.ClearRenderTargetView(_canvasRtv, new Color4(0f, 0f, 0f, 1f));
                            dstX = (uint)((CaptureWidth - copyW) / 2);
                            dstY = (uint)((CaptureHeight - copyH) / 2);
                        }

                        var sourceRegion = new Box(0, 0, 0, copyW, copyH, 1);
                        _d3dContext.CopySubresourceRegion(_canvasTexture, 0, dstX, dstY, 0, srcTexture, 0, sourceRegion);
                    }
                }
            }
        }
        catch
        {
            // Un frame transitorio inválido no debe interrumpir la grabación; se reutiliza el último canvas válido.
        }
        finally
        {
            latest?.Dispose();
        }

        if (_notifyClosedOnResize && !_hasAnyFrame &&
            (Stopwatch.GetTimestamp() - _startTicks) >= Stopwatch.Frequency * 5)
        {
            NotifyClosed("El monitor no entregó fotogramas de video.", isResolutionOrDisplayChange: true);
            return false;
        }

        _d3dContext.CopyResource(destination, _canvasTexture);
        return true;
    }

    private static SizeInt32 ResolveVisibleContentSize(SizeInt32 rawSize, nint hwnd)
    {
        if (hwnd == 0 || rawSize.Width <= 0 || rawSize.Height <= 0 || NativeMethods.IsIconic(hwnd))
        {
            return rawSize;
        }

        if (NativeMethods.DwmGetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT extended,
                Marshal.SizeOf<NativeMethods.RECT>()) != 0)
        {
            return rawSize;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT winRect))
        {
            return rawSize;
        }

        int padX = winRect.Width - extended.Width;
        int padY = winRect.Height - extended.Height;

        int w = rawSize.Width;
        int h = rawSize.Height;

        if (padX > 0 && padX <= 32 && extended.Width >= 64 && extended.Width < rawSize.Width && (rawSize.Width - extended.Width) <= 32)
        {
            w = extended.Width;
        }

        if (padY > 0 && padY <= 32 && extended.Height >= 64 && extended.Height < rawSize.Height && (rawSize.Height - extended.Height) <= 32)
        {
            h = extended.Height;
        }

        return new SizeInt32(w, h);
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed || Volatile.Read(ref _stoppedFlag) != 0)
        {
            return;
        }

        if (!_firstFrameReady.IsSet)
        {
            try { _firstFrameReady.Set(); } catch { }
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        if (Volatile.Read(ref _stoppedFlag) == 0 && !_disposed)
        {
            if (_targetWindowHandle != 0)
            {
                NotifyClosed("La ventana grabada se cerró.", isResolutionOrDisplayChange: false);
            }
            else
            {
                NotifyClosed("El monitor dejó de estar disponible.", isResolutionOrDisplayChange: true);
            }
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

    public void StopCapture()
    {
        if (Interlocked.Exchange(ref _stoppedFlag, 1) != 0)
        {
            return;
        }

        _framePool.FrameArrived -= OnFrameArrived;
        _item.Closed -= OnItemClosed;

        try { _session.Dispose(); } catch { }
        try { _framePool.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopCapture();

        try { _canvasRtv.Dispose(); } catch { }
        try { _canvasTexture.Dispose(); } catch { }
        try { _winrtDevice.Dispose(); } catch { }
        _firstFrameReady.Dispose();
    }
}
