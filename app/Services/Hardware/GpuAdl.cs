using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// AMD 显卡传感器读取（ADL2）。GPU-Z 在 A 卡上走同一条路：ADL 的 Overdrive5 在集显/新卡上大多返回
/// ADL_ERR_NOT_SUPPORTED，真正可用的是 ADL2 上下文 API 加 ADL2_New_QueryPMLogData_Get（PMLog 传感器表）。
/// 这里只做用户态 ADL；需要内核驱动的项目（显存时序、PCI 原始寄存器写入）属于 GPU-Z 自带驱动的范畴，不做。
/// ADL 未安装或没有 A 卡时全部返回空，调用方据此留空。
/// </summary>
internal static class GpuAdl
{
    /// <summary>一条 PMLog 传感器。Value 的原始单位由传感器决定，调用方按 Id 解释。</summary>
    public readonly record struct Sensor(int Id, int Value);

    /// <summary>单张 AMD 卡的一次快照；Sensors 为空表示 ADL 不可用。</summary>
    public sealed record Snapshot(
        int AdapterIndex,
        string Name,
        int VendorId,
        int BusNumber,
        int DeviceNumber,
        int FunctionNumber,
        string PnpString,
        string BiosPartNumber,
        string BiosVersion,
        string BiosDate,
        int MemoryType,
        long MemorySizeMb,
        IReadOnlyDictionary<int, int> Sensors);

    private const int SensorCount = 256;
    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _available;
    private static IntPtr _module;
    private static IntPtr _context;
    private static MallocCallback? _malloc;
    private static Create2? _create;
    private static Destroy2? _destroy;
    private static AdapterNumberGet? _adapterNumberGet;
    private static AdapterInfoGet? _adapterInfoGet;
    private static PmLogGet? _pmLogGet;

    /// <summary>读取全部活动适配器；同一块卡有多个显示输出时会按 PNP 设备路径去重。</summary>
    public static IReadOnlyList<Snapshot> ReadAll()
    {
        lock (Gate)
        {
            if (!EnsureInit()) return Array.Empty<Snapshot>();
            try
            {
                var count = 0;
                if (_adapterNumberGet!(_context, ref count) != 0 || count <= 0) return Array.Empty<Snapshot>();
                var stride = Marshal.SizeOf<AdapterInfo>();
                var buffer = Marshal.AllocHGlobal(stride * count);
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var seed = new AdapterInfo { ISize = stride };
                        Marshal.StructureToPtr(seed, buffer + i * stride, false);
                    }
                    if (_adapterInfoGet!(_context, buffer, stride * count) != 0) return Array.Empty<Snapshot>();

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var result = new List<Snapshot>();
                    for (var i = 0; i < count; i++)
                    {
                        var entry = Marshal.PtrToStructure<AdapterInfo>(buffer + i * stride);
                        if (entry.IExist == 0) continue;
                        // 同一 GPU 的多个输出共享 PNP 前缀（末尾形如 &01、&02），只保留第一个。
                        var key = BasePnp(entry.StrPNPString);
                        if (!seen.Add(key)) continue;
                        result.Add(ReadAdapter(i, entry));
                    }
                    return result;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return Array.Empty<Snapshot>();
            }
        }
    }

    /// <summary>只读传感器（1 秒刷新用）；读不到返回空表。</summary>
    public static IReadOnlyDictionary<int, int> ReadSensors(int adapterIndex)
    {
        lock (Gate)
        {
            if (!EnsureInit() || _pmLogGet is null) return new Dictionary<int, int>();
            return ReadPmLog(adapterIndex);
        }
    }

    private static string BasePnp(string? pnp)
    {
        if (string.IsNullOrEmpty(pnp)) return "";
        var last = pnp.LastIndexOf('&');
        return last > 0 && pnp.Length - last <= 3 ? pnp[..last] : pnp;
    }

    private static Snapshot ReadAdapter(int index, AdapterInfo info)
    {
        // 注意：不再调用 ADL2_Adapter_VideoBiosInfo_Get / ADL2_Adapter_MemoryInfo_Get。
        // 这两个导出在本机（Adrenalin 26.x）每次调用都会损坏进程堆，几秒后 ntdll!RtlReportCriticalFailure
        // 0xC0000374 或 coreclr 0xC0000005 崩溃；BIOS/显存改为读取注册表（HardwareInformation.BiosString、qwMemorySize），
        // 结果与 ADL 返回值一致。
        var bios = (PartNumber: string.Empty, Version: string.Empty, Date: string.Empty);
        var memory = (Type: 0, SizeMb: 0L);
        return new Snapshot(
            index,
            info.StrAdapterName ?? "",
            info.IVendorID,
            info.IBusNumber,
            info.IDeviceNumber,
            info.IFunctionNumber,
            info.StrPNPString ?? "",
            bios.PartNumber,
            bios.Version,
            bios.Date,
            memory.Type,
            memory.SizeMb,
            ReadPmLog(index));
    }

    private static IReadOnlyDictionary<int, int> ReadPmLog(int index)
    {
        var sensors = new Dictionary<int, int>();
        if (_pmLogGet is null) return sensors;
        var size = 4 + SensorCount * 8;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, size);
            if (_pmLogGet(_context, index, buffer) != 0) return sensors;
            for (var i = 0; i < SensorCount; i++)
            {
                var supported = Marshal.ReadInt32(buffer, 4 + i * 8);
                if (supported == 0) continue;
                sensors[i] = Marshal.ReadInt32(buffer, 4 + i * 8 + 4);
            }
        }
        catch
        {
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return sensors;
    }

    private static string ReadAscii(IntPtr pointer, int length)
    {
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) end = length;
        return System.Text.Encoding.ASCII.GetString(bytes, 0, end).Trim();
    }

    /// <summary>
    /// 静态持有 malloc 回调：ADL 会长期保存这个函数指针，若每次重新赋值，
    /// 旧的委托可能被 GC 回收，之后 ADL 内部再回调就会崩在 coreclr（0xC0000005）。
    /// </summary>
    // ADL 内部会用 CRT 的 free() 释放这些内存，所以必须用同一套 CRT 的 malloc 分配。
    // 用 Marshal.AllocHGlobal（进程堆）会被 ucrtbase 的 free 当成非法指针，几分钟后崩在 coreclr。
    [DllImport("ucrtbase.dll", EntryPoint = "malloc", SetLastError = false)]
    private static extern IntPtr CrtMalloc(UIntPtr size);

    private static readonly MallocCallback MallocHook = static size => Marshal.AllocHGlobal(size);

    private static bool EnsureInit()
    {
        lock (Gate)
        {
            if (_initialized) return _available;
            return InitializeLocked();
        }
    }

    private static bool InitializeLocked()
    {
        _initialized = true;
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "atiadlxx.dll");
            if (!File.Exists(path)) path = Path.Combine(Environment.SystemDirectory, "atiadlxy.dll");
            if (!File.Exists(path)) return _available = false;
            _module = NativeLibrary.Load(path);

            _create = Bind<Create2>("ADL2_Main_Control_Create");
            _destroy = Bind<Destroy2>("ADL2_Main_Control_Destroy");
            _adapterNumberGet = Bind<AdapterNumberGet>("ADL2_Adapter_NumberOfAdapters_Get");
            _adapterInfoGet = Bind<AdapterInfoGet>("ADL2_Adapter_AdapterInfo_Get");
            _pmLogGet = Bind<PmLogGet>("ADL2_New_QueryPMLogData_Get");
            if (_create is null || _adapterNumberGet is null || _adapterInfoGet is null) return _available = false;

            if (_create(MallocHook, 1, out _context) != 0) return _available = false;
            return _available = true;
        }
        catch
        {
            return _available = false;
        }
    }

    private static T? Bind<T>(string name) where T : Delegate
    {
        try
        {
            var address = NativeLibrary.GetExport(_module, name);
            return (T)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }
        catch
        {
            return null;
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            try
            {
                if (_context != IntPtr.Zero) _destroy?.Invoke(_context);
            }
            catch
            {
            }
            _context = IntPtr.Zero;
            if (_module != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_module); } catch { }
                _module = IntPtr.Zero;
            }
            _initialized = false;
            _available = false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MallocCallback(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Create2(MallocCallback callback, int enumConnections, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Destroy2(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdapterNumberGet(IntPtr context, ref int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdapterInfoGet(IntPtr context, IntPtr info, int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BiosInfoGet(IntPtr context, int adapter, IntPtr bios);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MemoryInfoGet(IntPtr context, int adapter, IntPtr memory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PmLogGet(IntPtr context, int adapter, IntPtr output);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AdapterInfo
    {
        public int ISize;
        public int IAdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrUDID;
        public int IBusNumber;
        public int IDeviceNumber;
        public int IFunctionNumber;
        public int IVendorID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrAdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrDisplayName;
        public int IPresent;
        public int IExist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrDriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrDriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string StrPNPString;
        public int IOSDisplayIndex;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct BiosInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string PartNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 12)] public string Date;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public int IMemoryType;
        public int IMemorySize;
        public int IMemoryBandwidth;
    }
}