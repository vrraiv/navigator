using System.Runtime.InteropServices;

namespace SkydiveWin.Interop;

/// <summary>
/// Checks whether a Direct3D 9 device can be created right now. WebView2CompositionControl creates one inside its
/// Loaded handler, where a failure (e.g. D3DERR_NOTAVAILABLE in a disconnected Remote Desktop session) cannot be
/// caught by the caller and terminates the process. The arguments below mirror WebView2's own CreateDevice call.
/// </summary>
internal static class Direct3D9Probe
{
    private const uint D3D_SDK_VERSION = 32;
    private const uint D3DDEVTYPE_HAL = 1;
    private const uint D3DSWAPEFFECT_DISCARD = 1;
    private const uint D3DPRESENT_INTERVAL_ONE = 1;

    // D3DCREATE_FPU_PRESERVE | D3DCREATE_MULTITHREADED | D3DCREATE_HARDWARE_VERTEXPROCESSING
    private const uint CreateFlags = 0x02 | 0x04 | 0x40;

    // IDirect3D9 vtable slot: IUnknown (0-2), then CreateDevice is the 14th IDirect3D9 method.
    private const int CreateDeviceSlot = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DPRESENT_PARAMETERS
    {
        public uint BackBufferWidth;
        public uint BackBufferHeight;
        public uint BackBufferFormat;
        public uint BackBufferCount;
        public uint MultiSampleType;
        public uint MultiSampleQuality;
        public uint SwapEffect;
        public IntPtr hDeviceWindow;
        public int Windowed;
        public int EnableAutoDepthStencil;
        public uint AutoDepthStencilFormat;
        public uint Flags;
        public uint FullScreen_RefreshRateInHz;
        public uint PresentationInterval;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDeviceDelegate(
        IntPtr self,
        uint adapter,
        uint deviceType,
        IntPtr focusWindow,
        uint behaviorFlags,
        ref D3DPRESENT_PARAMETERS presentationParameters,
        out IntPtr device);

    [DllImport("d3d9.dll")]
    private static extern int Direct3DCreate9Ex(uint sdkVersion, out IntPtr d3d9);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    public static bool CanCreateDevice()
    {
        IntPtr d3d9 = IntPtr.Zero;
        IntPtr device = IntPtr.Zero;
        try
        {
            if (Direct3DCreate9Ex(D3D_SDK_VERSION, out d3d9) < 0 || d3d9 == IntPtr.Zero)
            {
                return false;
            }

            IntPtr vtable = Marshal.ReadIntPtr(d3d9);
            var createDevice = Marshal.GetDelegateForFunctionPointer<CreateDeviceDelegate>(
                Marshal.ReadIntPtr(vtable, CreateDeviceSlot * IntPtr.Size));

            var parameters = new D3DPRESENT_PARAMETERS
            {
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                SwapEffect = D3DSWAPEFFECT_DISCARD,
                hDeviceWindow = GetDesktopWindow(),
                Windowed = 1,
                PresentationInterval = D3DPRESENT_INTERVAL_ONE
            };

            return createDevice(d3d9, 0, D3DDEVTYPE_HAL, IntPtr.Zero, CreateFlags, ref parameters, out device) >= 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            if (device != IntPtr.Zero)
            {
                Marshal.Release(device);
            }

            if (d3d9 != IntPtr.Zero)
            {
                Marshal.Release(d3d9);
            }
        }
    }
}
