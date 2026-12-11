using System.Runtime.InteropServices;
using System.Text;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>图形 API 与计算能力的探测结果（显卡页的 Computing/Technologies 行与高级页的图形 API 分节）。</summary>
internal sealed record GpuCaps(
    string Direct3D9,
    string Direct3D10,
    string Direct3D11,
    string Direct3D12,
    string DirectCompute,
    string DirectML,
    string OpenCL,
    string Vulkan,
    string OpenGL,
    string RayTracing);

/// <summary>
/// 用系统 API 探测图形能力，对应 GPU-Z 显卡页的 DirectX Support / Computing / Technologies 与高级页的各分节。
/// 原则：只报告真实查询到的结果，查不到就显示 "—"，不猜。
/// </summary>
internal static class CapabilityProbe
{
    private static GpuCaps? _cache;

    public static GpuCaps Probe()
    {
        if (_cache is not null) return _cache;
        _cache = new GpuCaps(
            Direct3D9(),
            Direct3D10(),
            Direct3D11(),
            Direct3D12(),
            DirectCompute(),
            DirectML(),
            OpenCL(),
            Vulkan(),
            OpenGL(),
            RayTracing());
        return _cache;
    }

    private const string Dash = "—";

    [DllImport("d3d9.dll", EntryPoint = "Direct3DCreate9")]
    private static extern IntPtr Direct3DCreate9(uint sdkVersion);

    [DllImport("d3d10.dll", EntryPoint = "D3D10CreateDevice")]
    private static extern int D3D10CreateDevice(IntPtr pAdapter, int driverType, IntPtr software, uint flags, uint sdkVersion, out IntPtr device);

    /// <summary>DirectX 9：创建 IDirect3D9 即认为可用（与 GPU-Z 高级页 DX9 分节口径一致）。</summary>
    public static string Direct3D9()
    {
        try
        {
            var instance = Direct3DCreate9(0x20);
            if (instance == IntPtr.Zero) return Dash;
            Marshal.Release(instance);
            return "D3D9 可用";
        }
        catch
        {
            return Dash;
        }
    }

    /// <summary>DirectX 10：D3D10CreateDevice 能否创建硬件设备。</summary>
    public static string Direct3D10()
    {
        try
        {
            var result = D3D10CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, 7, out var device);
            if (device != IntPtr.Zero) Marshal.Release(device);
            return result == 0 ? "D3D10 硬件设备" : Dash;
        }
        catch
        {
            return Dash;
        }
    }

    public static string Direct3D11()
    {
        try
        {
            var levels = new[]
            {
                D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1,
                D3D_FEATURE_LEVEL_10_0, D3D_FEATURE_LEVEL_9_3, D3D_FEATURE_LEVEL_9_2, D3D_FEATURE_LEVEL_9_1
            };
            var hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, 0, levels, levels.Length,
                D3D11_SDK_VERSION, out var device, out var level, out _);
            if (device != IntPtr.Zero) Release(device);
            if (hr < 0) return Dash;
            return Name(level);
        }
        catch
        {
            return Dash;
        }
    }

    private static string Name(uint level) => level switch
    {
        D3D_FEATURE_LEVEL_12_1 => "12_1",
        D3D_FEATURE_LEVEL_12_0 => "12_0",
        D3D_FEATURE_LEVEL_11_1 => "11_1",
        D3D_FEATURE_LEVEL_11_0 => "11_0",
        D3D_FEATURE_LEVEL_10_1 => "10_1",
        D3D_FEATURE_LEVEL_10_0 => "10_0",
        D3D_FEATURE_LEVEL_9_3 => "9_3",
        D3D_FEATURE_LEVEL_9_2 => "9_2",
        D3D_FEATURE_LEVEL_9_1 => "9_1",
        _ => Dash
    };

    public static string Direct3D12()
    {
        try
        {
            var hr = D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_11_0, InlineIidD3D12, out var device);
            if (device != IntPtr.Zero) Release(device);
            return hr >= 0 ? "支持" : Dash;
        }
        catch
        {
            return Dash;
        }
    }

    private static string DirectCompute()
    {
        var level = Direct3D11();
        if (level == Dash) return Dash;
        var version = level switch
        {
            "9_1" or "9_2" or "9_3" => "",
            "10_0" or "10_1" => "4.x",
            _ => "5.0"
        };
        return string.IsNullOrEmpty(version) ? Dash : "CS " + version;
    }

    private static string DirectML()
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "DirectML.dll");
            if (!File.Exists(path)) return Dash;
            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? "支持" : "支持（" + version + "）";
        }
        catch
        {
            return Dash;
        }
    }

    private static string OpenCL()
    {
        try
        {
            var lib = LoadLibraryW("OpenCL.dll");
            if (lib == IntPtr.Zero) return Dash;
            try
            {
                var getPlatforms = GetProcAddress(lib, "clGetPlatformIDs");
                var getDevices = GetProcAddress(lib, "clGetDeviceIDs");
                var getInfo = GetProcAddress(lib, "clGetDeviceInfo");
                if (getPlatforms == IntPtr.Zero || getDevices == IntPtr.Zero || getInfo == IntPtr.Zero) return Dash;

                var platforms = new IntPtr[8];
                uint count = 0;
                var getPlatformsDelegate = Marshal.GetDelegateForFunctionPointer<ClGetPlatforms>(getPlatforms);
                if (getPlatformsDelegate(8, platforms, ref count) != 0 || count == 0) return Dash;

                var devices = new IntPtr[16];
                uint deviceCount = 0;
                var getDevicesDelegate = Marshal.GetDelegateForFunctionPointer<ClGetDevices>(getDevices);
                if (getDevicesDelegate(platforms[0], 0xFFFFFFFF, 16, devices, ref deviceCount) != 0 || deviceCount == 0) return Dash;

                var buffer = Marshal.AllocHGlobal(1024);
                try
                {
                    var getInfoDelegate = Marshal.GetDelegateForFunctionPointer<ClGetInfo>(getInfo);
                    var size = IntPtr.Zero;
                    if (getInfoDelegate(devices[0], 0x102F, IntPtr.Zero, IntPtr.Zero, ref size) != 0 || size == IntPtr.Zero) return "支持";
                    getInfoDelegate(devices[0], 0x102F, new IntPtr(1024), buffer, ref size);
                    return Marshal.PtrToStringAnsi(buffer) ?? "支持";
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                FreeLibrary(lib);
            }
        }
        catch
        {
            return Dash;
        }
    }

    private static string Vulkan()
    {
        try
        {
            var lib = LoadLibraryW("vulkan-1.dll");
            if (lib == IntPtr.Zero) return Dash;
            try
            {
                var getVersion = GetProcAddress(lib, "vkEnumerateInstanceVersion");
                if (getVersion == IntPtr.Zero) return "支持";
                var delegateVersion = Marshal.GetDelegateForFunctionPointer<VkEnumerateVersion>(getVersion);
                uint version = 0;
                if (delegateVersion(ref version) != 0) return "支持";
                return (version >> 22) + "." + ((version >> 12) & 0x3FF) + "." + (version & 0xFFF);
            }
            finally
            {
                FreeLibrary(lib);
            }
        }
        catch
        {
            return Dash;
        }
    }

    private static string RayTracing()
    {
        // 光线追踪需要 D3D12 + 驱动暴露 DXR 层；集显与旧驱动一般不支持，这里以 D3D12 可用性作为上界提示。
        var d3d12 = Direct3D12();
        return d3d12 == "支持" ? "需要 DXR 驱动支持（本页未实测）" : Dash;
    }

    /// <summary>建隐藏窗口和 WGL 上下文读 GL_VERSION；失败返回 "—"。</summary>
    private static string OpenGL()
    {
        IntPtr hwnd = IntPtr.Zero;
        IntPtr dc = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        try
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>() };
            wc.lpfnWndProc = DefWindowProcW;
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = "DeepSeekCHANGLProbe";
            RegisterClassExW(ref wc);
            hwnd = CreateWindowExW(0, "DeepSeekCHANGLProbe", "", 0, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return Dash;
            dc = GetDC(hwnd);
            if (dc == IntPtr.Zero) return Dash;

            var pfd = new PIXELFORMATDESCRIPTOR
            {
                nSize = (ushort)Marshal.SizeOf<PIXELFORMATDESCRIPTOR>(),
                nVersion = 1,
                dwFlags = 0x25,
                cColorBits = 32
            };
            var format = ChoosePixelFormat(dc, ref pfd);
            if (format == 0 || !SetPixelFormat(dc, format, ref pfd)) return Dash;
            context = wglCreateContext(dc);
            if (context == IntPtr.Zero || !wglMakeCurrent(dc, context)) return Dash;

            var pointer = glGetString(0x1F02);
            if (pointer == IntPtr.Zero) return Dash;
            var text = Marshal.PtrToStringAnsi(pointer) ?? Dash;
            return text.Length > 40 ? text[..40] : text;
        }
        catch
        {
            return Dash;
        }
        finally
        {
            if (context != IntPtr.Zero && dc != IntPtr.Zero) wglMakeCurrent(dc, IntPtr.Zero);
            if (context != IntPtr.Zero) wglDeleteContext(context);
            if (dc != IntPtr.Zero && hwnd != IntPtr.Zero) ReleaseDC(hwnd, dc);
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
        }
    }

    private static void Release(IntPtr unknown)
    {
        try
        {
            var vtable = Marshal.ReadIntPtr(unknown);
            var release = Marshal.GetDelegateForFunctionPointer<ReleaseFn>(Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));
            release(unknown);
        }
        catch
        {
        }
    }

    // ---- P/Invoke ----

    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_FEATURE_LEVEL_9_1 = 0x9100;
    private const uint D3D_FEATURE_LEVEL_9_2 = 0x9200;
    private const uint D3D_FEATURE_LEVEL_9_3 = 0x9300;
    private const uint D3D_FEATURE_LEVEL_10_0 = 0xA000;
    private const uint D3D_FEATURE_LEVEL_10_1 = 0xA100;
    private const uint D3D_FEATURE_LEVEL_11_0 = 0xB000;
    private const uint D3D_FEATURE_LEVEL_11_1 = 0xB100;
    private const uint D3D_FEATURE_LEVEL_12_0 = 0xC000;
    private const uint D3D_FEATURE_LEVEL_12_1 = 0xC100;

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
        [In] uint[] featureLevels, int featureLevelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);

    [DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(IntPtr adapter, uint minFeatureLevel, in Guid iid, out IntPtr device);

    private static readonly Guid InlineIidD3D12 = new("189819f1-1db6-4b57-be54-1821339b85f7");

    private delegate int ReleaseFn(IntPtr instance);

    private delegate int ClGetPlatforms(uint count, [Out] IntPtr[] platforms, ref uint actual);
    private delegate int ClGetDevices(IntPtr platform, uint type, uint count, [Out] IntPtr[] devices, ref uint actual);
    private delegate int ClGetInfo(IntPtr device, uint param, IntPtr size, IntPtr value, ref IntPtr returned);
    private delegate int VkEnumerateVersion(ref uint version);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate? lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize;
        public ushort nVersion;
        public uint dwFlags;
        public byte iPixelType;
        public byte cColorBits;
        public byte cRedBits;
        public byte cRedShift;
        public byte cGreenBits;
        public byte cGreenShift;
        public byte cBlueBits;
        public byte cBlueShift;
        public byte cAlphaBits;
        public byte cAlphaShift;
        public byte cAccumBits;
        public byte cAccumRedBits;
        public byte cAccumGreenBits;
        public byte cAccumBlueBits;
        public byte cAccumAlphaBits;
        public byte cDepthBits;
        public byte cStencilBits;
        public byte cAuxBuffers;
        public byte iLayerType;
        public byte bReserved;
        public uint dwLayerMask;
        public uint dwVisibleMask;
        public uint dwDamageMask;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int ChoosePixelFormat(IntPtr dc, ref PIXELFORMATDESCRIPTOR format);

    [DllImport("gdi32.dll")]
    private static extern bool SetPixelFormat(IntPtr dc, int format, ref PIXELFORMATDESCRIPTOR descriptor);

    [DllImport("opengl32.dll")]
    private static extern IntPtr wglCreateContext(IntPtr dc);

    [DllImport("opengl32.dll")]
    private static extern bool wglMakeCurrent(IntPtr dc, IntPtr context);

    [DllImport("opengl32.dll")]
    private static extern bool wglDeleteContext(IntPtr context);

    [DllImport("opengl32.dll")]
    private static extern IntPtr glGetString(uint name);
}
