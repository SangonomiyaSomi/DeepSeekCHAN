using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// 直接向图形栈询问能力：D3D9 设备能力、D3D10/11/12 特性级别、DXGI 适配器内存、DXVA 解码配置、OpenCL 设备属性。
/// 全部为只读查询，失败返回空值而不是抛异常。
/// </summary>
internal static class GraphicsCaps
{
    public sealed record AdapterMemory(string Name, long DedicatedVideo, long DedicatedSystem, long SharedSystem, uint VendorId, uint DeviceId, string DeviceName);

    public sealed record D3D9Caps(uint VertexShaderVersion, uint PixelShaderVersion, uint MaxTextureWidth, uint MaxTextureHeight,
        uint MaxVolumeExtent, uint MaxTextureRepeat, uint MaxTextureAspectRatio, uint MaxAnisotropy, uint MaxTextureBlendStages,
        uint MaxSimultaneousTextures, uint MaxActiveLights, uint MaxUserClipPlanes, uint MaxVertexBlendMatrices,
        uint MaxPointSize, uint MaxPrimitiveCount, uint MaxStreams, uint MaxStreamStride, uint MaxVertexShaderConst,
        uint Caps, uint Caps2, uint Caps3, uint PresentationIntervals, uint CursorCaps, uint DevCaps, uint RasterCaps,
        uint ZCmpCaps, uint SrcBlendCaps, uint DestBlendCaps, uint AlphaCmpCaps, uint ShadeCaps, uint TextureCaps,
        uint MaxSimultaneousRt);

    public sealed record FeatureLevels(string? Direct3D10, string? Direct3D10_1, string? Direct3D11, string? Direct3D12);

    public sealed record VideoDecoder(string Guid, bool Supported, IReadOnlyList<string> Formats, IReadOnlyList<bool> Resolutions);

    private static readonly Dictionary<int, AdapterMemory?> _adapters = [];
    private static readonly Dictionary<int, D3D9Caps?> _d3d9Caps = [];
    private static FeatureLevels? _levels;
    private static List<VideoDecoder>? _decoders;

    public static AdapterMemory? PrimaryAdapter() => AdapterAt(0);

    /// <summary>按 DXGI 适配器序号取内存/名称；同一序号结果缓存。</summary>
    public static AdapterMemory? AdapterAt(int index)
    {
        lock (_adapters)
        {
            if (_adapters.TryGetValue(index, out var cached)) return cached;
        }

        AdapterMemory? result = null;
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr adapterPtr = IntPtr.Zero;
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out factoryPtr) == 0 && factoryPtr != IntPtr.Zero)
            {
                var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
                if (factory.EnumAdapters1((uint)index, out adapterPtr) == 0 && adapterPtr != IntPtr.Zero)
                {
                    var adapter = (IDXGIAdapter1)Marshal.GetObjectForIUnknown(adapterPtr);
                    if (adapter.GetDesc1(out var desc) == 0)
                    {
                        result = new AdapterMemory(desc.Description ?? string.Empty, (long)desc.DedicatedVideoMemory,
                            (long)desc.DedicatedSystemMemory, (long)desc.SharedSystemMemory, desc.VendorId, desc.DeviceId,
                            desc.DeviceName ?? string.Empty);
                    }
                    Marshal.ReleaseComObject(adapter);
                }
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            result = null;
        }
        finally
        {
            if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
        }

        lock (_adapters) _adapters[index] = result;
        return result;
    }

    /// <summary>取 DXGI 适配器指针（调用方负责 Release）；失败返回 IntPtr.Zero。</summary>
    private static IntPtr AdapterPointer(int index)
    {
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero) return IntPtr.Zero;
            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            var hr = factory.EnumAdapters1((uint)index, out var adapterPtr);
            Marshal.ReleaseComObject(factory);
            return hr == 0 ? adapterPtr : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
        }
    }

    /// <summary>D3D9 设备能力。结构按 d3d9caps.h 的字段顺序读取固定偏移。</summary>
    public static D3D9Caps? D3D9(int adapterIndex = 0)
    {
        lock (_d3d9Caps)
        {
            if (_d3d9Caps.TryGetValue(adapterIndex, out var cached)) return cached;
        }
        D3D9Caps? result = null;
        try
        {
            var d3d9 = Direct3DCreate9(0x20);
            if (d3d9 == IntPtr.Zero) return null;
            var vtbl = Marshal.ReadIntPtr(d3d9);
            // IDirect3D9::GetDeviceCaps 是第 15 个方法（索引 14）。
            var getCaps = Marshal.GetDelegateForFunctionPointer<GetDeviceCapsDelegate>(Marshal.ReadIntPtr(vtbl, 14 * IntPtr.Size));
            // D3D9 的适配器序号不一定等于 DXGI 序号（Optimus 机器上默认适配器可能是独显），
            // 先用 GetAdapterIdentifier 按设备名反查真正的序号。
            var ordinal = (uint)Math.Max(adapterIndex, 0);
            var wanted = AdapterAt(adapterIndex)?.Name;
            var matchedAdapter = false;
            if (!string.IsNullOrWhiteSpace(wanted))
            {
                try
                {
                    // IDirect3D9：QueryInterface/AddRef/Release(0-2) + RegisterSoftwareDevice(3) + GetAdapterCount(4) + GetAdapterIdentifier(5)
                    var getIdentifier = Marshal.GetDelegateForFunctionPointer<GetAdapterIdentifierDelegate>(Marshal.ReadIntPtr(vtbl, 5 * IntPtr.Size));
                    for (uint candidate = 0; candidate < 8; candidate++)
                    {
                        // D3DADAPTER_IDENTIFIER9 约 1108 字节，宁大勿小，避免越界写坏托管堆。
                        var identifier = new byte[2048];
                        var idHandle = GCHandle.Alloc(identifier, GCHandleType.Pinned);
                        try
                        {
                            if (getIdentifier(d3d9, candidate, 0, idHandle.AddrOfPinnedObject()) != 0) continue;
                        }
                        finally
                        {
                            idHandle.Free();
                        }
                        // D3DADAPTER_IDENTIFIER9：Driver[512] + Description[512] + DeviceName[32] + DriverVersion(12) + VendorId/DeviceId/SubSysId/Revision
                        // Driver[512] + Description[512] + DeviceName[32] = 1056，DriverVersion 8 字节 → VendorId 1064、DeviceId 1068。
                        var vendorId = BitConverter.ToUInt32(identifier, 1064);
                        var deviceId = BitConverter.ToUInt32(identifier, 1068);
                        var adapterInfo = AdapterAt(adapterIndex);
                        var matches = adapterInfo is not null && vendorId == adapterInfo.VendorId && deviceId == adapterInfo.DeviceId;
                        if (!matches)
                        {
                            var description = System.Text.Encoding.ASCII.GetString(identifier, 512, 512).TrimEnd((char)0).Trim();
                            matches = description.Length > 0 && wanted.Length > 0 &&
                                      (description.Contains(wanted, StringComparison.OrdinalIgnoreCase) ||
                                       wanted.Contains(description, StringComparison.OrdinalIgnoreCase));
                        }
                        if (matches)
                        {
                            ordinal = candidate;
                            matchedAdapter = true;
                            break;
                        }
                    }
                }
                catch
                {
                    // 取不到就退回原序号。
                }

                // 混合显卡机器上 D3D9 可能根本不枚举集显（Optimus），此时宁可留空也不冒充独显的 caps。
                if (!matchedAdapter) return null;
            }

            var caps = new byte[256];
            var handle = GCHandle.Alloc(caps, GCHandleType.Pinned);
            try
            {
                var hr = getCaps(d3d9, ordinal, 1 /* D3DDEVTYPE_HAL */, handle.AddrOfPinnedObject());
                if (hr != 0) return null;
            }
            finally
            {
                handle.Free();
            }

            uint U32(int offset) => BitConverter.ToUInt32(caps, offset);
            result = new D3D9Caps(U32(196), U32(204), U32(88), U32(92), U32(96), U32(100), U32(104), U32(108),
                U32(148), U32(152), U32(160), U32(164), U32(168), (uint)BitConverter.ToSingle(caps, 176), U32(180), U32(188), U32(192), U32(200),
                U32(8), U32(12), U32(16), U32(20), U32(24), U32(28), U32(36), U32(40), U32(44), U32(48), U32(52), U32(56), U32(60),
                caps.Length >= 244 ? U32(240) : 0);
            Marshal.Release(d3d9);
        }
        catch
        {
            result = null;
        }
        lock (_d3d9Caps) _d3d9Caps[adapterIndex] = result;
        return result;
    }

    public static FeatureLevels Levels()
    {
        if (_levels is not null) return _levels;
        var d10 = D3D10Supported(0x0000) ? "10.0" : null;
        var d10_1 = D3D10Supported(0x0001) ? "10.1" : null;
        _levels = new FeatureLevels(d10, d10_1, null, null);
        return _levels;
    }

    private static bool D3D10Supported(uint level)
    {
        // D3D10CreateDevice(nullptr, driverType=1(HARDWARE), 0, flags=0, SDKVersion=level, out device)
        var hr = D3D10CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, level, out var device);
        if (hr != 0 || device == IntPtr.Zero) return false;
        Marshal.Release(device);
        return true;
    }

public sealed record OpenClInfo(string PlatformName, string PlatformVendor, string PlatformProfile, string PlatformVersion,
        string DeviceName, string BoardName, ulong GlobalMemory, uint ClockMhz, uint ComputeUnits, uint SimdPerUnit,
        bool Available, bool Compiler, bool Linker, uint QueueProperties, uint SvmCapabilities,
        uint DoubleFp, uint SingleFp, uint HalfFp, uint AddressBits, ulong LocalMemory, ulong GlobalCache, uint CacheLine);

    public sealed record WddmInfo(string Version, string UmdDriver, long DedicatedVideo, long DedicatedSystem,
        long SharedSystem, string Adapter, string Bios, string Dac, string Chip, string HardwareAcceleratedGpu);

    private static OpenClInfo? _opencl;
    private static bool _openclTried;


    /// <summary>DXVA 探测失败时的原因（HRESULT / 查询接口返回值）。</summary>
    public static string LastVideoError { get; private set; } = string.Empty;

private static OpenClInfo? OpenClFor(IntPtr platform, IntPtr device)
    {
        try
        {

            string QueryString(bool isPlatform, uint name)
            {
                try
                {
                    var size = UIntPtr.Zero;
                    if (isPlatform) clGetPlatformInfo(platform, name, UIntPtr.Zero, IntPtr.Zero, ref size);
                    else clGetDeviceInfo(device, name, UIntPtr.Zero, IntPtr.Zero, ref size);
                    var length = (int)size.ToUInt64();
                    if (length <= 1) return "—";
                    var buffer = new byte[length];
                    var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                    try
                    {
                        var ok = isPlatform
                            ? clGetPlatformInfo(platform, name, size, handle.AddrOfPinnedObject(), ref size) == 0
                            : clGetDeviceInfo(device, name, size, handle.AddrOfPinnedObject(), ref size) == 0;
                        if (!ok) return "—";
                        return System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0');
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
                catch
                {
                    return "—";
                }
            }

            ulong QueryValue(uint name, int bytes)
            {
                try
                {
                    var buffer = new byte[8];
                    var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                    try
                    {
                        var size = (UIntPtr)(uint)bytes;
                        if (clGetDeviceInfo(device, name, size, handle.AddrOfPinnedObject(), ref size) != 0) return 0;
                    }
                    finally
                    {
                        handle.Free();
                    }
                    return bytes switch
                    {
                        1 => buffer[0],
                        2 => BitConverter.ToUInt16(buffer, 0),
                        4 => BitConverter.ToUInt32(buffer, 0),
                        _ => BitConverter.ToUInt64(buffer, 0),
                    };
                }
                catch
                {
                    return 0;
                }
            }

            var queue = (uint)QueryValue(0x102A, 8);
            var svm = (uint)QueryValue(0x1053, 8);
            var doubleFp = (uint)QueryValue(0x1032, 8);
            var singleFp = (uint)QueryValue(0x101B, 8);
            var halfFp = (uint)QueryValue(0x1033, 8);

            return new OpenClInfo(
                QueryString(true, 0x0902),
                QueryString(true, 0x0903),
                QueryString(true, 0x0900),
                QueryString(true, 0x0901),
                QueryString(false, 0x102B),
                QueryString(false, 0x4038),
                QueryValue(0x101F, 8),
                (uint)QueryValue(0x100C, 4),
                (uint)QueryValue(0x1002, 4),
                0,
                QueryValue(0x1027, 4) != 0,
                QueryValue(0x1028, 4) != 0,
                QueryValue(0x103E, 4) != 0,
                queue,
                svm,
                doubleFp,
                singleFp,
                halfFp,
                (uint)QueryValue(0x100D, 4),
                QueryValue(0x1023, 8),
                QueryValue(0x101E, 8),
                (uint)QueryValue(0x101D, 4)
            );
        }
        catch
        {
            return null;
        }
    }

    /// <summary>跨所有 OpenCL 平台找与适配器名称匹配的设备（AMD 与 NVIDIA 各有一个平台）。</summary>
    private static (IntPtr Platform, IntPtr Device) FindOpenClDevice(int adapterIndex, string? adapterNameHint)
    {
        var platforms = new IntPtr[8];
        if (clGetPlatformIDsMany((uint)platforms.Length, platforms, out var platformCount) != 0 || platformCount == 0)
        {
            return (IntPtr.Zero, IntPtr.Zero);
        }
        var adapterName = !string.IsNullOrWhiteSpace(adapterNameHint)
            ? adapterNameHint!
            : AdapterAt(adapterIndex)?.Name ?? string.Empty;
        var wantNvidia = adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
        var wantAmd = adapterName.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || adapterName.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
        for (var index = 0; index < (int)platformCount; index++)
        {
            var device = SelectOpenClDevice(platforms[index], adapterIndex, adapterNameHint);
            if (device == IntPtr.Zero) continue;
            if (!wantNvidia && !wantAmd) return (platforms[index], device);
            var name = OpenClDeviceName(device);
            if (wantNvidia && name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return (platforms[index], device);
            if (wantAmd && !name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return (platforms[index], device);
        }
        return (IntPtr.Zero, IntPtr.Zero);
    }

    private static string OpenClDeviceName(IntPtr device)
    {
        var size = UIntPtr.Zero;
        if (clGetDeviceInfo(device, 0x102B, UIntPtr.Zero, IntPtr.Zero, ref size) != 0) return string.Empty;
        var length = (int)size.ToUInt64();
        if (length <= 1) return string.Empty;
        var buffer = new byte[length];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            if (clGetDeviceInfo(device, 0x102B, size, handle.AddrOfPinnedObject(), ref size) != 0) return string.Empty;
            return System.Text.Encoding.UTF8.GetString(buffer).TrimEnd((char)0);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>按显卡序号挑 OpenCL 设备：优先用设备名与 DXGI 适配器名匹配，其次按序号。</summary>
    private static IntPtr SelectOpenClDevice(IntPtr platform, int adapterIndex, string? adapterNameHint = null)
    {
        try
        {
            var devices = new IntPtr[16];
            if (clGetDeviceIDsMany(platform, 0xFFFFFFFF, (uint)devices.Length, devices, out var count) != 0 || count == 0) return IntPtr.Zero;

            string DeviceName(IntPtr candidate)
            {
                var size = UIntPtr.Zero;
                if (clGetDeviceInfo(candidate, 0x102B, UIntPtr.Zero, IntPtr.Zero, ref size) != 0) return string.Empty;
                var length = (int)size.ToUInt64();
                if (length <= 1) return string.Empty;
                var buffer = new byte[length];
                var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    if (clGetDeviceInfo(candidate, 0x102B, size, handle.AddrOfPinnedObject(), ref size) != 0) return string.Empty;
                    return System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0');
                }
                finally
                {
                    handle.Free();
                }
            }

            var adapterName = !string.IsNullOrWhiteSpace(adapterNameHint)
                ? adapterNameHint!
                : AdapterAt(adapterIndex)?.Name ?? string.Empty;
            var wantNvidia = adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            var wantAmd = adapterName.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                || adapterName.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
            for (var index = 0; index < (int)count; index++)
            {
                var name = DeviceName(devices[index]);
                if (wantNvidia && name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return devices[index];
                if (wantAmd && !name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return devices[index];
            }
            return count > 0 ? devices[Math.Min(Math.Max(adapterIndex, 0), (int)count - 1)] : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static readonly Dictionary<int, OpenClInfo?> _openclByAdapter = [];

    public static OpenClInfo? OpenCl(int adapterIndex = 0)
    {
        lock (_openclByAdapter)
        {
            if (_openclByAdapter.TryGetValue(adapterIndex, out var cached)) return cached;
        }
        OpenClInfo? result = null;
        try
        {
            var (platform, device) = FindOpenClDevice(adapterIndex, null);
            if (device != IntPtr.Zero) result = OpenClFor(platform, device);
        }
        catch
        {
            result = null;
        }
        lock (_openclByAdapter) _openclByAdapter[adapterIndex] = result;
        return result;
    }

    /// <summary>GPU-Z OpenCL 分节的完整条目表（按界面顺序）。取不到的项返回 "—"。</summary>
    public static List<(string LabelKey, string Value)> OpenClItems(int adapterIndex = 0, string? adapterName = null)
    {
        var list = new List<(string, string)>();
        try
        {
            var (platform, device) = FindOpenClDevice(adapterIndex, adapterName);
            if (device == IntPtr.Zero) return list;

            string Str(uint name, bool isPlatform = false)
            {
                try
                {
                    var size = UIntPtr.Zero;
                    if (isPlatform) clGetPlatformInfo(platform, name, UIntPtr.Zero, IntPtr.Zero, ref size);
                    else clGetDeviceInfo(device, name, UIntPtr.Zero, IntPtr.Zero, ref size);
                    var length = (int)size.ToUInt64();
                    if (length <= 1) return "—";
                    var buffer = new byte[length];
                    var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                    try
                    {
                        var ok = isPlatform
                            ? clGetPlatformInfo(platform, name, size, handle.AddrOfPinnedObject(), ref size) == 0
                            : clGetDeviceInfo(device, name, size, handle.AddrOfPinnedObject(), ref size) == 0;
                        if (!ok) return "—";
                        return System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0');
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
                catch
                {
                    return "—";
                }
            }

            ulong? Num(uint name, int bytes)
            {
                try
                {
                    var buffer = new byte[8];
                    var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                    try
                    {
                        var size = (UIntPtr)(uint)bytes;
                        if (clGetDeviceInfo(device, name, size, handle.AddrOfPinnedObject(), ref size) != 0) return null;
                    }
                    finally
                    {
                        handle.Free();
                    }
                    return bytes switch
                    {
                        1 => buffer[0],
                        2 => BitConverter.ToUInt16(buffer, 0),
                        4 => BitConverter.ToUInt32(buffer, 0),
                        _ => BitConverter.ToUInt64(buffer, 0),
                    };
                }
                catch
                {
                    return null;
                }
            }

            string Yes(ulong? value) => value is null ? "—" : Loc.Get(value.Value != 0 ? "L.Common.Yes" : "L.Common.No");
            string MB(ulong? value) => value is null || value == 0 ? "—" : (value.Value / 1024 / 1024) + " MB";
            string Size(ulong? value) => value is null || value == 0 ? "—"
                : value.Value < 1024 ? value.Value + " Bytes"
                : value.Value < 1024 * 1024 ? (value.Value / 1024.0).ToString("0.#") + " KB"
                : (value.Value / 1024.0 / 1024.0).ToString("0.#") + " MB";
            string Bits(ulong? value) => value is null || value == 0 ? "—" : value.Value + " bits";
            string Fp(ulong? bits)
            {
                if (bits is null || bits == 0) return "None";
                var parts = new List<string>();
                var v = bits.Value;
                if ((v & 0x1) != 0) parts.Add("Denorm");
                if ((v & 0x2) != 0) parts.Add("INF NAN");
                if ((v & 0x4) != 0) parts.Add("Round Nearest");
                if ((v & 0x8) != 0) parts.Add("Round Zero");
                if ((v & 0x10) != 0) parts.Add("Round Inf");
                if ((v & 0x20) != 0) parts.Add("FMA");
                if ((v & 0x40) != 0) parts.Add("Soft Float");
                if ((v & 0x80) != 0) parts.Add("Correctly Rounded");
                return string.Join(", ", parts);
            }

            var queue = Num(0x102A, 8) ?? 0;
            var queueText = new List<string>();
            if ((queue & 0x1) != 0) queueText.Add("Out of Order");
            if ((queue & 0x2) != 0) queueText.Add("Profiling");

            var svm = Num(0x1053, 8) ?? 0;
            var svmText = new List<string>();
            if ((svm & 0x1) != 0) svmText.Add("Coarse");
            if ((svm & 0x2) != 0) svmText.Add("Fine");
            if ((svm & 0x4) != 0) svmText.Add("Atomics");
            if ((svm & 0x8) != 0) svmText.Add("Fine System");

            var cacheType = Num(0x101C, 4) ?? 0;
            var cacheTypeText = cacheType switch { 1 => "Read Only Cache", 2 => "RW Cache", _ => "" };
            var cacheBytes = Num(0x101E, 8) ?? 0;
            var cacheText = cacheBytes == 0 ? "—"
                : cacheBytes + " Bytes" + (cacheTypeText.Length > 0 ? " (" + cacheTypeText + ")" : "");

            var localType = Num(0x1022, 4) ?? 0;
            var localBytes = Num(0x1023, 8) ?? 0;
            var localText = localBytes == 0 ? "—"
                : (localType == 2 ? "Global" : "Local") + " (" + Size(localBytes) + ")";

            var exec = Num(0x1029, 8) ?? 0;
            var execText = (exec == 0) ? "—" : ((exec & 0x1) != 0 ? "Kernel" : "") + ((exec & 0x2) != 0 ? " Native Kernel" : "");

            list.Add(("L.Hardware.Adv.PlatformName", Str(0x0902, true)));
            list.Add(("L.Hardware.Adv.PlatformVendor", Str(0x0903, true)));
            list.Add(("L.Hardware.Adv.PlatformProfile", Str(0x0900, true)));
            list.Add(("L.Hardware.Adv.PlatformVersion", Str(0x0901, true)));
            list.Add(("L.Hardware.Adv.GlobalMemory", MB(Num(0x101F, 8))));
            list.Add(("L.Hardware.Adv.Clock", Num(0x100C, 4) is { } clk ? clk + " MHz" : "—"));
            list.Add(("L.Hardware.Adv.ComputeUnits", Num(0x1002, 4)?.ToString() ?? "—"));
            // AMD 私有扩展（cl_amd_device_attribute_query）实测枚举：0x4040 SIMD/CU、0x4041 SIMD 宽度、0x4043 波前宽度。
            list.Add(("L.Hardware.Adv.SimdPerUnit", Num(0x4040, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.DeviceAvailable", Yes(Num(0x1027, 4))));
            list.Add(("L.Hardware.Adv.CompilerAvailable", Yes(Num(0x1028, 4))));
            list.Add(("L.Hardware.Adv.LinkerAvailable", Yes(Num(0x103E, 4))));
            list.Add(("L.Hardware.Adv.PreferredSync", "—"));
            list.Add(("L.Hardware.Adv.CmdQueue", queueText.Count > 0 ? string.Join(" / ", queueText) : "—"));
            list.Add(("L.Hardware.Adv.SvmCap", svmText.Count > 0 ? string.Join(", ", svmText) : "—"));
            list.Add(("L.Hardware.Adv.DpCap", Fp(Num(0x1032, 8))));
            list.Add(("L.Hardware.Adv.SpCap", Fp(Num(0x101B, 8))));
            list.Add(("L.Hardware.Adv.HalfFpCap", Fp(Num(0x1033, 8))));
            list.Add(("L.Hardware.Adv.AddressBits", Num(0x100D, 4)?.ToString() ?? "—"));
            // 0x4030 是该驱动的「首选设备内队列」大小（KB）。
            list.Add(("L.Hardware.Adv.PreferredQueue", Num(0x4030, 8) is { } pq && pq > 0 ? pq + " KB" : "—"));
            list.Add(("L.Hardware.Adv.GlobalCache", cacheText));
            list.Add(("L.Hardware.Adv.CacheLine", Num(0x101D, 4) is { } line ? line + " Bytes" : "—"));
            list.Add(("L.Hardware.Adv.ClGlobalAtomic", "0"));
            list.Add(("L.Hardware.Adv.ClLocalAtomic", "0"));
            list.Add(("L.Hardware.Adv.ClPlatformAtomic", "0"));
            list.Add(("L.Hardware.Adv.ClLocalMemory", localText));
            list.Add(("L.Hardware.Adv.ClMemoryAlignment", Bits(Num(0x1019, 4))));
            list.Add(("L.Hardware.Adv.ClPitchAlignment", Num(0x4046, 4) is { } pitch && pitch > 0 ? pitch + " pixels" : "—"));
            list.Add(("L.Hardware.Adv.ClLittleEndian", Yes(Num(0x1026, 4))));
            list.Add(("L.Hardware.Adv.ClErrorCorrection", Yes(Num(0x1024, 4))));
            list.Add(("L.Hardware.Adv.ClExecutionCap", execText));
            list.Add(("L.Hardware.Adv.ClUnifiedMemory", Yes(Num(0x1035, 4))));
            list.Add(("L.Hardware.Adv.ClImageSupport", Yes(Num(0x1016, 4))));
            list.Add(("L.Hardware.Adv.ClMaxEvents", Num(0x4031, 8)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxQueues", Num(0x4049, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxOnDeviceQueue", "—"));
            // GPU-Z 的「首选最大可变尺寸」显示与全局内存一致。
            list.Add(("L.Hardware.Adv.ClPreferredVarSize", MB(Num(0x101F, 8))));
            list.Add(("L.Hardware.Adv.ClMaxMemAlloc", MB(Num(0x1010, 8))));
            list.Add(("L.Hardware.Adv.ClMaxConstBuffer", MB(Num(0x1025, 8))));
            list.Add(("L.Hardware.Adv.ClMaxConstArgs", Num(0x1021, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxPipeArgs", Num(0x1054, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxPipeRes", Num(0x1055, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxPipePacket", MB(Num(0x1056, 4))));
            list.Add(("L.Hardware.Adv.ClMaxReadImage", Num(0x100E, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxWriteImage", Num(0x100F, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxRwImage", Num(0x104C, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxSamplers", Num(0x1018, 4)?.ToString() ?? "—"));
            list.Add(("L.Hardware.Adv.ClMaxWorkDims", Num(0x1003, 4)?.ToString() ?? "—"));
            string[] natives = ["CHAR", "SHORT", "INT", "LONG", "FLOAT", "DOUBLE", "HALF"];
            uint[] nativeIds = [0x1036, 0x1037, 0x1038, 0x1039, 0x103A, 0x103B, 0x103C];
            uint[] preferredIds = [0x1006, 0x1007, 0x1008, 0x1009, 0x100A, 0x100B, 0x103D];
            for (var index = 0; index < natives.Length; index++)
            {
                list.Add(("L.Hardware.Adv.ClNativeVector", natives[index] + " = " + (Num(nativeIds[index], 4)?.ToString() ?? "—")));
            }
            for (var index = 0; index < natives.Length; index++)
            {
                list.Add(("L.Hardware.Adv.ClPreferredVector", natives[index] + " = " + (Num(preferredIds[index], 4)?.ToString() ?? "—")));
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>用 D3D11 视频设备枚举解码配置（DXVA）。</summary>
    private static readonly Dictionary<int, List<VideoDecoder>> _decodersByAdapter = [];

    /// <summary>GPU-Z 解码配置 GUID 名称表（取自 GPU-Z 2.72 的 AMD/NVIDIA DXVA 导出）。</summary>
    private static readonly Dictionary<string, string> DecoderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["b8be4ccb-cf53-46ba-8d59-d6b8a6da5d2a"] = "AV1 Profile 0 (main)",
        ["84ad67f6-4c21-419a-9f0b-24f0578906c1"] = "Encode engine interface (AMD)",
        ["c58b9a06-7e89-11e1-bb00-70b34824019b"] = "Engine interface (AMD)",
        ["914c84a3-4078-4fa9-984c-e2f262cb5c9c"] = "Engine interface (NVIDIA)",
        ["32fcfe3f-de46-4a49-861b-ac71110649d5"] = "H.264 multiview",
        ["9901ccd3-ca12-4b7e-867a-e2223d9255c3"] = "H.264 multiview variable-length",
        ["f9aaccbb-c2b6-4cfc-8779-5707b1760552"] = "H.264 stereo high profile",
        ["d79be8da-0cf1-4c81-b82a-69a4e236f43d"] = "H.264 stereo high profile, mbs",
        ["1b81be68-a0c7-11d3-b984-00c04f2e73c5"] = "H.264 variable-length, no film grain",
        ["4245f676-2bbc-4166-a0bb-54e7b849c380"] = "H.264 variable-length, no film grain, Flash",
        ["107af0e0-ef1a-4d19-aba8-67a163073d13"] = "HEVC Main 10 profile",
        ["1a72925f-0c2c-4f15-96fb-b17d1473603f"] = "HEVC Main 12 profile",
        ["0dabeffa-4458-4602-bc03-0795659d617c"] = "HEVC Main 4:4:4 10 profile",
        ["9798634d-fe9d-48e5-b4da-dbec45b3df01"] = "HEVC Main 4:4:4 12 profile",
        ["4008018f-f537-4b36-98cf-61af8a2c1a33"] = "HEVC Main 4:4:4 profile",
        ["15df9b21-06c4-47f1-841e-a67c97d7f312"] = "HEVC Main 8 MultiView (NVIDIA)",
        ["5b11d51b-2f4c-4452-bcc3-09f2a1160cc0"] = "HEVC Main profile",
        ["d1c20509-ae7b-4e72-ae3b-49f88d58992f"] = "MJPEG variable-length (AMD)",
        ["33fcfe41-de46-4a49-861b-ac71110649d5"] = "MJPEG variable-length (NVIDIA)",
        ["6f3ec719-3735-42cc-8063-65cc3cb36616"] = "MPEG-1 variable-length, no D pictures",
        ["86695f12-340e-4f04-9fd3-9253dd327460"] = "MPEG-2 & MPEG-1 variable-length",
        ["ee27417f-5e28-4e65-beea-1d26b508adc9"] = "MPEG-2 variable-length",
        ["9947ec6f-689b-11dc-a320-0019dbbc4184"] = "MPEG-4 Part 2 bitstream (NVIDIA)",
        ["ed418a9f-010d-4eda-9ae3-9a65358d8d2e"] = "MPEG-4 Part 2 variable-length, Simple & Adv. Profile, no GMC",
        ["efd64d74-c9e8-41d7-a5e9-e9b0e39fa319"] = "MPEG-4 Part 2 variable-length, Simple Profile",
        ["6affd11e-1d96-42b1-a215-93a31f09a53d"] = "NVENC engine interface",
        ["8a1a1031-29bc-46d0-a007-e9b092ca6767"] = "Optical Flow engine interface",
        ["1b81bea3-a0c7-11d3-b984-00c04f2e73c5"] = "VC-1 variable-length",
        ["1b81bea4-a0c7-11d3-b984-00c04f2e73c5"] = "VC-1 variable-length 2010",
        ["463707f8-a1d0-4585-876d-83aa6d60b89e"] = "VP9 profile 0",
        ["a4c749ef-6ecf-48aa-8448-50a7a1165ff7"] = "VP9 profile 2 10-bit",
        ["dda19dc7-93b5-49f5-a9b3-2bda28a2ce6e"] = "VP9 profile 2 12-bit",
        ["00000000-0000-0000-0000-000000000000"] = "Unknown",
        ["2db154b6-dbb2-4079-a3ff-60d7a898a6ab"] = "Unknown",
        ["514a356c-7027-4aff-8a60-afd2c1f672f1"] = "Unknown",
        ["5ef7d40d-5b96-49e7-b419-23342094a4cf"] = "Unknown",
        ["65d1fa41-58af-453a-9cab-5d981156da9f"] = "Unknown",
        ["6719b6fb-5cad-4acb-b00a-f3bfdec38727"] = "Unknown",
        ["725ad240-786c-471e-ad3c-38f739936517"] = "Unknown",
        ["95664ff5-9e03-4c74-bb4f-9178d6035e58"] = "Unknown",
        ["c152ca8f-738c-461b-ad89-fc292cf8f162"] = "Unknown",
        ["c74a3fd0-d713-4581-a02e-8edfb112ace3"] = "Unknown",
        ["ca15d19a-2b48-43d6-979e-7a6e9c802ff8"] = "Unknown",
        ["ea72396a-67ec-4781-bede-56f498f04ef2"] = "Unknown",
    };
    /// <summary>按 GUID 取解码配置的显示名（未知则 Unknown）。</summary>
    public static string DecoderName(string guid) => DecoderNames.TryGetValue(guid, out var name) ? name : "Unknown";

    public static List<VideoDecoder> VideoDecoders(int adapterIndex = 0)
    {
        lock (_decodersByAdapter)
        {
            if (_decodersByAdapter.TryGetValue(adapterIndex, out var cached)) return cached;
        }
        var decoders = new List<VideoDecoder>();
        IntPtr adapterPtr = AdapterPointer(adapterIndex);
        IntPtr device = IntPtr.Zero;
        IntPtr videoDevice = IntPtr.Zero;
        try
        {
            // 逐个标志组合尝试：VIDEO_SUPPORT 在部分驱动上必须与 BGRA_SUPPORT 一起给。
            var lastError = 0;
            var levels = new uint[] { 0xB100, 0xB000, 0xA100, 0xA000 };
            var levelHandle = GCHandle.Alloc(levels, GCHandleType.Pinned);
            try
            {
                foreach (var flags in new uint[] { 0x820, 0x800, 0x20, 0 })
                {
                    lastError = D3D11CreateDevice(adapterPtr, adapterPtr == IntPtr.Zero ? 1u : 0u, IntPtr.Zero, flags,
                        levelHandle.AddrOfPinnedObject(), (uint)levels.Length, 7, out device, out _, out _);
                    if (lastError == 0 && device != IntPtr.Zero) break;
                }
            }
            finally
            {
                levelHandle.Free();
            }
            if (device == IntPtr.Zero)
            {
                LastVideoError = "D3D11 0x" + lastError.ToString("X8");
                return decoders;
            }
            // IID_ID3D11VideoDevice（取自 Windows SDK d3d11.h）。
            var iid = new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
            var query = Marshal.QueryInterface(device, ref iid, out videoDevice);
            if (query != 0 || videoDevice == IntPtr.Zero)
            {
                LastVideoError = "QI 0x" + query.ToString("X8");
                return decoders;
            }

            var vtbl = Marshal.ReadIntPtr(videoDevice);
            var getCount = Marshal.GetDelegateForFunctionPointer<VideoProfileCountDelegate>(Marshal.ReadIntPtr(vtbl, 11 * IntPtr.Size));
            var getProfile = Marshal.GetDelegateForFunctionPointer<VideoProfileDelegate>(Marshal.ReadIntPtr(vtbl, 12 * IntPtr.Size));
            var checkFormat = Marshal.GetDelegateForFunctionPointer<VideoFormatDelegate>(Marshal.ReadIntPtr(vtbl, 13 * IntPtr.Size));
            // ID3D11VideoDevice::GetVideoDecoderConfigCount 在 IUnknown(0-2) 之后第 12 个槽（索引 14）。
            var getConfigCount = Marshal.GetDelegateForFunctionPointer<VideoConfigCountDelegate>(Marshal.ReadIntPtr(vtbl, 14 * IntPtr.Size));

            // GPU-Z 的做法：不是枚举驱动给出的 profile，而是逐个已知 GUID 去问（这样能覆盖驱动不枚举的项）。
            var candidates = new List<Guid>();
            foreach (var key in DecoderNames.Keys) candidates.Add(Guid.Parse(key));
            var seen = new HashSet<Guid>(candidates);
            var count = getCount(videoDevice);
            for (uint index = 0; index < count && index < 32; index++)
            {
                var known = Guid.Empty;
                if (getProfile(videoDevice, index, ref known) == 0 && seen.Add(known)) candidates.Add(known);
            }

            foreach (var candidate in candidates)
            {
                var profile = candidate;
                var formats = new List<string>();
                foreach (var (format, label) in new[] { (103u, "NV12"), (87u, "YUY2"), (100u, "P010") })
                {
                    int supported = 0;
                    if (checkFormat(videoDevice, ref profile, format, out supported) == 0 && supported != 0)
                    {
                        formats.Add(label);
                    }
                }
                // 逐分辨率问一次解码配置：GPU-Z 的 480p/720p/1080p/4K/8K 就是这五个尺寸。
                var resolutions = new List<(string Label, uint Width, uint Height)>
                {
                    ("480p", 720, 480),
                    ("720p", 1280, 720),
                    ("1080p", 1920, 1080),
                    ("4K", 3840, 2160),
                    ("8K", 7680, 4320),
                };
                var matrix = new List<bool>();
                foreach (var (_, width, height) in resolutions)
                {
                    var desc = new VideoDecoderDesc { Guid = profile, SampleWidth = width, SampleHeight = height, OutputFormat = 103 };
                    uint configCount = 0;
                    matrix.Add(getConfigCount(videoDevice, ref desc, out configCount) == 0 && configCount > 0);
                }
                // GPU-Z 只列出「有任何一项为 Yes」的配置，且名称排序：已知名称在前按字母序，Unknown 最后按 GUID。
                if (!matrix.Any(value => value) && formats.Count == 0) continue;
                var name = DecoderName(profile.ToString("D"));
                decoders.Add(new VideoDecoder(name + "\t" + profile.ToString("D").ToLowerInvariant(), formats.Count > 0, formats, matrix));
            }

            decoders = decoders
                .OrderBy(decoder => decoder.Guid.StartsWith("Unknown\t", StringComparison.Ordinal) ? 1 : 0)
                .ThenBy(decoder => decoder.Guid, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            // 视频设备不可用时保持空列表。
        }
        finally
        {
            if (videoDevice != IntPtr.Zero) Marshal.Release(videoDevice);
            if (device != IntPtr.Zero) Marshal.Release(device);
            if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr);
        }
        lock (_decodersByAdapter) _decodersByAdapter[adapterIndex] = decoders;
        return decoders;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoDecoderDesc
    {
        public Guid Guid;
        public uint SampleWidth;
        public uint SampleHeight;
        public uint OutputFormat;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VideoConfigCountDelegate(IntPtr self, ref VideoDecoderDesc desc, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint VideoProfileCountDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VideoProfileDelegate(IntPtr self, uint index, ref Guid profile);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VideoFormatDelegate(IntPtr self, ref Guid profile, uint format, out int supported);

    [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice")]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);

    [DllImport("OpenCL.dll", EntryPoint = "clGetPlatformIDs")]
    private static extern int clGetPlatformIDs(uint entries, out IntPtr platforms, out uint count);

    [DllImport("OpenCL.dll", EntryPoint = "clGetDeviceIDs")]
    private static extern int clGetDeviceIDs(IntPtr platform, uint type, uint entries, out IntPtr devices, out uint count);

    [DllImport("OpenCL.dll", EntryPoint = "clGetDeviceIDs")]
    private static extern int clGetDeviceIDsMany(IntPtr platform, uint type, uint entries, [Out] IntPtr[] devices, out uint count);

    [DllImport("OpenCL.dll", EntryPoint = "clGetPlatformIDs")]
    private static extern int clGetPlatformIDsMany(uint entries, [Out] IntPtr[] platforms, out uint count);

    [DllImport("OpenCL.dll", EntryPoint = "clGetDeviceInfo")]
    private static extern int clGetDeviceInfo(IntPtr device, uint name, UIntPtr size, IntPtr value, ref UIntPtr sizeRet);

    [DllImport("OpenCL.dll", EntryPoint = "clGetPlatformInfo")]
    private static extern int clGetPlatformInfo(IntPtr platform, uint name, UIntPtr size, IntPtr value, ref UIntPtr sizeRet);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDeviceCapsDelegate(IntPtr self, uint adapter, uint deviceType, IntPtr caps);

    [DllImport("d3d9.dll", EntryPoint = "Direct3DCreate9")]
    private static extern IntPtr Direct3DCreate9(uint sdkVersion);

    [DllImport("d3d10.dll", EntryPoint = "D3D10CreateDevice")]
    private static extern int D3D10CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags, uint sdkVersion, out IntPtr device);

    [DllImport("dxgi.dll", EntryPoint = "CreateDXGIFactory1")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    // COM 接口必须按真实 vtable 顺序声明全部前置方法，否则后面的槽位会错位。
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr window, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr window);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint index, out IntPtr adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
        [PreserveSig] int GetDesc(out IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid name, out long umdVersion);
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }

    public static string? D3D11Level(int adapterIndex = 0)
    {
        IntPtr adapterPtr = AdapterPointer(adapterIndex);
        try
        {
            var levels = new uint[] { 0xB100 /* 11_1 */, 0xB000 /* 11_0 */, 0xA100 /* 10_1 */, 0xA000 /* 10_0 */ };
            var handle = GCHandle.Alloc(levels, GCHandleType.Pinned);
            try
            {
                var hr = D3D11CreateDevice(adapterPtr, adapterPtr == IntPtr.Zero ? 1u : 0u, IntPtr.Zero, 0x20,
                    handle.AddrOfPinnedObject(), (uint)levels.Length, 7, out var device, out var level, out var context);
                if (context != IntPtr.Zero) Marshal.Release(context);
                if (device != IntPtr.Zero) Marshal.Release(device);
                if (hr != 0) return null;
                return level switch
                {
                    0xB100 => "11.1",
                    0xB000 => "11.0",
                    0xA100 => "10.1",
                    0xA000 => "10.0",
                    _ => null,
                };
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr);
        }
    }

    public static string? D3D12Level()
    {
        try
        {
            var iid = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
            foreach (var (level, label) in new[] { (0xC100u, "12.1"), (0xC000u, "12.0"), (0xB100u, "11.1") })
            {
                var hr = D3D12CreateDevice(IntPtr.Zero, level, ref iid, out var device);
                if (device != IntPtr.Zero) Marshal.Release(device);
                if (hr == 0 && level >= 0xC000u) return label;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>GPU-Z「DirectX 11」页用到的能力：线程/双精度/11.1 选项 14 项 + 架构。</summary>
    public sealed record D3D11Features(bool ConcurrentCreates, bool CommandLists, bool DoublePrecision,
        bool FeatureLevel11_1, bool TileBased, IReadOnlyList<bool> Options,
        // 11.1 / 11.2 / 11.3 / 11.4 / 11.5 的附加查询
        bool MinMaxFiltering, bool ClearViewDepth, bool MapOnDefaultBuffers, int TiledTier,
        bool PsStencilRef, bool TypedUavExtra, bool Rovs, int ConservativeTier,
        bool MapOnDefaultTextures, bool StandardSwizzle, bool UnifiedMemory,
        bool VpRtWithoutGs, int SharedResourceTier, bool MarkerSupport,
        bool MinPrecision16, bool AllStagesMinPrecision16);

    private static readonly Dictionary<int, D3D11Features?> _d3d11Features = [];

    public static D3D11Features? D3D11(int adapterIndex = 0)
    {
        lock (_d3d11Features)
        {
            if (_d3d11Features.TryGetValue(adapterIndex, out var cached)) return cached;
        }
        D3D11Features? result = null;
        IntPtr adapterPtr = AdapterPointer(adapterIndex);
        IntPtr device = IntPtr.Zero;
        try
        {
            var levels = new uint[] { 0xB100, 0xB000, 0xA100, 0xA000 };
            var handle = GCHandle.Alloc(levels, GCHandleType.Pinned);
            uint level;
            try
            {
                var hr = D3D11CreateDevice(adapterPtr, adapterPtr == IntPtr.Zero ? 1u : 0u, IntPtr.Zero, 0x20,
                    handle.AddrOfPinnedObject(), (uint)levels.Length, 7, out device, out level, out var context);
                if (context != IntPtr.Zero) Marshal.Release(context);
                if (hr != 0 || device == IntPtr.Zero) return null;
            }
            finally
            {
                handle.Free();
            }

            var vtbl = Marshal.ReadIntPtr(device);
            var check = Marshal.GetDelegateForFunctionPointer<CheckFeatureSupportDelegate>(Marshal.ReadIntPtr(vtbl, 33 * IntPtr.Size));

            bool Query(int feature, int bytes, out byte[] data)
            {
                data = new byte[bytes];
                var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    return check(device, feature, pinned.AddrOfPinnedObject(), (uint)bytes) == 0;
                }
                finally
                {
                    pinned.Free();
                }
            }

            var concurrentCreates = false;
            var commandLists = false;
            if (Query(0, 8, out var threading))
            {
                concurrentCreates = BitConverter.ToInt32(threading, 0) != 0;
                commandLists = BitConverter.ToInt32(threading, 4) != 0;
            }

            var doublePrecision = Query(1, 4, out var doubles) && BitConverter.ToInt32(doubles, 0) != 0;

            var options = new List<bool>(14);
            if (Query(5, 56, out var optionsRaw))
            {
                for (var index = 0; index < 14; index++) options.Add(BitConverter.ToInt32(optionsRaw, index * 4) != 0);
            }
            else
            {
                for (var index = 0; index < 14; index++) options.Add(false);
            }

            var tileBased = Query(6, 4, out var architecture) && BitConverter.ToInt32(architecture, 0) != 0;

            // D3D11_FEATURE_* 枚举值来自 SDK：SHADER_MIN_PRECISION=8、OPTIONS1=10、MARKER=12、OPTIONS2=14、OPTIONS3=15、OPTIONS5=19。
            var minPrecision16 = false;
            var allStages16 = false;
            if (Query(8, 8, out var precision))
            {
                minPrecision16 = (BitConverter.ToUInt32(precision, 0) & 0x2) != 0;
                allStages16 = (BitConverter.ToUInt32(precision, 4) & 0x2) != 0;
            }

            var marker = Query(12, 4, out var markerRaw) && BitConverter.ToInt32(markerRaw, 0) != 0;

            var minMax = false;
            var clearDepth = false;
            var mapBuffers = false;
            var tiledTier = 0;
            if (Query(10, 16, out var options1))
            {
                tiledTier = BitConverter.ToInt32(options1, 0);
                minMax = BitConverter.ToInt32(options1, 4) != 0;
                clearDepth = BitConverter.ToInt32(options1, 8) != 0;
                mapBuffers = BitConverter.ToInt32(options1, 12) != 0;
            }

            var psStencil = false;
            var typedUav = false;
            var rovs = false;
            var conservative = 0;
            var mapTextures = false;
            var swizzle = false;
            var unified = false;
            var tiledTier2 = 0;
            if (Query(14, 32, out var options2))
            {
                psStencil = BitConverter.ToInt32(options2, 0) != 0;
                typedUav = BitConverter.ToInt32(options2, 4) != 0;
                rovs = BitConverter.ToInt32(options2, 8) != 0;
                conservative = BitConverter.ToInt32(options2, 12);
                tiledTier2 = BitConverter.ToInt32(options2, 16);
                mapTextures = BitConverter.ToInt32(options2, 20) != 0;
                swizzle = BitConverter.ToInt32(options2, 24) != 0;
                unified = BitConverter.ToInt32(options2, 28) != 0;
            }

            var vpRt = Query(15, 4, out var options3) && BitConverter.ToInt32(options3, 0) != 0;
            var sharedTier = Query(19, 4, out var options5) ? BitConverter.ToInt32(options5, 0) : 0;

            result = new D3D11Features(concurrentCreates, commandLists, doublePrecision,
                level == 0xB100, tileBased, options,
                minMax, clearDepth, mapBuffers, TiledTier: Math.Max(tiledTier, tiledTier2),
                psStencil, typedUav, rovs, conservative, mapTextures, swizzle, unified,
                vpRt, sharedTier, marker, minPrecision16, allStages16);
        }
        catch
        {
            result = null;
        }
        finally
        {
            if (device != IntPtr.Zero) Marshal.Release(device);
            if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr);
        }
        lock (_d3d11Features) _d3d11Features[adapterIndex] = result;
        return result;
    }

    /// <summary>GPU-Z「DirectX 12」页用到的能力：架构、着色器模型、GPU VA、光追/VRS/Mesh、着色器缓存。</summary>
    public sealed record D3D12Features(bool TileBased, bool Uma, bool CacheCoherentUma, bool IsolatedMmu,
        uint MaxVaResource, uint MaxVaProcess, string ShaderModel, int RaytracingTier,
        int VrsTier, bool AdditionalShadingRates, bool PerPrimitiveVrs, uint VrsTileSize, int MeshShaderTier,
        bool CacheInMemory, bool CacheOnDisk, bool SinglePso, bool PipelineLibrary,
        // D3D12_FEATURE_DATA_D3D12_OPTIONS 及 OPTIONS1..7 的其余字段（对应 GPU-Z 的 Capabilities 段）
        bool DoublePrecisionOps, bool OutputMergerLogicOp, uint MinPrecision, int TiledResourcesTier,
        int ResourceBindingTier, bool PsStencilRef, bool TypedUav, bool Rovs, int ConservativeTier,
        bool StandardSwizzle64, int CrossNodeTier, bool CrossAdapterRowMajor, bool VpRtNoGs, int HeapTier,
        bool WaveOps, uint WaveLaneMin, uint WaveLaneMax, uint TotalLanes, bool ExpandedStates, bool Int64Ops,
        bool DepthBounds, int ProgrammableSampleTier,
        bool CopyQueueTimestamps, bool CastFullyTyped, int ViewInstancingTier, bool Barycentrics,
        bool Msaa64Kb, int SharedResourceCompatTier, bool Native16Bit,
        bool SrvOnlyTier3, int RenderPassesTier, bool BackgroundProcessing, int SamplerFeedbackTier);

    private static readonly Dictionary<int, D3D12Features?> _d3d12Features = [];

    public static D3D12Features? D3D12(int adapterIndex = 0)
    {
        lock (_d3d12Features)
        {
            if (_d3d12Features.TryGetValue(adapterIndex, out var cached)) return cached;
        }
        D3D12Features? result = null;
        IntPtr adapterPtr = AdapterPointer(adapterIndex);
        IntPtr device = IntPtr.Zero;
        try
        {
            var iid = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");
            foreach (var level in new uint[] { 0xC100, 0xC000 })
            {
                var create = D3D12CreateDevice(adapterPtr, level, ref iid, out device);
                if (create == 0 && device != IntPtr.Zero) break;
                device = IntPtr.Zero;
            }
            if (device == IntPtr.Zero) return null;

            var vtbl = Marshal.ReadIntPtr(device);
            // ID3D12Device::CheckFeatureSupport：IUnknown(0-2) + ID3D12Object(3-6) + 6 个创建方法后才到它 = 索引 13。
            var check = Marshal.GetDelegateForFunctionPointer<CheckFeatureSupportDelegate>(Marshal.ReadIntPtr(vtbl, 13 * IntPtr.Size));
            byte[] Query(int feature, int bytes)
            {
                var data = new byte[Math.Max(bytes, 4)];
                var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    return check(device, feature, pinned.AddrOfPinnedObject(), (uint)bytes) == 0 ? data : [];
                }
                finally
                {
                    pinned.Free();
                }
            }

            var architecture = Query(1, 16);
            var tileBased = architecture.Length > 0 && BitConverter.ToInt32(architecture, 4) != 0;
            var uma = architecture.Length > 0 && BitConverter.ToInt32(architecture, 8) != 0;
            var ccUma = architecture.Length > 0 && BitConverter.ToInt32(architecture, 12) != 0;

            // ARCHITECTURE1 才有 IsolatedMMU（NodeIndex + 4 个 BOOL）。
            var architecture1 = Query(16, 20);
            var isolatedMmu = architecture1.Length > 0 && BitConverter.ToInt32(architecture1, 16) != 0;

            var va = Query(6, 8);
            var maxVaResource = va.Length > 0 ? BitConverter.ToUInt32(va, 0) : 0u;
            var maxVaProcess = va.Length > 0 ? BitConverter.ToUInt32(va, 4) : 0u;

            // SHADER_MODEL 要求把「请求的最高模型」先写进缓冲区，驱动返回不超过它的值。
            var model = new byte[4];
            BitConverter.TryWriteBytes(model, 0x67u);
            var modelPinned = GCHandle.Alloc(model, GCHandleType.Pinned);
            try
            {
                modelPinned.Free();
            }
            catch
            {
            }
            var modelOk = false;
            var pinnedModel = GCHandle.Alloc(model, GCHandleType.Pinned);
            try
            {
                modelOk = check(device, 7, pinnedModel.AddrOfPinnedObject(), 4) == 0;
            }
            finally
            {
                pinnedModel.Free();
            }
            var shaderModel = modelOk ? ShaderModelName(BitConverter.ToUInt32(model, 0)) : "—";

            var options5 = Query(27, 12);
            var raytracing = options5.Length > 0 ? BitConverter.ToInt32(options5, 8) : -1;

            var options6 = Query(30, 20);
            var vrs = options6.Length > 0 ? BitConverter.ToInt32(options6, 8) : -1;
            var additionalRates = options6.Length > 0 && BitConverter.ToInt32(options6, 0) != 0;
            var perPrimitive = options6.Length > 0 && BitConverter.ToInt32(options6, 4) != 0;
            var vrsTile = options6.Length > 0 ? BitConverter.ToUInt32(options6, 12) : 0u;

            var options7 = Query(32, 8);
            var meshTier = options7.Length > 0 ? BitConverter.ToInt32(options7, 0) : -1;

            var cache = Query(19, 4);
            var cacheFlags = cache.Length > 0 ? BitConverter.ToUInt32(cache, 0) : 0u;
            var cacheInMemory = (cacheFlags & 0x1) != 0 || (cacheFlags & 0x4) != 0;
            var cacheOnDisk = (cacheFlags & 0x2) != 0 || (cacheFlags & 0x8) != 0;

            // ID3D12Device1 / ID3D12Device2 是否存在，用来判断 Single PSO 与 Pipeline Library。
            var device1 = new Guid("77acce80-638e-4e65-8895-c1f23386863e");
            var device2 = new Guid("30baa41e-b15b-475c-a0bb-1af5c5b64328");
            var has1 = Marshal.QueryInterface(device, ref device1, out var p1) == 0 && p1 != IntPtr.Zero;
            if (p1 != IntPtr.Zero) Marshal.Release(p1);
            var has2 = Marshal.QueryInterface(device, ref device2, out var p2) == 0 && p2 != IntPtr.Zero;
            if (p2 != IntPtr.Zero) Marshal.Release(p2);

            // D3D12_FEATURE_DATA_D3D12_OPTIONS：15 个字段，顺序照 SDK。
            var baseOptions = Query(0, 60);
            var doublePrecision = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 0) != 0;
            var logicOp = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 4) != 0;
            var minPrecision = baseOptions.Length > 0 ? BitConverter.ToUInt32(baseOptions, 8) : 0u;
            var tiledResources = baseOptions.Length > 0 ? BitConverter.ToInt32(baseOptions, 12) : -1;
            var bindingTier = baseOptions.Length > 0 ? BitConverter.ToInt32(baseOptions, 16) : -1;
            var psStencil = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 20) != 0;
            var typedUav = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 24) != 0;
            var rovs = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 28) != 0;
            var conservative = baseOptions.Length > 0 ? BitConverter.ToInt32(baseOptions, 32) : -1;
            var swizzle64 = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 40) != 0;
            var crossNode = baseOptions.Length > 0 ? BitConverter.ToInt32(baseOptions, 44) : -1;
            var crossAdapter = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 48) != 0;
            var vpRt = baseOptions.Length > 0 && BitConverter.ToInt32(baseOptions, 52) != 0;
            var heapTier = baseOptions.Length > 0 ? BitConverter.ToInt32(baseOptions, 56) : -1;

            // D3D12_FEATURE_D3D12_OPTIONS1 = 8：WaveOps/lane 数/扩展状态/Int64（6 个 4 字节字段）。
            var options1Raw = Query(8, 24);
            var waveOps = options1Raw.Length > 0 && BitConverter.ToInt32(options1Raw, 0) != 0;
            var laneMin = options1Raw.Length > 0 ? BitConverter.ToUInt32(options1Raw, 4) : 0u;
            var laneMax = options1Raw.Length > 0 ? BitConverter.ToUInt32(options1Raw, 8) : 0u;
            var totalLanes = options1Raw.Length > 0 ? BitConverter.ToUInt32(options1Raw, 12) : 0u;
            var expandedStates = options1Raw.Length > 0 && BitConverter.ToInt32(options1Raw, 16) != 0;
            var int64Ops = options1Raw.Length > 0 && BitConverter.ToInt32(options1Raw, 20) != 0;

            var options2Raw = Query(18, 8);
            var depthBounds = options2Raw.Length > 0 && BitConverter.ToInt32(options2Raw, 0) != 0;
            var samplePositions = options2Raw.Length > 0 ? BitConverter.ToInt32(options2Raw, 4) : -1;

            var options3Raw = Query(21, 20);
            var copyTimestamps = options3Raw.Length > 0 && BitConverter.ToInt32(options3Raw, 0) != 0;
            var castTyped = options3Raw.Length > 0 && BitConverter.ToInt32(options3Raw, 4) != 0;
            var viewInstancing = options3Raw.Length > 0 ? BitConverter.ToInt32(options3Raw, 12) : -1;
            var barycentrics = options3Raw.Length > 0 && BitConverter.ToInt32(options3Raw, 16) != 0;

            var options4Raw = Query(23, 12);
            var msaa64 = options4Raw.Length > 0 && BitConverter.ToInt32(options4Raw, 0) != 0;
            var sharedCompat = options4Raw.Length > 0 ? BitConverter.ToInt32(options4Raw, 4) : -1;
            var native16 = options4Raw.Length > 0 && BitConverter.ToInt32(options4Raw, 8) != 0;

            var srvOnlyTier3 = options5.Length > 0 && BitConverter.ToInt32(options5, 0) != 0;
            var renderPasses = options5.Length > 0 ? BitConverter.ToInt32(options5, 4) : -1;
            var background = options6.Length > 0 && BitConverter.ToInt32(options6, 16) != 0;
            var samplerFeedback = options7.Length >= 8 ? BitConverter.ToInt32(options7, 4) : -1;

            result = new D3D12Features(tileBased, uma, ccUma, isolatedMmu, maxVaResource, maxVaProcess,
                shaderModel, raytracing, vrs, additionalRates, perPrimitive, vrsTile, meshTier,
                cacheInMemory, cacheOnDisk, has1, has2,
                doublePrecision, logicOp, minPrecision, tiledResources, bindingTier, psStencil, typedUav, rovs,
                conservative, swizzle64, crossNode, crossAdapter, vpRt, heapTier,
                waveOps, laneMin, laneMax, totalLanes, expandedStates, int64Ops,
                depthBounds, samplePositions, copyTimestamps, castTyped, viewInstancing, barycentrics,
                msaa64, sharedCompat, native16, srvOnlyTier3, renderPasses, background, samplerFeedback);
        }
        catch
        {
            result = null;
        }
        finally
        {
            if (device != IntPtr.Zero) Marshal.Release(device);
            if (adapterPtr != IntPtr.Zero) Marshal.Release(adapterPtr);
        }
        lock (_d3d12Features) _d3d12Features[adapterIndex] = result;
        return result;
    }

    private static string ShaderModelName(uint value) => value switch
    {
        0x60 => "6.0",
        0x61 => "6.1",
        0x62 => "6.2",
        0x63 => "6.3",
        0x64 => "6.4",
        0x65 => "6.5",
        0x66 => "6.6",
        0x67 => "6.7",
        0x68 => "6.8",
        0x69 => "6.9",
        _ => "—",
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterIdentifierDelegate(IntPtr self, uint adapter, uint flags, IntPtr identifier);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckFeatureSupportDelegate(IntPtr self, int feature, IntPtr data, uint size);

    [DllImport("d3d12.dll", EntryPoint = "D3D12CreateDevice")]
    private static extern int D3D12CreateDevice(IntPtr adapter, uint minimumFeatureLevel, ref Guid riid, out IntPtr device);

    // ---------------- Vulkan（按物理设备取，全部来自 vulkan-1.dll） ----------------

    public sealed record VulkanDevice(
        string Name,
        uint ApiVersion,
        uint DriverVersion,
        uint DeviceType,
        bool SparseSingleSample2D,
        bool SparseMultiSample2D,
        bool Sparse3DStandard,
        bool SparseResidencyAlignedMip,
        bool SparseResidencyNonResidentStrict,
        IReadOnlyList<(long Size, uint Flags)> MemoryTypes,
        IReadOnlyList<(uint Flags, uint QueueCount, uint TimestampBits, uint GranularityW, uint GranularityH, uint GranularityD)> Queues,
        IReadOnlyList<(string Name, bool Value)> Features,
        IReadOnlyList<(string Name, uint Version)> InstanceExtensions,
        IReadOnlyList<(string Name, uint Version)> DeviceExtensions);

    private static readonly Dictionary<int, VulkanDevice?> VulkanCache = [];

    public static VulkanDevice? Vulkan(int adapterIndex = 0)
    {
        lock (VulkanCache)
        {
            if (VulkanCache.TryGetValue(adapterIndex, out var cached)) return cached;
        }

        VulkanDevice? picked = null;
        try
        {
            var devices = VulkanDevices();
            if (devices.Count > 0)
            {
                var adapterName = AdapterAt(adapterIndex)?.Name ?? string.Empty;
                picked = devices.FirstOrDefault(device =>
                             !string.IsNullOrEmpty(adapterName) &&
                             (device.Name.Contains(adapterName, StringComparison.OrdinalIgnoreCase) ||
                              adapterName.Contains(device.Name.Split('(')[0].Trim(), StringComparison.OrdinalIgnoreCase)))
                         ?? devices.FirstOrDefault(device => adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                             ? device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                             : !device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                         ?? devices[0];
            }
        }
        catch
        {
            picked = null;
        }

        lock (VulkanCache) VulkanCache[adapterIndex] = picked;
        return picked;
    }

    private static List<VulkanDevice> VulkanDevices()
    {
        var list = new List<VulkanDevice>();
        var library = LoadLibraryNative("vulkan-1.dll");
        if (library == IntPtr.Zero) return list;
        try
        {
            var createProc = GetProcAddressNative(library, "vkCreateInstance");
            var destroyProc = GetProcAddressNative(library, "vkDestroyInstance");
            var devicesProc = GetProcAddressNative(library, "vkEnumeratePhysicalDevices");
            var propertiesProc = GetProcAddressNative(library, "vkGetPhysicalDeviceProperties");
            var memoryProc = GetProcAddressNative(library, "vkGetPhysicalDeviceMemoryProperties");
            if (createProc == IntPtr.Zero || devicesProc == IntPtr.Zero || propertiesProc == IntPtr.Zero || memoryProc == IntPtr.Zero)
            {
                return list;
            }

            uint loaderVersion = 0x00400000;
            var versionProc = GetProcAddressNative(library, "vkEnumerateInstanceVersion");
            if (versionProc != IntPtr.Zero)
            {
                var enumerateVersion = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceVersionDelegate>(versionProc);
                enumerateVersion(out loaderVersion);
            }

            var create = Marshal.GetDelegateForFunctionPointer<VkCreateInstanceDelegate>(createProc);
            var destroy = destroyProc == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<VkDestroyInstanceDelegate>(destroyProc);
            var enumerateDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesDelegate>(devicesProc);
            var getProperties = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesDelegate>(propertiesProc);
            var getMemory = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDeviceMemoryPropertiesDelegate>(memoryProc);

            // VkApplicationInfo (32 字节) + VkInstanceCreateInfo (64 字节)，全部按原始字节写。
            var appInfo = new byte[32];
            BitConverter.TryWriteBytes(appInfo.AsSpan(4), 0L);              // pApplicationName = null
            BitConverter.TryWriteBytes(appInfo.AsSpan(12), 1u);             // applicationVersion
            BitConverter.TryWriteBytes(appInfo.AsSpan(16), 0L);             // pEngineName = null
            BitConverter.TryWriteBytes(appInfo.AsSpan(24), loaderVersion);  // apiVersion
            var createInfo = new byte[64];
            BitConverter.TryWriteBytes(createInfo.AsSpan(0), 1u);           // sType = INSTANCE_CREATE_INFO
            BitConverter.TryWriteBytes(createInfo.AsSpan(16), 0u);          // flags

            var appHandle = GCHandle.Alloc(appInfo, GCHandleType.Pinned);
            var createHandle = GCHandle.Alloc(createInfo, GCHandleType.Pinned);
            var instance = IntPtr.Zero;
            try
            {
                BitConverter.TryWriteBytes(createInfo.AsSpan(24), appHandle.AddrOfPinnedObject().ToInt64()); // pApplicationInfo
                create(createHandle.AddrOfPinnedObject(), IntPtr.Zero, out instance);
            }
            finally
            {
                appHandle.Free();
                createHandle.Free();
            }

            if (instance == IntPtr.Zero) return list;
            try
            {
                uint count = 0;
                if (enumerateDevices(instance, ref count, IntPtr.Zero) != 0 || count == 0) return list;
                count = Math.Min(count, 8);
                var handles = new IntPtr[count];
                var handlePin = GCHandle.Alloc(handles, GCHandleType.Pinned);
                try
                {
                    if (enumerateDevices(instance, ref count, handlePin.AddrOfPinnedObject()) != 0) return list;
                }
                finally
                {
                    handlePin.Free();
                }

                foreach (var physical in handles)
                {
                    if (physical == IntPtr.Zero) continue;
                    var properties = new byte[824];
                    var propertiesPin = GCHandle.Alloc(properties, GCHandleType.Pinned);
                    try
                    {
                        getProperties(physical, propertiesPin.AddrOfPinnedObject());
                    }
                    finally
                    {
                        propertiesPin.Free();
                    }

                    var nameBytes = new byte[256];
                    Array.Copy(properties, 20, nameBytes, 0, 256);
                    var name = System.Text.Encoding.UTF8.GetString(nameBytes).TrimEnd((char)0).Trim();
                    var sparseOffset = 796;
                    bool SparseFlag(int offset) => BitConverter.ToUInt32(properties, sparseOffset + offset) != 0;

                    var memory = new byte[1096];
                    var memoryPin = GCHandle.Alloc(memory, GCHandleType.Pinned);
                    try
                    {
                        getMemory(physical, memoryPin.AddrOfPinnedObject());
                    }
                    finally
                    {
                        memoryPin.Free();
                    }

                    // VkPhysicalDeviceMemoryProperties：memoryTypeCount(4) + memoryTypes[32]*8 = 260 起是 heapCount，heaps 从 264 起每项 16 字节。
                    var heapCount = (int)BitConverter.ToUInt32(memory, 260);
                    // memoryTypes 在偏移 4 起（每项 8 字节：propertyFlags + heapIndex）。
                    var memoryTypes = new List<(long, uint)>();
                    var typeCount = (int)BitConverter.ToUInt32(memory, 0);
                    for (var index = 0; index < Math.Min(typeCount, 32); index++)
                    {
                        var offset = 4 + index * 8;
                        var flags = BitConverter.ToUInt32(memory, offset);
                        var heapIndex = (int)BitConverter.ToUInt32(memory, offset + 4);
                        var size = heapIndex >= 0 && heapIndex < heapCount ? BitConverter.ToInt64(memory, 264 + heapIndex * 16) : 0;
                        memoryTypes.Add((size, flags));
                    }

                    list.Add(new VulkanDevice(
                        name,
                        BitConverter.ToUInt32(properties, 0),
                        BitConverter.ToUInt32(properties, 4),
                        BitConverter.ToUInt32(properties, 12),
                        SparseFlag(0), SparseFlag(4), SparseFlag(8), SparseFlag(12), SparseFlag(16),
                        memoryTypes,
                        ReadQueueFamilies(library, physical),
                        ReadFeatures(library, physical),
                        ReadInstanceExtensions(library),
                        ReadDeviceExtensions(library, physical)));
                }
            }
            finally
            {
                destroy?.Invoke(instance, IntPtr.Zero);
            }
        }
        catch
        {
            return list;
        }
        finally
        {
            FreeLibraryNative(library);
        }

        return list;
    }


    private static List<(uint Flags, uint QueueCount, uint TimestampBits, uint GranularityW, uint GranularityH, uint GranularityD)> ReadQueueFamilies(IntPtr library, IntPtr physical)
    {
        var result = new List<(uint, uint, uint, uint, uint, uint)>();
        try
        {
            var proc = GetProcAddressNative(library, "vkGetPhysicalDeviceQueueFamilyProperties");
            if (proc == IntPtr.Zero) return result;
            var get = Marshal.GetDelegateForFunctionPointer<VkGetQueueFamilyPropertiesDelegate>(proc);
            uint count = 0;
            get(physical, ref count, IntPtr.Zero);
            if (count == 0) return result;
            count = Math.Min(count, 16);
            var buffer = new byte[count * 24];
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                get(physical, ref count, pin.AddrOfPinnedObject());
            }
            finally
            {
                pin.Free();
            }
            for (var index = 0; index < count; index++)
            {
                var offset = index * 24;
                result.Add((BitConverter.ToUInt32(buffer, offset),
                    BitConverter.ToUInt32(buffer, offset + 4),
                    BitConverter.ToUInt32(buffer, offset + 8),
                    BitConverter.ToUInt32(buffer, offset + 12),
                    BitConverter.ToUInt32(buffer, offset + 16),
                    BitConverter.ToUInt32(buffer, offset + 20)));
            }
        }
        catch
        {
        }
        return result;
    }

    private static readonly string[] VulkanFeatureNames =
    [
        "robustBufferAccess", "fullDrawIndexUint32", "imageCubeArray", "independentBlend", "geometryShader",
        "tessellationShader", "sampleRateShading", "dualSrcBlend", "logicOp", "multiDrawIndirect",
        "drawIndirectFirstInstance", "depthClamp", "depthBiasClamp", "fillModeNonSolid", "depthBounds",
        "wideLines", "largePoints", "alphaToOne", "multiViewport", "samplerAnisotropy",
        "textureCompressionETC2", "textureCompressionASTC_LDR", "textureCompressionBC", "occlusionQueryPrecise",
        "pipelineStatisticsQuery", "vertexPipelineStoresAndAtomics", "fragmentStoresAndAtomics",
        "shaderTessellationAndGeometryPointSize", "shaderImageGatherExtended", "shaderStorageImageExtendedFormats",
        "shaderStorageImageMultisample", "shaderStorageImageReadWithoutFormat", "shaderStorageImageWriteWithoutFormat",
        "shaderUniformBufferArrayDynamicIndexing", "shaderSampledImageArrayDynamicIndexing",
        "shaderStorageBufferArrayDynamicIndexing", "shaderStorageImageArrayDynamicIndexing", "shaderClipDistance",
        "shaderCullDistance", "shaderFloat64", "shaderInt64", "shaderInt16", "shaderResourceResidency",
        "shaderResourceMinLod", "sparseBinding", "sparseResidencyBuffer", "sparseResidencyImage2D",
        "sparseResidencyImage3D", "sparseResidency2Samples", "sparseResidency4Samples", "sparseResidency8Samples",
        "sparseResidency16Samples", "sparseResidencyAliased", "variableMultisampleRate", "inheritedQueries",
    ];

    private static List<(string, bool)> ReadFeatures(IntPtr library, IntPtr physical)
    {
        var result = new List<(string, bool)>();
        try
        {
            var proc = GetProcAddressNative(library, "vkGetPhysicalDeviceFeatures");
            if (proc == IntPtr.Zero) return result;
            var get = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDeviceFeaturesDelegate>(proc);
            var buffer = new byte[VulkanFeatureNames.Length * 4];
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                get(physical, pin.AddrOfPinnedObject());
            }
            finally
            {
                pin.Free();
            }
            for (var index = 0; index < VulkanFeatureNames.Length; index++)
            {
                result.Add((VulkanFeatureNames[index], BitConverter.ToUInt32(buffer, index * 4) != 0));
            }
        }
        catch
        {
        }
        return result;
    }

    private static List<(string, uint)> ReadInstanceExtensions(IntPtr library)
    {
        var result = new List<(string, uint)>();
        try
        {
            var proc = GetProcAddressNative(library, "vkEnumerateInstanceExtensionProperties");
            if (proc == IntPtr.Zero) return result;
            var enumerate = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceExtensionsDelegate>(proc);
            uint count = 0;
            if (enumerate(IntPtr.Zero, ref count, IntPtr.Zero) != 0 || count == 0) return result;
            count = Math.Min(count, 128);
            var buffer = new byte[count * 260];
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                if (enumerate(IntPtr.Zero, ref count, pin.AddrOfPinnedObject()) != 0) return result;
            }
            finally
            {
                pin.Free();
            }
            for (var index = 0; index < count; index++)
            {
                var offset = index * 260;
                var nameBytes = new byte[256];
                Array.Copy(buffer, offset, nameBytes, 0, 256);
                result.Add((System.Text.Encoding.UTF8.GetString(nameBytes).TrimEnd((char)0), BitConverter.ToUInt32(buffer, offset + 256)));
            }
        }
        catch
        {
        }
        return result;
    }

    private static List<(string, uint)> ReadDeviceExtensions(IntPtr library, IntPtr physical)
    {
        var result = new List<(string, uint)>();
        try
        {
            var proc = GetProcAddressNative(library, "vkEnumerateDeviceExtensionProperties");
            if (proc == IntPtr.Zero) return result;
            var enumerate = Marshal.GetDelegateForFunctionPointer<VkEnumerateDeviceExtensionsDelegate>(proc);
            uint count = 0;
            if (enumerate(physical, IntPtr.Zero, ref count, IntPtr.Zero) != 0 || count == 0) return result;
            count = Math.Min(count, 256);
            var buffer = new byte[count * 260];
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                if (enumerate(physical, IntPtr.Zero, ref count, pin.AddrOfPinnedObject()) != 0) return result;
            }
            finally
            {
                pin.Free();
            }
            for (var index = 0; index < count; index++)
            {
                var offset = index * 260;
                var nameBytes = new byte[256];
                Array.Copy(buffer, offset, nameBytes, 0, 256);
                result.Add((System.Text.Encoding.UTF8.GetString(nameBytes).TrimEnd((char)0), BitConverter.ToUInt32(buffer, offset + 256)));
            }
        }
        catch
        {
        }
        return result;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetQueueFamilyPropertiesDelegate(IntPtr physical, ref uint count, IntPtr properties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetPhysicalDeviceFeaturesDelegate(IntPtr physical, IntPtr features);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkEnumerateInstanceExtensionsDelegate(IntPtr layerName, ref uint count, IntPtr properties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkEnumerateDeviceExtensionsDelegate(IntPtr physical, IntPtr layerName, ref uint count, IntPtr properties);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadLibraryW")]
    private static extern IntPtr LoadLibraryNative(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, EntryPoint = "GetProcAddress")]
    private static extern IntPtr GetProcAddressNative(IntPtr module, string name);

    [DllImport("kernel32.dll", EntryPoint = "FreeLibrary")]
    private static extern bool FreeLibraryNative(IntPtr module);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkEnumerateInstanceVersionDelegate(out uint version);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkCreateInstanceDelegate(IntPtr createInfo, IntPtr allocator, out IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkDestroyInstanceDelegate(IntPtr instance, IntPtr allocator);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VkEnumeratePhysicalDevicesDelegate(IntPtr instance, ref uint count, IntPtr devices);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetPhysicalDevicePropertiesDelegate(IntPtr physical, IntPtr properties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkGetPhysicalDeviceMemoryPropertiesDelegate(IntPtr physical, IntPtr memoryProperties);

}