using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// CPU-Z 风格的「处理器 / 主板 / 内存 / SPD」四段信息。
/// 数据全部来自 Windows 可见接口：CPUID、GetLogicalProcessorInformationEx、CIM（Get-CimInstance）。
/// 需要 MSR/SPD 才能拿到的项（核心电压、TDP、内存时序、SPD 时序表）留空。
/// </summary>
public static class CpuDetailProvider
{
    public sealed record Row(string Section, string LabelKey, string Value);

    private static List<Row>? _cached;

    public static List<Row> Read()
    {
        if (_cached is not null) return _cached;
        var rows = new List<Row>();
        AddProcessor(rows);
        var data = Snapshot();
        AddBoard(rows, data);
        AddMemory(rows, data);
        rows.AddRange(SpdRows());
        _cached = rows;
        return rows;
    }

    private static void Add(ICollection<Row> rows, string section, string key, string? value)
        => rows.Add(new Row(section, "L.Hardware.CpuDetail." + key, string.IsNullOrWhiteSpace(value) ? "—" : value.Trim()));

    private static (uint Eax, uint Ebx, uint Ecx, uint Edx) Id(uint leaf, uint sub = 0)
    {
        var r = X86Base.CpuId(unchecked((int)leaf), unchecked((int)sub));
        return ((uint)r.Eax, (uint)r.Ebx, (uint)r.Ecx, (uint)r.Edx);
    }

    private static void AddProcessor(ICollection<Row> rows)
    {
        const string section = "Cpu";
        var topology = ProcessorTopology.Read();
        var data = Snapshot();

        var brand = "—";
        var vendor = "—";
        uint family = 0, model = 0, stepping = 0, extFamily = 0, extModel = 0;
        if (X86Base.IsSupported)
        {
            var leaf0 = Id(0);
            vendor = Vendor(leaf0.Ebx, leaf0.Edx, leaf0.Ecx);
            if (Id(0x80000000).Eax >= 0x80000004)
            {
                var buffer = new byte[48];
                var offset = 0;
                for (uint leaf = 0x80000002; leaf <= 0x80000004; leaf++)
                {
                    var r = Id(leaf);
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset), r.Eax);
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset + 4), r.Ebx);
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset + 8), r.Ecx);
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset + 12), r.Edx);
                    offset += 16;
                }
                brand = Encoding.ASCII.GetString(buffer).Trim('\0', ' ');
            }

            var signature = Id(1).Eax;
            stepping = signature & 0xF;
            var baseModel = (signature >> 4) & 0xF;
            var baseFamily = (signature >> 8) & 0xF;
            var extModelRaw = (signature >> 16) & 0xF;
            var extFamilyRaw = (signature >> 20) & 0xFF;
            // CPU-Z 的「系列/型号」显示基础值，「扩展系列/扩展型号」显示合成后的值，均为十六进制。
            family = baseFamily;
            model = baseModel;
            extFamily = (baseFamily == 0xF ? baseFamily + extFamilyRaw : baseFamily);
            extModel = baseModel + (baseFamily == 0xF ? extModelRaw << 4 : 0);
        }

        Add(rows, section, "Name", brand);
        Add(rows, section, "Vendor", vendor);
        Add(rows, section, "CodeName", null);
        Add(rows, section, "Socket", data.Socket);
        Add(rows, section, "Tdp", null);
        Add(rows, section, "Process", null);
        Add(rows, section, "Voltage", null);
        Add(rows, section, "Specification", brand);
        Add(rows, section, "Family", family == 0 ? null : family.ToString("X", CultureInfo.InvariantCulture));
        Add(rows, section, "Model", model.ToString("X", CultureInfo.InvariantCulture));
        Add(rows, section, "Stepping", stepping.ToString(CultureInfo.InvariantCulture));
        Add(rows, section, "ExtFamily", extFamily == 0 ? null : extFamily.ToString("X", CultureInfo.InvariantCulture));
        Add(rows, section, "ExtModel", extModel.ToString("X", CultureInfo.InvariantCulture));
        Add(rows, section, "Revision", null);

        var current = ParseInt(data.CurrentClock);
        var max = ParseInt(data.MaxClock);
        Add(rows, section, "CoreSpeed", current > 0 ? current + " MHz" : null);
        Add(rows, section, "Multiplier", current > 0 ? "x " + (current / 100.0).ToString("0.0", CultureInfo.InvariantCulture) : null);
        Add(rows, section, "BusSpeed", current > 0 ? "100 MHz" : null);
        Add(rows, section, "RatedFsb", max > 0 ? max + " MHz" : null);

        Add(rows, section, "Instructions", InstructionSet());
        Add(rows, section, "Cores", topology.PhysicalCores > 0 ? topology.PhysicalCores.ToString(CultureInfo.InvariantCulture) : null);
        Add(rows, section, "Threads", Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture));

        foreach (var cache in topology.Caches)
        {
            var key = cache.Level == 1
                ? (cache.Kind.Contains("Data", StringComparison.OrdinalIgnoreCase) ? "L1Data" : "L1Code")
                : cache.Level == 2 ? "L2" : "L3";
            Add(rows, section, key, cache.Size > 0
                ? cache.Count + " x " + FormatSize(cache.Size) + "Bytes"
                : null);
            Add(rows, section, key + "Ways", null);
        }
    }

    private static void AddBoard(ICollection<Row> rows, SnapshotData data)
    {
        const string section = "Board";
        Add(rows, section, "BoardManufacturer", data.BoardManufacturer);
        Add(rows, section, "BoardModel", data.BoardProduct);
        Add(rows, section, "BoardVersion", data.BoardVersion);
        Add(rows, section, "BusSpec", null);
        Add(rows, section, "Chipset", data.CpuVendor?.Replace("Authentic", string.Empty, StringComparison.Ordinal));
        Add(rows, section, "SouthBridge", null);
        Add(rows, section, "BiosVendor", data.BiosVendor);
        Add(rows, section, "BiosVersion", data.BiosVersion);
        Add(rows, section, "BiosDate", data.BiosDate);
        Add(rows, section, "Microcode", data.Microcode);
        Add(rows, section, "GraphicsBus", data.GraphicsName);
        Add(rows, section, "LinkWidth", null);
        Add(rows, section, "LinkWidthMax", null);
        Add(rows, section, "LinkSpeed", null);
        Add(rows, section, "LinkSpeedMax", null);
    }

    private static void AddMemory(ICollection<Row> rows, SnapshotData data)
    {
        const string section = "Memory";
        Add(rows, section, "MemoryType", data.MemoryType);
        Add(rows, section, "MemorySize", data.MemorySize);
        Add(rows, section, "Channels", data.Channels);
        // DDR 的有效传输率是频率的两倍，CPU-Z 显示的是频率（3200 MT/s → 1600 MHz）。
        var digits = data.ModuleSpeed is { Length: > 0 } rawSpeed ? new string(rawSpeed.TakeWhile(char.IsDigit).ToArray()) : string.Empty;
        var dramMhz = digits.Length > 0 && int.TryParse(digits, out var mtps) ? (mtps / 2) + " MHz" : null;
        Add(rows, section, "MemoryController", dramMhz);
        Add(rows, section, "DramFrequency", dramMhz);
        Add(rows, section, "FsbDram", null);
        Add(rows, section, "CasLatency", null);
        Add(rows, section, "Trcd", null);
        Add(rows, section, "Trp", null);
        Add(rows, section, "Tras", null);
        Add(rows, section, "Trc", null);
        Add(rows, section, "CommandRate", null);
        Add(rows, section, "DramVoltage", null);
    }

    /// <summary>每个内存插槽一段：已安装的显示模组信息，未安装的标明空插槽。</summary>
    private static List<Row> SpdRows()
    {
        var rows = new List<Row>();
        var modules = new List<(string? Slot, long Capacity, string? Speed, string? Manufacturer, string? Part, string? Serial, string? Type)>();
        var slots = 0;
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = "powershell.exe";
            process.StartInfo.Arguments = "-NoProfile -NonInteractive -Command " + SpdScript;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.Start();
            var json = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(6000);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("Slots", out var slotsValue) && slotsValue.TryGetInt32(out var count)) slots = count;
            if (root.TryGetProperty("Modules", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var module in array.EnumerateArray())
                {
                    string? Text(string name)
                    {
                        if (!module.TryGetProperty(name, out var value)) return null;
                        var text = value.ValueKind switch
                        {
                            JsonValueKind.String => value.GetString(),
                            JsonValueKind.Number => value.ToString(),
                            _ => null,
                        };
                        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                    }
                    var capacity = module.TryGetProperty("Capacity", out var cap) && cap.TryGetInt64(out var bytes) ? bytes : 0;
                    var typeCode = module.TryGetProperty("SMBIOSMemoryType", out var code) && code.TryGetInt32(out var tc) ? tc : 0;
                    var type = typeCode switch { 20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 34 => "DDR5", _ => null };
                    modules.Add((Text("DeviceLocator"), capacity, Text("ConfiguredClockSpeed") ?? Text("Speed"),
                        Text("Manufacturer"), Text("PartNumber"), Text("SerialNumber"), type));
                }
            }
        }
        catch
        {
            // 取不到就按「未知」处理，页面仍然显示四段结构。
        }
        var total = Math.Max(slots, modules.Count);
        for (var index = 0; index < Math.Max(total, 1); index++)
        {
            var section = "Spd" + (index + 1);
            if (index < modules.Count)
            {
                var module = modules[index];
                var size = module.Capacity > 0 ? (module.Capacity / (1024.0 * 1024 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " GBytes" : null;
                // SPD 页显示模组额定速率（3200 MHz），不是 DDR 的实际时钟。
                var speedText = module.Speed is { Length: > 0 } speed ? speed + " MHz" : null;
                var slotLabel = module.Slot;
                if (string.IsNullOrWhiteSpace(slotLabel) || modules.Count(m => m.Slot == slotLabel) > 1)
                {
                    slotLabel = "DIMM #" + (index + 1);
                }
                Add(rows, section, "SpdSlot", slotLabel);
                Add(rows, section, "SpdType", module.Type);
                Add(rows, section, "SpdModuleSize", size);
                Add(rows, section, "SpdMaxSpeed", speedText);
                Add(rows, section, "SpdManufacturer", module.Manufacturer);
                Add(rows, section, "SpdDramManufacturer", null);
                Add(rows, section, "SpdPartNumber", module.Part);
                Add(rows, section, "SpdSerial", module.Serial);
                Add(rows, section, "SpdWeekYear", null);
                Add(rows, section, "SpdTimings", null);
            }
            else
            {
                Add(rows, section, "SpdSlot", "DIMM #" + (index + 1));
                Add(rows, section, "SpdState", Loc.Get("L.Hardware.CpuDetail.SpdEmpty"));
            }
        }
        return rows;
    }

    /// <summary>注册表里的微码是 4 字节小端，CPU-Z 显示成 0xA50000C 形式。</summary>
    private static string? ReverseMicrocode(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 8) return hex;
        var bytes = new[] { hex[6..8], hex[4..6], hex[2..4], hex[0..2] };
        var joined = string.Concat(bytes).TrimStart('0');
        return "0x" + (joined.Length == 0 ? "0" : joined);
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? (bytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MBytes"
        : (bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KBytes";

    private static string Vendor(uint ebx, uint edx, uint ecx)
    {
        var buffer = new byte[12];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), ebx);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), edx);
        BitConverter.TryWriteBytes(buffer.AsSpan(8), ecx);
        return Encoding.ASCII.GetString(buffer).Trim('\0', ' ');
    }

    private const string SpdScript =
        "\"$a = Get-CimInstance Win32_PhysicalMemoryArray -ErrorAction SilentlyContinue | Select-Object -First 1 MemoryDevices; " +
        "$m = @(Get-CimInstance Win32_PhysicalMemory -ErrorAction SilentlyContinue | Select-Object DeviceLocator,Capacity,Speed,ConfiguredClockSpeed,Manufacturer,PartNumber,SerialNumber,SMBIOSMemoryType); " +
        "[pscustomobject]@{ Slots=$a.MemoryDevices; Modules=$m } | ConvertTo-Json -Depth 4 -Compress\"";

    private static int ParseInt(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>按 CPUID 位拼指令集列表，顺序与 CPU-Z 相近。</summary>
    private static string? InstructionSet()
    {
        var leaf1 = Id(1);
        var ext = Id(0x80000001);
        var names = new List<string>();
        if ((leaf1.Edx & (1 << 23)) != 0) names.Add("MMX(+)");
        if ((leaf1.Edx & (1 << 25)) != 0) names.Add("SSE");
        if ((leaf1.Edx & (1 << 26)) != 0) names.Add("SSE2");
        if ((leaf1.Ecx & (1 << 0)) != 0) names.Add("SSE3");
        if ((leaf1.Ecx & (1 << 9)) != 0) names.Add("SSSE3");
        if ((leaf1.Ecx & (1 << 19)) != 0) names.Add("SSE4.1");
        if ((leaf1.Ecx & (1 << 20)) != 0) names.Add("SSE4.2");
        if ((leaf1.Ecx & (1 << 25)) != 0) names.Add("AES");
        if ((leaf1.Ecx & (1 << 28)) != 0) names.Add("AVX");
        if ((leaf1.Ecx & (1 << 29)) != 0) names.Add("F16C");
        var leaf7 = Id(7, 0);
        if ((leaf7.Ebx & (1 << 5)) != 0) names.Add("AVX2");
        if ((leaf7.Ebx & (1 << 3)) != 0) names.Add("BMI1");
        if ((leaf7.Ebx & (1 << 8)) != 0) names.Add("BMI2");
        if ((leaf7.Ebx & (1 << 29)) != 0) names.Add("SHA");
        if ((ext.Edx & (1 << 20)) != 0) names.Add("NX");
        if ((ext.Edx & (1 << 29)) != 0) names.Add("x86-64");
        if ((ext.Edx & (1 << 11)) != 0) names.Add("SYSCALL");
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    private sealed record SnapshotData(
        string? BoardManufacturer, string? BoardProduct, string? BoardVersion, string? BiosVendor, string? BiosVersion,
        string? BiosDate, string? Microcode, string? CpuVendor, string? Socket, string? CurrentClock, string? MaxClock,
        string? MemoryType, string? MemorySize, string? Channels, string? ModuleSlot, string? ModuleSize,
        string? ModuleSpeed, string? ModuleManufacturer, string? ModulePartNumber, string? ModuleSerial,
        string? GraphicsName);

    private static SnapshotData Snapshot()
    {
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = "powershell.exe";
            process.StartInfo.Arguments = "-NoProfile -NonInteractive -Command " + Script;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.Start();
            var json = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(8000);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            string? Get(string name)
            {
                if (!root.TryGetProperty(name, out var value)) return null;
                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.ToString(),
                    _ => null,
                };
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }

            long total = 0;
            string? type = null, speed = null, manufacturer = null, part = null, serial = null, slot = null;
            var modules = 0;
            if (root.TryGetProperty("Modules", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var module in array.EnumerateArray())
                {
                    modules++;
                    if (module.TryGetProperty("Capacity", out var capacity) && capacity.TryGetInt64(out var bytes)) total += bytes;
                    if (type is null && module.TryGetProperty("SMBIOSMemoryType", out var code) && code.TryGetInt32(out var typeCode))
                    {
                        type = typeCode switch { 20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 34 => "DDR5", _ => null };
                    }
                    string? ModuleGet(string name)
                    {
                        if (!module.TryGetProperty(name, out var value)) return null;
                        var text = value.ValueKind switch
                        {
                            JsonValueKind.String => value.GetString(),
                            JsonValueKind.Number => value.ToString(),
                            _ => null,
                        };
                        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                    }
                    if (manufacturer is null) manufacturer = ModuleGet("Manufacturer");
                    if (part is null) part = ModuleGet("PartNumber");
                    if (serial is null) serial = ModuleGet("SerialNumber");
                    if (slot is null) slot = ModuleGet("DeviceLocator");
                    if (speed is null) speed = ModuleGet("ConfiguredClockSpeed") ?? ModuleGet("Speed");
                }
            }

            return new SnapshotData(
                Get("BoardManufacturer"), Get("BoardProduct"), Get("BoardVersion"), Get("BiosVendor"), Get("BiosVersion"),
                Get("BiosDate") is { } rawDate && rawDate.StartsWith("/Date(", StringComparison.Ordinal) && rawDate.EndsWith(")/", StringComparison.Ordinal)
                ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(rawDate[6..^2], CultureInfo.InvariantCulture)).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : Get("BiosDate"),
            ReverseMicrocode(Get("Microcode")), Get("CpuVendor"), Get("Socket"), Get("CurrentClock"), Get("MaxClock"),
                type,
                total > 0 ? (total / (1024.0 * 1024 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " GBytes" : null,
                modules > 0 ? modules + " × 64-bit" : null,
                slot,
                // SPD 页按单条模组显示大小（CPU-Z 习惯），不是装机总量。
                total > 0 ? ((total / Math.Max(modules, 1)) / (1024.0 * 1024 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " GBytes" : null,
                speed is null ? null : speed + " MHz",
                manufacturer, part, serial, Get("GraphicsName"));
        }
        catch
        {
            return new SnapshotData(null, null, null, null, null, null, null, null, null, null, null, null, null, null,
                null, null, null, null, null, null, null);
        }
    }

    private const string Script =
        "\"$b = Get-CimInstance Win32_BaseBoard -ErrorAction SilentlyContinue | Select-Object Manufacturer,Product,Version; " +
        "$s = Get-CimInstance Win32_BIOS -ErrorAction SilentlyContinue | Select-Object Manufacturer,SMBIOSBIOSVersion,ReleaseDate; " +
        "$p = Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1 Name,Manufacturer,SocketDesignation,MaxClockSpeed,CurrentClockSpeed; " +
        "$m = @(Get-CimInstance Win32_PhysicalMemory -ErrorAction SilentlyContinue | Select-Object Manufacturer,PartNumber,SerialNumber,Capacity,Speed,ConfiguredClockSpeed,SMBIOSMemoryType,DataWidth,DeviceLocator); " +
        "$g = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Select-Object -First 1 Name; " +
        "$mc = (Get-ItemProperty 'HKLM:\\HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0' -ErrorAction SilentlyContinue).'Update Revision'; " +
        "$hex = if ($mc -is [byte[]]) { (($mc | ForEach-Object { $_.ToString('X2') }) -join '') } else { $null }; " +
        "$date = if ($s.ReleaseDate -is [datetime]) { $s.ReleaseDate.ToString('yyyy-MM-dd') } else { $null }; " +
        "$hexRev = if ($hex) { $hex } else { $null }; " +
        "[pscustomobject]@{ BoardManufacturer=$b.Manufacturer; BoardProduct=$b.Product; BoardVersion=$b.Version; BiosVendor=$s.Manufacturer; BiosVersion=$s.SMBIOSBIOSVersion; BiosDate=$s.ReleaseDate; Microcode=$hex; CpuVendor=$p.Manufacturer; Socket=$p.SocketDesignation; CurrentClock=$p.CurrentClockSpeed; MaxClock=$p.MaxClockSpeed; Modules=$m; GraphicsName=$g.Name } | ConvertTo-Json -Depth 4 -Compress\"";
}
