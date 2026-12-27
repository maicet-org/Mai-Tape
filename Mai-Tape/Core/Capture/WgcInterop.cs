using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MaiTape.Core.Capture;

internal static class WgcInterop
{
    private static readonly Guid GraphicsCaptureItemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid GraphicsCaptureItemInteropGuid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid Direct3DDxgiInterfaceAccessGuid = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid D3D11Texture2DGuid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    public static bool IsSupported()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    public static bool IsCursorCaptureEnabledSupported { get; } =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled");

    public static bool IsBorderRequiredSupported { get; } =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired");

    public static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        if (hwnd == 0)
        {
            throw new ArgumentException("El identificador de ventana no es válido.", nameof(hwnd));
        }

        IObjectReference factoryRef = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", GraphicsCaptureItemInteropGuid);
        try
        {
            var interop = factoryRef.AsInterface<IGraphicsCaptureItemInterop>();
            Guid iid = GraphicsCaptureItemGuid;
            int hr = interop.CreateForWindow(hwnd, ref iid, out nint itemPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                return GraphicsCaptureItem.FromAbi(itemPtr);
            }
            finally
            {
                if (itemPtr != 0)
                {
                    Marshal.Release(itemPtr);
                }
            }
        }
        finally
        {
            factoryRef.Dispose();
        }
    }

    public static GraphicsCaptureItem CreateItemForMonitor(nint hmonitor)
    {
        if (hmonitor == 0)
        {
            throw new ArgumentException("El identificador de monitor no es válido.", nameof(hmonitor));
        }

        IObjectReference factoryRef = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", GraphicsCaptureItemInteropGuid);
        try
        {
            var interop = factoryRef.AsInterface<IGraphicsCaptureItemInterop>();
            Guid iid = GraphicsCaptureItemGuid;
            int hr = interop.CreateForMonitor(hmonitor, ref iid, out nint itemPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                return GraphicsCaptureItem.FromAbi(itemPtr);
            }
            finally
            {
                if (itemPtr != 0)
                {
                    Marshal.Release(itemPtr);
                }
            }
        }
        finally
        {
            factoryRef.Dispose();
        }
    }

    public static IDirect3DDevice CreateWinRtDirect3DDevice(ID3D11Device d3dDevice)
    {
        using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint graphicsDevicePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
        }
        finally
        {
            if (graphicsDevicePtr != 0)
            {
                Marshal.Release(graphicsDevicePtr);
            }
        }
    }

    public static ID3D11Texture2D GetD3D11Texture2D(IDirect3DSurface surface)
    {
        nint surfaceAbi = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            int hrQuery = Marshal.QueryInterface(surfaceAbi, Direct3DDxgiInterfaceAccessGuid, out nint accessPtr);
            Marshal.ThrowExceptionForHR(hrQuery);
            try
            {
                var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPtr);
                try
                {
                    Guid texGuid = D3D11Texture2DGuid;
                    int hrTex = access.GetInterface(ref texGuid, out nint texPtr);
                    Marshal.ThrowExceptionForHR(hrTex);
                    return new ID3D11Texture2D(texPtr);
                }
                finally
                {
                    Marshal.ReleaseComObject(access);
                }
            }
            finally
            {
                if (accessPtr != 0)
                {
                    Marshal.Release(accessPtr);
                }
            }
        }
        finally
        {
            if (surfaceAbi != 0)
            {
                Marshal.Release(surfaceAbi);
            }
        }
    }

    public static void TryDisableBorder(GraphicsCaptureSession session)
    {
        if (!IsBorderRequiredSupported)
        {
            return;
        }

        // GraphicsCaptureSession.IsBorderRequired requiere proyección Win11 (22000+); en TFM 19041 lo invocamos por vtable COM
        // sobre IGraphicsCaptureSession3 (IID: F2CDD966-22AE-5EA1-9596-3A289344C3BE) cuando IsPropertyPresent confirma su presencia.
        nint sessionAbi = 0;
        nint session3Ptr = 0;
        try
        {
            sessionAbi = MarshalInterface<GraphicsCaptureSession>.FromManaged(session);
            Guid session3Guid = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
            int hr = Marshal.QueryInterface(sessionAbi, session3Guid, out session3Ptr);
            if (hr == 0 && session3Ptr != 0)
            {
                var session3 = (IGraphicsCaptureSession3)Marshal.GetObjectForIUnknown(session3Ptr);
                try
                {
                    _ = session3.put_IsBorderRequired(false);
                }
                finally
                {
                    Marshal.ReleaseComObject(session3);
                }
            }
        }
        catch
        {
            // Ignorar si Windows restringe desactivar el borde de captura.
        }
        finally
        {
            if (session3Ptr != 0) Marshal.Release(session3Ptr);
            if (sessionAbi != 0) Marshal.Release(sessionAbi);
        }
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = false)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [ComImport]
    [global::System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow([In] nint window, [In] ref Guid riid, [Out] out nint result);

        [PreserveSig]
        int CreateForMonitor([In] nint monitor, [In] ref Guid riid, [Out] out nint result);
    }

    [ComImport]
    [global::System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface([In] ref Guid iid, [Out] out nint result);
    }

    [ComImport]
    [global::System.Runtime.InteropServices.Guid("F2CDD966-22AE-5EA1-9596-3A289344C3BE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureSession3
    {
        // IInspectable slots (3..5)
        [PreserveSig] int GetIids(out uint iidCount, out nint iids);
        [PreserveSig] int GetRuntimeClassName(out nint className);
        [PreserveSig] int GetTrustLevel(out int trustLevel);

        [PreserveSig]
        int get_IsBorderRequired([Out, MarshalAs(UnmanagedType.U1)] out bool value);

        [PreserveSig]
        int put_IsBorderRequired([In, MarshalAs(UnmanagedType.U1)] bool value);
    }
}
