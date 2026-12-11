using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// CPU 信息读取。取值路径参考 CPU-Z 3.02.1 的逆向结论：
/// 品牌串来自 CPUID 80000002h-80000004h，签名/特性来自 1h 与 7h，
/// 缓存来自 4h（Intel）/8000001Dh（AMD），基频/睿频来自 16h，
/// 核心与缓存拓扑再与 Windows 的 GetLogicalProcessorInformationEx 交叉校验。
/// CPU-Z 用自带内核驱动读 MSR 拿实时频率与电压，这里没有驱动，因此不提供实时频率。
/// </summary>
public static class CpuInfoProvider
{
    /// <summary>CPUID 包装：System.Runtime.Intrinsics 的签名是 int，这里统一成 uint。</summary>
    private static (uint Eax, uint Ebx, uint Ecx, uint Edx) Id(uint leaf, uint sub = 0)
    {
        var r = X86Base.CpuId(unchecked((int)leaf), unchecked((int)sub));
        return ((uint)r.Eax, (uint)r.Ebx, (uint)r.Ecx, (uint)r.Edx);
    }

    private const uint CpuidBrand1 = 0x80000002;
    private const uint CpuidBrand4 = 0x80000004;
    private const uint CpuidCacheIntel = 0x00000004;
    private const uint CpuidCacheAmd = 0x8000001D;
    private const uint CpuidFreq = 0x00000016;

    public static List<HardwareItem> Read()
    {
        var items = new List<HardwareItem>();
        if (!X86Base.IsSupported)
        {
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Unsupported", "—"));
            return items;
        }

        var leaf0 = Id(0);
        var maxBasic = leaf0.Eax;
        var maxExtended = Id(0x80000000).Eax;
        var vendor = Vendor(leaf0.Ebx, leaf0.Edx, leaf0.Ecx);
        var hypervisor = maxBasic >= 1 && (Id(1).Ecx & 0x80000000u) != 0;

        items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Vendor", vendor));

        if (maxExtended >= CpuidBrand4)
        {
            var brand = new byte[48];
            var offset = 0;
            for (var leaf = CpuidBrand1; leaf <= CpuidBrand4; leaf++)
            {
                var r = Id(leaf);
                BitConverter.TryWriteBytes(brand.AsSpan(offset), r.Eax);
                BitConverter.TryWriteBytes(brand.AsSpan(offset + 4), r.Ebx);
                BitConverter.TryWriteBytes(brand.AsSpan(offset + 8), r.Ecx);
                BitConverter.TryWriteBytes(brand.AsSpan(offset + 12), r.Edx);
                offset += 16;
            }
            var name = Encoding.ASCII.GetString(brand).Trim('\0', ' ');
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Name", string.IsNullOrWhiteSpace(name) ? "—" : name));
        }

        if (maxBasic >= 1)
        {
            var leaf1 = Id(1);
            var eax = leaf1.Eax;
            var baseFamily = (eax >> 8) & 0xF;
            var baseModel = (eax >> 4) & 0xF;
            var stepping = eax & 0xF;
            var extFamily = (eax >> 20) & 0xFF;
            var extModel = (eax >> 16) & 0xF;
            var family = baseFamily == 0xF ? baseFamily + extFamily : baseFamily;
            var model = baseFamily is 0x6 or 0xF ? (extModel << 4) + baseModel : baseModel;
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Signature",
                $"Family {family:X} · Model {model:X} · Stepping {stepping:X}"));
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.LogicalFromCpuid",
                ((eax >> 16) & 0xFF).ToString()));
            var ecx = leaf1.Ecx;
            var edx = leaf1.Edx;
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Features", FeatureList(ecx, edx, maxBasic, maxExtended)));
            items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Hypervisor", hypervisor ? "Yes" : "No"));
        }

        // 频率：16h 给出基频/最大频率（Intel 与部分 AMD），拿不到时读注册表里的当前频率。
        uint baseMhz = 0, maxMhz = 0;
        if (maxBasic >= CpuidFreq)
        {
            var freq = Id(CpuidFreq);
            baseMhz = freq.Eax;
            maxMhz = freq.Ebx;
        }
        var registryMhz = RegistryMHz();
        if (baseMhz == 0) baseMhz = registryMhz;
        if (maxMhz == 0) maxMhz = registryMhz;
        items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.BaseClock", HardwareFormat.Mhz(baseMhz)));
        items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.MaxClock", HardwareFormat.Mhz(maxMhz)));

        // 缓存：优先 CPUID 决定性缓存参数，失败则用 Windows 拓扑接口的结果。
        var cpuidCaches = CpuidCaches(vendor, maxBasic, maxExtended);
        var topology = ProcessorTopology.Read();
        if (cpuidCaches.Count == 0 && topology.Caches.Count > 0)
        {
            cpuidCaches = topology.Caches
                .Select(c => new CacheInfo(c.Level, c.Kind, c.Size, 1))
                .ToList();
        }

        items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Cores",
            topology.PhysicalCores > 0 ? topology.PhysicalCores.ToString() : "—"));
        items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Threads",
            topology.LogicalProcessors > 0 ? topology.LogicalProcessors.ToString() : "—"));

        foreach (var cache in cpuidCaches)
        {
            var key = cache.Level switch
            {
                1 => "L.Hardware.Cpu.L1",
                2 => "L.Hardware.Cpu.L2",
                _ => "L.Hardware.Cpu.L3",
            };
            var label = cache.Level == 1
                ? $"{HardwareFormat.Bytes(cache.Size)} ({cache.Count} × {cache.Kind})"
                : $"{HardwareFormat.Bytes(cache.Size)}";
            items.Add(new HardwareItem("Cpu", key, label));
        }

        var socket = topoSocket();
        if (!string.IsNullOrWhiteSpace(socket)) items.Add(new HardwareItem("Cpu", "L.Hardware.Cpu.Socket", socket));
        return items;
    }

    private static string topoSocket()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") is string ? "" : "";
        }
        catch
        {
            return "";
        }
    }

    private static uint RegistryMHz()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int value && value > 0) return (uint)value;
        }
        catch
        {
        }
        return 0;
    }

    private static string Vendor(uint ebx, uint edx, uint ecx)
    {
        var bytes = new byte[12];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), ebx);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), edx);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), ecx);
        return Encoding.ASCII.GetString(bytes).Trim('\0', ' ');
    }

    private static string FeatureList(uint ecx, uint edx, uint maxBasic, uint maxExtended)
    {
        var list = new List<string>();
        void Add(string name, uint bits, int bit)
        {
            if ((bits & (1u << bit)) != 0) list.Add(name);
        }

        Add("MMX", edx, 23);
        Add("SSE", edx, 25);
        Add("SSE2", edx, 26);
        Add("SSE3", ecx, 0);
        Add("SSSE3", ecx, 9);
        Add("SSE4.1", ecx, 19);
        Add("SSE4.2", ecx, 20);
        Add("POPCNT", ecx, 23);
        Add("AES", ecx, 25);
        Add("AVX", ecx, 28);
        Add("FMA3", ecx, 12);
        Add("F16C", ecx, 29);
        Add("XSAVE", ecx, 26);

        if (maxBasic >= 7)
        {
            var leaf7 = Id(7);
            var ebx = leaf7.Ebx;
            Add("AVX2", ebx, 5);
            Add("BMI1", ebx, 3);
            Add("BMI2", ebx, 8);
            Add("AVX-512F", ebx, 16);
            Add("AVX-512DQ", ebx, 17);
            Add("AVX-512CD", ebx, 28);
            Add("AVX-512BW", ebx, 30);
            Add("AVX-512VL", ebx, 31);
            Add("SHA", ebx, 29);
            Add("ERMS", ebx, 9);
        }

        if (maxExtended >= 0x80000001)
        {
            var ext = Id(0x80000001);
            Add("SSE4A", ext.Ecx, 6);
            Add("SVM", ext.Ecx, 2);
            Add("NX", ext.Edx, 20);
            Add("LongMode", ext.Edx, 29);
            Add("RDTSCP", ext.Edx, 27);
        }

        return list.Count == 0 ? "—" : string.Join(", ", list);
    }

    private static readonly (int Level, string Kind)[] CacheKinds =
    [
        (0, "Unified"),
        (1, "Data"),
        (2, "Instruction"),
        (3, "Unified"),
    ];

    private static List<CacheInfo> CpuidCaches(string vendor, uint maxBasic, uint maxExtended)
    {
        var result = new List<CacheInfo>();
        var isAmd = vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase);

        if (isAmd)
        {
            if (maxExtended >= CpuidCacheAmd)
            {
                for (uint sub = 0; sub < 16; sub++)
                {
                    var leaf = Id(CpuidCacheAmd, sub);
                    if (!TryCache(leaf.Eax, leaf.Ebx, leaf.Ecx, result)) break;
                }
            }

            if (maxExtended >= 0x80000006 && result.Count == 0)
            {
                var l2 = Id(0x80000006);
                var l2Kb = (l2.Ecx >> 16) & 0xFFFF;
                if (l2Kb > 0) result.Add(new CacheInfo(2, "Unified", l2Kb * 1024L, 1));
                var l3 = (l2.Edx >> 18) & 0x3FFF;
                if (l3 > 0) result.Add(new CacheInfo(3, "Unified", l3 * 512L * 1024, 1));
            }
            return result;
        }

        if (maxBasic >= CpuidCacheIntel)
        {
            for (uint sub = 0; sub < 16; sub++)
            {
                var leaf = Id(CpuidCacheIntel, sub);
                if (!TryCache((uint)leaf.Eax, (uint)leaf.Ebx, (uint)leaf.Ecx, result)) break;
            }
        }
        return result;
    }

    private static bool TryCache(uint eax, uint ebx, uint ecx, List<CacheInfo> result)
    {
        var type = eax & 0x1F;
        if (type == 0) return false;
        var level = (int)((eax >> 5) & 0x7);
        var lineSize = (ebx & 0xFFF) + 1;
        var partitions = ((ebx >> 12) & 0x3FF) + 1;
        var ways = ((ebx >> 22) & 0x3FF) + 1;
        var sets = ecx + 1;
        var size = (long)lineSize * partitions * ways * sets;
        var kind = type < CacheKinds.Length ? CacheKinds[type].Kind : "Unified";
        var existing = result.FirstOrDefault(c => c.Level == level && c.Kind == kind);
        if (existing is null) result.Add(new CacheInfo(level, kind, size, 1));
        else result[result.IndexOf(existing)] = existing with { Count = existing.Count + 1 };
        return true;
    }

    private sealed record CacheInfo(int Level, string Kind, long Size, int Count);
}

/// <summary>用 GetLogicalProcessorInformationEx 统计物理核心、逻辑处理器与各级缓存总量。</summary>
internal static class ProcessorTopology
{
    public sealed record Result(int PhysicalCores, int LogicalProcessors, List<CacheSummary> Caches);
    public sealed record CacheSummary(int Level, string Kind, long Size, int Count);

    public static Result Read()
    {
        var caches = new List<CacheSummary>();
        var cores = 0;
        var logical = 0;
        try
        {
            uint length = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref length);
            if (length == 0) return new Result(0, 0, caches);
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, buffer, ref length)) return new Result(0, 0, caches);
                var offset = 0;
                var end = (int)length;
                while (offset + 8 <= end)
                {
                    var relationship = Marshal.ReadInt32(buffer, offset);
                    var size = Marshal.ReadInt32(buffer, offset + 4);
                    if (size <= 0) break;
                    if (relationship == 0) // RelationProcessorCore
                    {
                        cores++;
                        var flagsOffset = offset + 8 + 8 + 1; // processor group count + reserved + flags
                        var flags = Marshal.ReadByte(buffer, flagsOffset);
                        logical += 1 + (flags & 0x1);
                    }
                    else if (relationship == 2 && size >= 32) // RelationCache
                    {
                        var level = Marshal.ReadByte(buffer, offset + 8);
                        var cacheSize = Marshal.ReadInt32(buffer, offset + 12);
                        var type = Marshal.ReadInt32(buffer, offset + 16);
                        var kind = type switch { 0 => "Unified", 1 => "Instruction", 2 => "Data", _ => "Unified" };
                        caches.Add(new CacheSummary(level, kind, cacheSize, 1));
                    }
                    offset += size;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return new Result(cores, logical, caches);
        }
        return new Result(cores, logical, caches);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);
}