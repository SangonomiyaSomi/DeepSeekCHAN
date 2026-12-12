using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// 显卡信息读取。GPU-Z 2.72.0 的可执行文件是 UPX 3.91 加壳的，脱壳后用 IDA 分析可见：
/// 它通过 DXGI/SetupAPI 枚举适配器、读显示适配器类注册表拿型号/驱动/显存，再按 PCI 厂商走 NVAPI/ADL 取传感器；
/// 需要内核驱动的项目（显存时序、PCI 原始寄存器）才用它自带的 GPU-Z-v8.sys，普通用户态读不到。
/// 这里不用 GPU-Z 驱动：静态信息取自显示适配器类注册表（GPU-Z 也读同一处），
/// 传感器在 A 卡上走 ADL2 PMLog（与 GPU-Z 的 AMD 路径一致），N 卡上用驱动自带的 nvidia-smi。
/// </summary>
public static class GpuInfoProvider
{
    private const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>显卡页的静态信息（Graphics Card 页内容）。</summary>
    public static List<HardwareItem> Read()
    {
        var items = new List<HardwareItem>();
        var adapters = new List<Adapter>();
        IReadOnlyList<GpuAdl.Snapshot> amd;
        try
        {
            amd = GpuAdl.ReadAll();
        }
        catch
        {
            amd = Array.Empty<GpuAdl.Snapshot>();
        }

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (classKey is not null)
            {
                foreach (var name in classKey.GetSubKeyNames())
                {
                    if (name.Length != 4 || !int.TryParse(name, out _)) continue;
                    using var adapter = classKey.OpenSubKey(name);
                    if (adapter?.GetValue("DriverDesc") is not string desc || string.IsNullOrWhiteSpace(desc)) continue;
                    var matching = adapter.GetValue("MatchingDeviceId") as string;
                    var snapshot = FindSnapshot(amd, matching);
                    adapters.Add(new Adapter(
                        "Gpu" + name,
                        desc,
                        adapter.GetValue("ProviderName") as string,
                        matching,
                        adapter.GetValue("DriverVersion") as string,
                        adapter.GetValue("DriverDate") as string,
                        VramOf(adapter, snapshot),
                        snapshot,
                        BiosFromRegistry(adapter)));
                }
            }
        }
        catch
        {
        }

        var nvidiaSensors = NvidiaSmi();
        foreach (var adapter in adapters)
        {
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Name", adapter.Description));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Vendor", adapter.Vendor ?? "—"));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Vram", adapter.Vram));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.DriverVersion", adapter.DriverVersion ?? "—"));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.DriverDate", FormatDriverDate(adapter.DriverDate)));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.DeviceId", DeviceId(adapter.MatchingDeviceId)));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Subsystem", Subsystem(adapter.MatchingDeviceId)));
            var bios = adapter.Snapshot is not null ? BiosText(adapter.Snapshot, adapter.BiosString) : adapter.BiosString;
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Codename", Codename(bios)));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Revision", Revision(bios)));

            var snapshot = adapter.Snapshot;
            if (snapshot is not null)
            {
                items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.BiosVersion", BiosText(snapshot, adapter.BiosString)));
                if (snapshot.MemorySizeMb > 0)
                {
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.MemorySize", snapshot.MemorySizeMb + " MB"));
                }
                items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.BusInterface", BusInterface(snapshot)));
                if (snapshot.MemorySizeMb > 0)
                {
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Memory", snapshot.MemorySizeMb + " MB"));
                }

                var sensors = snapshot.Sensors;
                if (Temperature(sensors) is { } temperature)
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Temperature", temperature + " °C"));
                if (ClockOf(sensors, 1) is { } core)
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.CoreClock", core + " MHz"));
                if (ClockOf(sensors, 2) is { } memoryClock)
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.MemoryClock", memoryClock + " MHz"));
                if (sensors.TryGetValue(19, out var load))
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Usage", load + " %"));
                if (sensors.TryGetValue(23, out var power))
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Power", power + " W"));
                if (sensors.TryGetValue(21, out var voltage))
                    items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Voltage", (voltage / 1000.0).ToString("0.###") + " V"));
            }

            // GPU-Z 显卡页的 Computing / Technologies 行：能力由系统 API 实际探测。
            var caps = CapabilityProbe.Probe();
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.DirectX",
                caps.Direct3D12 == "支持" ? "12（D3D11 特性级别 " + caps.Direct3D11 + "）" : "11（特性级别 " + caps.Direct3D11 + "）"));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Computing",
                "OpenCL " + caps.OpenCL + " · DirectCompute " + caps.DirectCompute + " · DirectML " + caps.DirectML));
            items.Add(new HardwareItem(adapter.Group, "L.Hardware.Gpu.Technologies",
                "Vulkan " + caps.Vulkan + " · OpenGL " + caps.OpenGL + " · 光线追踪 " + caps.RayTracing));

            // nvidia-smi 与注册表里的那一块 NVIDIA 适配器合并成一张卡，避免重复显示。
            if (nvidiaSensors is not null && IsNvidia(adapter))
            {
                items.AddRange(nvidiaSensors.Select(item => item with { Group = adapter.Group }));
                nvidiaSensors = null;
            }
        }

        // 注册表里没找到（例如仅装了计算驱动）时，保留 nvidia-smi 的独立条目。
        if (nvidiaSensors is not null) items.AddRange(nvidiaSensors);

        if (items.Count == 0) items.Add(new HardwareItem("Gpu", "L.Hardware.Gpu.None", "—"));
        return items;
    }

    /// <summary>Sensors 页：随时间变化的读数（1 秒刷新）。没有可用传感器时返回空表。</summary>
    public static List<HardwareItem> ReadSensors()
    {
        var items = new List<HardwareItem>();
        var snapshots = GpuAdl.ReadAll();
        if (snapshots.Count == 0)
        {
            var nvidia = NvidiaSmi();
            if (nvidia is not null) items.AddRange(nvidia.Select(item => item with { Group = "GpuSensors" }));
            return items;
        }

        foreach (var snapshot in snapshots)
        {
            var group = "GpuSensors" + snapshot.AdapterIndex;
            items.Add(new HardwareItem(group, "L.Hardware.Gpu.Name", snapshot.Name));
            foreach (var (id, value) in snapshot.Sensors.OrderBy(pair => pair.Key))
            {
                if (!SensorLabels.TryGetValue(id, out var label)) continue;
                var text = SensorValue(id, value);
                if (text is null) continue;
                items.Add(new HardwareItem(group, label, text));
            }
        }
        return items;
    }

    /// <summary>高级页的分节（对应 GPU-Z 高级页下拉框里的项目）。</summary>
    public static readonly string[] AdvancedSections = ["AdvGeneral", "AdvBios", "AdvApi", "AdvSensors"];

    /// <summary>Advanced 页：按分节给出设备/BIOS/图形 API/PMLog 原始表，对应 GPU-Z 高级页的分节下拉框。</summary>
    public static List<HardwareItem> ReadAdvanced()
    {
        var items = new List<HardwareItem>();
        var snapshots = GpuAdl.ReadAll();
        var caps = CapabilityProbe.Probe();
        var adapters = ReadAdapterIdentities();

        foreach (var adapter in adapters)
        {
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.Adapter", adapter.Description));
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.DeviceId", DeviceId(adapter.MatchingDeviceId)));
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.Subsystem", Subsystem(adapter.MatchingDeviceId)));
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.DriverVersion", adapter.DriverVersion ?? "—"));
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.DriverDate", FormatDriverDate(adapter.DriverDate)));
            var snapshot = adapter.Snapshot;
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.PnpId", snapshot?.PnpString ?? adapter.MatchingDeviceId ?? "—"));
            items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.BusLocation", snapshot is null
                ? "—"
                : string.Format("PCIe {0:00}:{1:00}.{2}", snapshot.BusNumber, snapshot.DeviceNumber, snapshot.FunctionNumber)));
            if (snapshot is not null)
            {
                items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.Memory", adapter.Vram));
            }
        }

        var biosText = adapters.Count > 0
            ? (adapters[0].Snapshot is not null ? BiosText(adapters[0].Snapshot!, adapters[0].BiosString) : adapters[0].BiosString)
            : null;
        items.Add(new HardwareItem("AdvBios", "L.Hardware.Gpu.BiosVersion", string.IsNullOrWhiteSpace(biosText) ? "—" : biosText));
        items.Add(new HardwareItem("AdvBios", "L.Hardware.Gpu.Codename", Codename(biosText)));
        items.Add(new HardwareItem("AdvBios", "L.Hardware.Gpu.Revision", Revision(biosText)));
        items.Add(new HardwareItem("AdvBios", "L.Hardware.Gpu.BiosSource", "ADL VBIOS / 驱动注册表 HardwareInformation.BiosString"));

        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.Direct3D11", caps.Direct3D11));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.Direct3D12", caps.Direct3D12));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.Compute", caps.DirectCompute));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.OpenCL", caps.OpenCL));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.Vulkan", caps.Vulkan));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.OpenGL", caps.OpenGL));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.DirectML", caps.DirectML));
        items.Add(new HardwareItem("AdvApi", "L.Hardware.Gpu.RayTracing", caps.RayTracing));

        foreach (var snapshot in snapshots)
        {
            foreach (var (id, value) in snapshot.Sensors.OrderBy(pair => pair.Key))
            {
                var name = SensorLabels.TryGetValue(id, out var label) ? Loc.Get(label) : "-";
                items.Add(new HardwareItem("AdvSensors", string.Format("0x{0:X3} {1}", id, name), SensorValue(id, value) ?? value.ToString()));
            }
        }

        if (items.Count == 0) items.Add(new HardwareItem("AdvGeneral", "L.Hardware.Gpu.None", "—"));
        return items;
    }

    /// <summary>注册表里枚举到的一块显示适配器。</summary>
    private sealed record Adapter(string Group, string Description, string Vendor, string MatchingDeviceId,
        string DriverVersion, string DriverDate, string Vram, GpuAdl.Snapshot? Snapshot, string BiosString);

    /// <summary>按 VEN_/DEV_ 把注册表适配器匹配到 ADL 快照上。</summary>
    private static GpuAdl.Snapshot? FindSnapshot(IReadOnlyList<GpuAdl.Snapshot> snapshots, string? matching)
    {
        if (snapshots.Count == 0 || string.IsNullOrWhiteSpace(matching)) return null;
        var upper = matching.ToUpperInvariant();
        foreach (var snapshot in snapshots)
        {
            var vendor = snapshot.VendorId.ToString("X4");
            var device = snapshot.DeviceNumber.ToString("X4");
            if (upper.Contains("VEN_" + vendor, StringComparison.Ordinal) && upper.Contains("DEV_" + device, StringComparison.Ordinal))
            {
                return snapshot;
            }
        }
        return null;
    }

    private static int? ClockOf(IReadOnlyDictionary<int, int> sensors, int id)
        => sensors.TryGetValue(id, out var value) && value > 0 ? value : null;

    /// <summary>BIOS 版本优先用 ADL 读到的 VBIOS 串，其次用注册表里的 HardwareInformation.BiosString。</summary>
    private static string BiosText(GpuAdl.Snapshot snapshot, string? registryBios)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.BiosPartNumber) && snapshot.BiosPartNumber != "—") return snapshot.BiosPartNumber.Trim();
        if (!string.IsNullOrWhiteSpace(snapshot.BiosVersion) && snapshot.BiosVersion != "—") return snapshot.BiosVersion.Trim();
        return string.IsNullOrWhiteSpace(registryBios) ? "—" : registryBios.Trim();
    }

    private static List<Adapter> ReadAdapterIdentities()
    {
        var list = new List<Adapter>();
        IReadOnlyList<GpuAdl.Snapshot> amd;
        try
        {
            amd = GpuAdl.ReadAll();
        }
        catch
        {
            amd = Array.Empty<GpuAdl.Snapshot>();
        }

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (classKey is null) return list;
            foreach (var name in classKey.GetSubKeyNames())
            {
                if (name.Length != 4 || !int.TryParse(name, out _)) continue;
                using var adapter = classKey.OpenSubKey(name);
                if (adapter?.GetValue("DriverDesc") is not string desc || string.IsNullOrWhiteSpace(desc)) continue;
                var matching = adapter.GetValue("MatchingDeviceId") as string;
                list.Add(new Adapter(
                    "Gpu" + name,
                    desc,
                    adapter.GetValue("ProviderName") as string,
                    matching,
                    adapter.GetValue("DriverVersion") as string,
                    adapter.GetValue("DriverDate") as string,
                    VramOf(adapter, FindSnapshot(amd, matching)),
                    FindSnapshot(amd, matching),
                    BiosFromRegistry(adapter)));
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>从 VBIOS 串解析代号，例如 "113-CEZANNE-018" → CEZANNE。</summary>
    private static string Codename(string? bios)
    {
        if (string.IsNullOrWhiteSpace(bios) || bios == "—") return "—";
        var parts = bios.Split(['-', ' ', '·'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return "—";
        var middle = parts[1];
        return middle.Length == 0 || middle.All(char.IsDigit) ? "—" : middle;
    }

    /// <summary>从 VBIOS 串解析修订号，例如 "113-CEZANNE-018" → 018。</summary>
    private static string Revision(string? bios)
    {
        if (string.IsNullOrWhiteSpace(bios) || bios == "—") return "—";
        var parts = bios.Split(['-', ' ', '·'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length >= 3 ? parts[^1] : "—";
    }

    private static string Subsystem(string? matching)
    {
        if (string.IsNullOrWhiteSpace(matching)) return "—";
        foreach (var part in matching.Split('\\'))
        {
            if (part.StartsWith("SUBSYS_", StringComparison.OrdinalIgnoreCase)) return part.ToUpperInvariant();
        }
        return "—";
    }


    private static bool IsNvidia(Adapter adapter)
    {
        var matching = adapter.MatchingDeviceId?.ToUpperInvariant() ?? "";
        if (matching.Contains("VEN_10DE")) return true;
        return adapter.Description.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
    }

    private static string VramOf(RegistryKey adapter, GpuAdl.Snapshot? snapshot)
    {
        if (adapter.GetValue("HardwareInformation.qwMemorySize") is byte[] bytes && bytes.Length >= 8)
        {
            var size = BitConverter.ToInt64(bytes, 0);
            if (size > 0) return HardwareFormat.Bytes(size);
        }
        if (adapter.GetValue("HardwareInformation.MemorySize") is int value && value > 0)
        {
            return HardwareFormat.Bytes((uint)value);
        }
        if (snapshot is { MemorySizeMb: > 0 })
        {
            return snapshot.MemorySizeMb + " MB";
        }
        return "—";
    }

    private static string FormatDriverDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        var parts = raw.Split('-');
        // 注册表里是 ISO（yyyy-MM-dd），有些来源是 MM-dd-yyyy，两种都接受。
        if (parts.Length == 3 && parts[0].Length == 4) return raw[..10];
        if (parts.Length == 3 && int.TryParse(parts[0], out var month) && int.TryParse(parts[1], out var day) && int.TryParse(parts[2], out var year))
        {
            return new DateTime(year, month, Math.Clamp(day, 1, 28)).ToString("yyyy-MM-dd");
        }
        return raw;
    }

    private static string DeviceId(string? matching)
    {
        if (string.IsNullOrWhiteSpace(matching)) return "—";
        var segments = new List<string>();
        foreach (var part in matching.Split('\\'))
        {
            var upper = part.ToUpperInvariant();
            if (upper.StartsWith("VEN_") || upper.StartsWith("DEV_") || upper.StartsWith("SUBSYS_"))
            {
                segments.Add(upper);
            }
        }
        return segments.Count == 0 ? matching : string.Join(" ", segments);
    }

    /// <summary>NVIDIA 驱动自带的 nvidia-smi 提供温度/频率/占用/功耗；没有该工具或非 NVIDIA 卡时静默跳过。</summary>
    private static List<HardwareItem>? NvidiaSmi(int ordinal = 0)
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (!File.Exists(path)) path = @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe";
            if (!File.Exists(path)) return null;

            var start = new System.Diagnostics.ProcessStartInfo(path)
            {
                Arguments = "--query-gpu=name,memory.total,driver_version,temperature.gpu,clocks.gr,clocks.mem,utilization.gpu,power.draw --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0) return null;
            var line = lines[Math.Clamp(ordinal, 0, lines.Length - 1)];
            var values = line.Split(',', StringSplitOptions.TrimEntries);
            if (values.Length < 8) return null;

            return
            [
                new HardwareItem("GpuNv", "L.Hardware.Gpu.Name", values[0]),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.Vram", values[1] + " MB"),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.DriverVersion", values[2]),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.Temperature", values[3] + " °C"),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.CoreClock", values[4] + " MHz"),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.MemoryClock", values[5] + " MHz"),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.Usage", values[6] + " %"),
                new HardwareItem("GpuNv", "L.Hardware.Gpu.Power", values[7] + " W"),
            ];
        }
        catch
        {
            return null;
        }
    }


    // ===== 传感器页 / 高级页的「按显卡选择」支持 =====

    /// <summary>可供选择的显卡（传感器页、高级页最多同时选两块）。</summary>
    public sealed record GpuChoice(int Index, string Name, bool Nvidia);

    public static List<GpuChoice> EnumerateChoices()
    {
        // 以注册表显示适配器为准（AMD 核显 + NVIDIA 独显会各占一项），
        // 这样索引与 \.\DISPLAY 子键 0000/0001 对齐；ADL 只用来补名称。
        var list = new List<GpuChoice>();
        IReadOnlyList<GpuAdl.Snapshot> amd = [];
        try
        {
            amd = GpuAdl.ReadAll();
        }
        catch
        {
        }

        foreach (var adapter in ReadAdapterIdentities())
        {
            var index = AdapterIndexOf(adapter.Group);
            if (index < 0) index = list.Count;
            var snapshot = FindSnapshot(amd, adapter.MatchingDeviceId);
            var name = snapshot?.Name is { Length: > 0 } adlName ? adlName : adapter.Description;
            var nvidia = snapshot?.VendorId == 0x10DE
                || (adapter.MatchingDeviceId ?? string.Empty).Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
                || (adapter.Description ?? string.Empty).Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            list.Add(new GpuChoice(index, string.IsNullOrWhiteSpace(name) ? "GPU " + index : name, nvidia));
        }

        if (list.Count == 0)
        {
            foreach (var snapshot in amd)
            {
                list.Add(new GpuChoice(
                    snapshot.AdapterIndex,
                    string.IsNullOrWhiteSpace(snapshot.Name) ? "GPU " + snapshot.AdapterIndex : snapshot.Name,
                    snapshot.VendorId == 0x10DE));
            }
        }

        return list;
    }

    /// <summary>注册表里的 Group 名形如 Gpu0000，取出末尾的编号。</summary>
    private static int AdapterIndexOf(string group)
        => group.Length >= 4 && int.TryParse(group[^4..], out var value) ? value : -1;

    /// <summary>单块显卡的传感器表（1 秒刷新用）。</summary>
    public static List<HardwareItem> SensorsFor(int adapterIndex)
    {
        var items = new List<HardwareItem>();
        var group = "Sensors" + adapterIndex;
        try
        {
            var snapshot = SnapshotOf(adapterIndex);
            if (snapshot is null)
            {
                // 非 AMD 卡：NVIDIA 走 nvidia-smi（按第几块 N 卡取对应行）。
                if (IsNvidia(adapterIndex))
                {
                    var nvidia = NvidiaSmi(NvidiaOrdinal(adapterIndex));
                    if (nvidia is not null) items.AddRange(nvidia.Select(item => item with { Group = group }));
                }
                return items;
            }

            items.Add(new HardwareItem(group, "L.Hardware.Gpu.Name", snapshot.Name));
            foreach (var (id, value) in snapshot.Sensors.OrderBy(pair => pair.Key))
            {
                if (!SensorLabels.TryGetValue(id, out var label)) continue;
                var text = SensorValue(id, value);
                if (text is null) continue;
                items.Add(new HardwareItem(group, label, text));
            }
        }
        catch
        {
        }
        return items;
    }

    /// <summary>高级页分节：BIOS 合并为一项，CUDA / DLSS 只在选中 NVIDIA 卡时才有内容。</summary>
    public static string[] CategoriesFor() =>
        ["AdvGeneral", "AdvBios", "AdvResizableBar", "AdvDlss", "AdvWddm", "AdvDxva",
         "AdvDx9", "AdvDx10", "AdvDx11", "AdvDx12", "AdvOpenCL", "AdvCuda", "AdvVulkan"];

    /// <summary>该适配器是否为 Intel（本程序暂不支持其高级信息）。</summary>
    public static bool IsIntel(int adapterIndex)
    {
        var snapshot = SnapshotOf(adapterIndex);
        if (snapshot is not null) return snapshot.VendorId == 0x8086;
        var identities = ReadAdapterIdentities();
        var adapter = identities.FirstOrDefault(candidate => candidate.Group == "Gpu" + adapterIndex.ToString("D4"))
            ?? (adapterIndex >= 0 && adapterIndex < identities.Count ? identities[adapterIndex] : null);
        var matching = adapter?.MatchingDeviceId ?? string.Empty;
        return matching.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase)
            || (adapter?.Description?.Contains("Intel", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>该适配器是否为 NVIDIA（用于决定 CUDA / DLSS 是否适用）。</summary>
    public static bool IsNvidia(int adapterIndex)
    {
        var snapshot = SnapshotOf(adapterIndex);
        if (snapshot is not null) return snapshot.VendorId == 0x10DE;
        var identities = ReadAdapterIdentities();
        var adapter = identities.FirstOrDefault(candidate => candidate.Group == "Gpu" + adapterIndex.ToString("D4"))
            ?? (adapterIndex >= 0 && adapterIndex < identities.Count ? identities[adapterIndex] : null);
        var matching = adapter?.MatchingDeviceId ?? string.Empty;
        return matching.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
            || (adapter?.Description?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static GpuAdl.Snapshot? SnapshotOf(int adapterIndex)
    {
        try
        {
            // ADL 的 AdapterIndex 是它自己的枚举序号，和注册表编号不一定相同；
            // 用注册表里该适配器的 PnP 串去反查 ADL 快照。
            var identities = ReadAdapterIdentities();
            var adapter = identities.FirstOrDefault(candidate => candidate.Group == "Gpu" + adapterIndex.ToString("D4"))
                ?? (adapterIndex >= 0 && adapterIndex < identities.Count ? identities[adapterIndex] : null);
            return FindSnapshot(GpuAdl.ReadAll(), adapter?.MatchingDeviceId);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>单块显卡 + 单个分节的内容。</summary>
    public static List<HardwareItem> AdvancedFor(int adapterIndex, string category)
    {
        var items = new List<HardwareItem>();
        var caps = CapabilityProbe.Probe();
        GpuAdl.Snapshot? snapshot = null;
        try
        {
            snapshot = GpuAdl.ReadAll().FirstOrDefault(candidate => candidate.AdapterIndex == adapterIndex);
        }
        catch
        {
        }

        // 按注册表子键顺序（0000、0001…）取适配器，避免依赖 PnP 串匹配。
        var identities = ReadAdapterIdentities();
        var adapter = identities.FirstOrDefault(candidate => candidate.Group == "Gpu" + adapterIndex.ToString("D4"))
            ?? (adapterIndex >= 0 && adapterIndex < identities.Count ? identities[adapterIndex] : null)
            ?? identities.FirstOrDefault();
        // 注册表编号与 DXGI 枚举顺序不一定一致（DXGI 按“首选”排序），按名称反查 DXGI 序号。
        var dxgiIndex = DxgiIndexFor(adapter?.Description);

        // 以上面拿到的注册表适配器信息为准，缺了就用 ADL 的名称。
        var name = adapter?.Description ?? snapshot?.Name ?? "—";
        var matching = adapter?.MatchingDeviceId ?? snapshot?.PnpString;
        var group = category;

        switch (category)
        {
            case "AdvGeneral":
                // 顺序与 GPU-Z 的 General 分节一致。
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DriverDate", FormatDriverDate(DriverDateOf(adapterIndex, adapter?.DriverDate))));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DchDriver", DchDriver(adapterIndex)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.RegistryPath", RegistryPath(adapterIndex)));
                // 设备位置优先用 PnP 的 LocationInformation（ADL 的 BusNumber 在 APU 上不可靠）。
                var busId = PnpLocation(adapterIndex) ?? (IsNvidia(adapterIndex) ? NvidiaPciLocation() : null);
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DeviceLocation",
                    busId
                    ?? (snapshot is null
                        ? "—"
                        : string.Format("Bus {0}, Device {1}, Function {2}", snapshot.BusNumber, snapshot.DeviceNumber, snapshot.FunctionNumber))));
                // NVIDIA 的功耗限制可以用 nvidia-smi 直接读；AMD 需要 ADL Overdrive，当前未实现。
                var smi = IsNvidia(adapterIndex) ? NvidiaSmiValues() : null;
                var def = SmiPower(smi, "power.default_limit");
                var min = SmiPower(smi, "power.min_limit");
                var max = SmiPower(smi, "power.max_limit");
                // 笔记本 4070 的 power.limit 返回 N/A，此时按默认值（偏移 0%）展示。
                items.Add(new HardwareItem(group, "L.Hardware.Adv.PowerLimit",
                    def is not null ? "+0%" : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.PowerLimitRange",
                    min is not null && max is not null && def is not null && def.Value > 0
                        ? Math.Round((min.Value - def.Value) / def.Value * 100) + "% to +" + Math.Round((max.Value - def.Value) / def.Value * 100) + "%"
                        : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Ulps", Ulps(adapterIndex)));
                break;

            case "AdvBios":
            {
                // 合并后的 BIOS 分节：按厂商输出对应条目。VBIOS 内部字段（Build Date / Bootup Message /
                // Memory Support 等）要像 GPU-Z 那样读 ROM 才能拿到，这里读不到就留「—」。
                if (IsNvidia(adapterIndex))
                {
                    var vbios = NvidiaVbios(adapterIndex);
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosVersionRow",
                        string.IsNullOrWhiteSpace(vbios) ? "—" : vbios.ToUpperInvariant()));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BuildDate", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosMessage", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosBoardId", "—"));
                    var smiBios = NvidiaSmiValues();
                    var pMin = SmiPower(smiBios, "power.min_limit");
                    var pDef = SmiPower(smiBios, "power.default_limit");
                    var pMax = SmiPower(smiBios, "power.max_limit");
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosPowerMin", pMin is null ? "—" : pMin.Value.ToString("0.0") + " W"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosPowerDefault", pDef is null ? "—" : pDef.Value.ToString("0.0") + " W"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosPowerMax", pMax is null ? "—" : pMax.Value.ToString("0.0") + " W"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosPowerRange",
                        pMin is not null && pDef is not null && pMax is not null && pDef.Value > 0
                            ? Math.Round((pMin.Value - pDef.Value) / pDef.Value * 100) + "% to +" + Math.Round((pMax.Value - pDef.Value) / pDef.Value * 100) + "%"
                            : "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosMemorySupport", "—"));
                }
                else
                {
                    // AMD：Version / Part # / Build Date 分别来自 ADL 的 BIOS 结构，读不到再退回注册表串。
                    var biosFallback = snapshot is not null ? BiosText(snapshot, adapter?.BiosString) : adapter?.BiosString;
                    var version = string.IsNullOrWhiteSpace(snapshot?.BiosVersion) ? biosFallback : snapshot!.BiosVersion;
                    var partNumber = string.IsNullOrWhiteSpace(snapshot?.BiosPartNumber) ? biosFallback : snapshot!.BiosPartNumber;
                    // 部分 AMD 驱动只给 Part #，没有独立 VBIOS 版本号，此时不重复显示同一个串。
                    var versionText = string.IsNullOrWhiteSpace(version) || version == partNumber ? "—" : version;
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosVersionRow", versionText));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BuildDate",
                        string.IsNullOrWhiteSpace(snapshot?.BiosDate) ? "—" : snapshot!.BiosDate));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosPartNumber", string.IsNullOrWhiteSpace(partNumber) ? "—" : partNumber));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosGpu", Codename(partNumber ?? biosFallback)));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosBus", "PCI_EXPRESS"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BiosMemory",
                        snapshot is { MemorySizeMb: > 0 } ? snapshot.MemorySizeMb + " MB" : "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BootupMessage", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.FileName", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.Changelist", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.BuildNumber", "—"));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.ConfigFile", "—"));
                }
                break;
            }

            case "AdvResizableBar":
            {
                // BAR 状态与尺寸只能从 PCI 配置空间读（GPU-Z 自带内核驱动），用户态读不到的项一律留空。
                var unknown = Loc.Get("L.Hardware.Adv.NeedsPci");
                items.Add(new HardwareItem(group, "L.Hardware.Adv.BarState", unknown));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.BarHardware", unknown));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Above4G", unknown));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.BarInBios", unknown));
                // CsmState 返回“已禁用/已启用”，GPU-Z 的问法是「CSM disabled?」，这里统一成 Yes/No。
                var csm = CsmState();
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CsmState",
                    csm == "—" ? "—" : Loc.Get(csm == "已禁用" ? "L.Common.Yes" : "L.Common.No")));
                var gpt = GptBoot();
                items.Add(new HardwareItem(group, "L.Hardware.Adv.GptBoot",
                    gpt == "—" ? "—" : Loc.Get(gpt == "是" ? "L.Common.Yes" : "L.Common.No")));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Os64", Loc.Get(Environment.Is64BitOperatingSystem ? "L.Common.Yes" : "L.Common.No")));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.UefiBoot", FirmwareType()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DriverSupport", unknown));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.BarSize", unknown));
                break;
            }

            case "AdvWddm":
            {
                var wddm = Wddm(adapterIndex, dxgiIndex);
                items.Add(new HardwareItem(group, "L.Hardware.Adv.WddmVersion", wddm.Version));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.UmdDriver", wddm.UmdDriver));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DedicatedVideo", Bytes(wddm.DedicatedVideo)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DedicatedSystem", Megabytes(wddm.DedicatedSystem)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.SharedSystem", Bytes(wddm.SharedSystem)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Adapter", wddm.Adapter));
                items.Add(new HardwareItem(group, "L.Hardware.Gpu.BiosVersion", wddm.Bios));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Dac", wddm.Dac));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Chip", wddm.Chip));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.HardwareGpu", wddm.HardwareAcceleratedGpu));
                break;
            }

            case "AdvDxva":
            {
                var decoders = GraphicsCaps.VideoDecoders(dxgiIndex);
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DxvaState",
                    Loc.Get(decoders.Count > 0 ? "L.Common.Yes" : "L.Common.No")));
                foreach (var decoder in decoders)
                {
                    // GraphicsCaps 返回的 Guid 字段是「名称 + \t + GUID」，这里拆成两列。
                    var parts = decoder.Guid.Split('\t');
                    var decoderName = parts.Length > 0 ? parts[0] : "Unknown";
                    var decoderUuid = parts.Length > 1 ? parts[1] : decoder.Guid;
                    var if_ = decoder.Supported ? "1" : "0";
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.DecoderRow",
                        string.Join("\t", new[]
                        {
                            decoderName,
                            decoderUuid,
                            if_,
                            decoder.Resolutions.Count > 0 && decoder.Resolutions[0] ? "1" : "0",
                            decoder.Resolutions.Count > 1 && decoder.Resolutions[1] ? "1" : "0",
                            decoder.Resolutions.Count > 2 && decoder.Resolutions[2] ? "1" : "0",
                            decoder.Resolutions.Count > 3 && decoder.Resolutions[3] ? "1" : "0",
                            decoder.Resolutions.Count > 4 && decoder.Resolutions[4] ? "1" : "0",
                        })));
                }
                break;
            }

            case "AdvDx9":
            {
                var caps9 = GraphicsCaps.D3D9(dxgiIndex);
                if (caps9 is null)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.Dx9Unavailable", Loc.Get("L.Hardware.Adv.Dx9Unavailable")));
                    break;
                }

                // 分节标题用 "H:" 前缀，渲染时显示为小标题行。
                void Head(string key) => items.Add(new HardwareItem(group, "H:L.Hardware.Dx9." + key, string.Empty));
                void Row(string key, string value) => items.Add(new HardwareItem(group, "L.Hardware.Dx9." + key, value));
                string YesNo(int bit, uint value) => Loc.Get((value & (uint)bit) != 0 ? "L.Common.Yes" : "L.Common.No");
                string Cmp(uint comps, int cmpBit) => Loc.Get((comps & (1u << cmpBit)) != 0 ? "L.Common.Yes" : "L.Common.No");

                Head("SecGeneral");
                Row("AdapterIndex", "0");
                Row("VertexShaderVersion", ShaderVersion(caps9.VertexShaderVersion));
                Row("PixelShaderVersion", ShaderVersion(caps9.PixelShaderVersion));

                Head("SecTextureLimits");
                Row("MaxTextureWidth", caps9.MaxTextureWidth.ToString());
                Row("MaxTextureHeight", caps9.MaxTextureHeight.ToString());
                Row("MaxVolumeExtent", caps9.MaxVolumeExtent.ToString());
                Row("MaxTextureRepeat", caps9.MaxTextureRepeat.ToString());
                Row("MaxAspectRatio", caps9.MaxTextureAspectRatio.ToString());
                Row("MaxAnisotropy", caps9.MaxAnisotropy.ToString());
                Row("MaxBlendStages", caps9.MaxTextureBlendStages.ToString());
                Row("MaxSimultaneousTextures", caps9.MaxSimultaneousTextures.ToString());

                Head("SecLimits");
                Row("MaxActiveLights", caps9.MaxActiveLights.ToString());
                Row("MaxClipPlanes", caps9.MaxUserClipPlanes.ToString());
                Row("MaxBlendMatrices", caps9.MaxVertexBlendMatrices.ToString());
                Row("MaxPointSize", caps9.MaxPointSize.ToString("0.0"));
                Row("MaxPrimitives", caps9.MaxPrimitiveCount.ToString());
                Row("MaxStreams", caps9.MaxStreams.ToString());
                Row("MaxStreamStride", caps9.MaxStreamStride.ToString());
                Row("MaxVertexShaderConst", caps9.MaxVertexShaderConst.ToString());
                Row("MaxRenderTargets", caps9.MaxSimultaneousRt.ToString());

                Head("SecCaps");
                Row("ReadScanline", YesNo(0x00020000, caps9.Caps));
                Row("OverlayDdi", YesNo(0x00000800, caps9.Caps));
                Row("AutogenMipmap", YesNo(0x40000000, caps9.Caps2));
                Row("CalibrateGamma", YesNo(0x00100000, caps9.Caps2));
                Row("ShareResource", YesNo(unchecked((int)0x80000000), caps9.Caps2));
                Row("ManageResource", YesNo(0x10000000, caps9.Caps2));
                Row("DynamicTextures", YesNo(0x20000000, caps9.Caps2));
                Row("FullscreenGamma", YesNo(0x00020000, caps9.Caps2));
                Row("FlipDiscardAlpha", YesNo(0x00000020, caps9.Caps3));
                Row("CopyToVidmem", YesNo(0x00000100, caps9.Caps3));
                Row("CopyToSysmem", YesNo(0x00000200, caps9.Caps3));
                Row("DxvaHdDdi", YesNo(0x00000400, caps9.Caps3));
                Row("WindowedSrgb", YesNo(0x00000080, caps9.Caps3));

                var intervals = new List<string>();
                if ((caps9.PresentationIntervals & 0x80000000) != 0) intervals.Add(Loc.Get("L.Hardware.Dx9.IntervalImmediate"));
                if ((caps9.PresentationIntervals & 0x1) != 0) intervals.Add(Loc.Get("L.Hardware.Dx9.IntervalOne"));
                if ((caps9.PresentationIntervals & 0x2) != 0) intervals.Add(Loc.Get("L.Hardware.Dx9.IntervalTwo"));
                if ((caps9.PresentationIntervals & 0x4) != 0) intervals.Add(Loc.Get("L.Hardware.Dx9.IntervalThree"));
                if ((caps9.PresentationIntervals & 0x8) != 0) intervals.Add(Loc.Get("L.Hardware.Dx9.IntervalFour"));
                Row("PresentationIntervals", intervals.Count == 0 ? "—" : string.Join(", ", intervals));
                Row("HardwareCursor", Loc.Get((caps9.CursorCaps & 0x1) != 0 ? "L.Hardware.Dx9.CursorHighRes" : "L.Hardware.Dx9.CursorLowRes"));

                Head("SecDeviceCaps");
                Row("BlitSysToNonlocal", YesNo(0x00020000, caps9.DevCaps));
                Row("RenderAfterFlip", YesNo(0x00000800, caps9.DevCaps));
                Row("DirectX5", YesNo(0x00002000, caps9.DevCaps));
                Row("DirectX7", YesNo(0x00008000, caps9.DevCaps));
                Row("DrawPrimitiveAware", YesNo(0x00000400, caps9.DevCaps));
                Row("ExecuteSysmem", YesNo(0x00000010, caps9.DevCaps));
                Row("ExecuteVidmem", YesNo(0x00000020, caps9.DevCaps));
                Row("HwRasterization", YesNo(0x00080000, caps9.DevCaps));
                Row("HwTnL", YesNo(0x00010000, caps9.DevCaps));
                Row("NPatches", YesNo(0x01000000, caps9.DevCaps));
                Row("HwRasterShadeTnL", YesNo(0x00080000 | 0x00010000, caps9.DevCaps));
                Row("QuinticBezier", YesNo(0x00200000, caps9.DevCaps));
                Row("RectTriPatches", YesNo(0x00400000, caps9.DevCaps));
                Row("UncachedPatches", YesNo(0x00800000, caps9.DevCaps));
                Row("SeparateTextureMemories", YesNo(0x00004000, caps9.DevCaps));
                Row("TexturesFromSysmem", YesNo(0x00000100, caps9.DevCaps));
                Row("TexturesFromVidmem", YesNo(0x00000200, caps9.DevCaps));
                Row("TnLVerticesSysmem", YesNo(0x00000040, caps9.DevCaps));
                Row("TnLVerticesVidmem", YesNo(0x00000080, caps9.DevCaps));

                Head("SecRasterCaps");
                Row("AnisotropicFiltering", YesNo(0x00020000, caps9.RasterCaps));
                Row("ColorPerspective", YesNo(0x00400000, caps9.RasterCaps));
                Row("Dithering", YesNo(0x00000001, caps9.RasterCaps));
                Row("DepthBias", YesNo(0x04000000, caps9.RasterCaps));
                Row("RangeFog", YesNo(0x00010000, caps9.RasterCaps));
                Row("LookupFog", YesNo(0x00000100, caps9.RasterCaps));
                Row("VertexFog", YesNo(0x00000080, caps9.RasterCaps));
                Row("LodBias", YesNo(0x00002000, caps9.RasterCaps));
                Row("MultisampleToggle", YesNo(0x08000000, caps9.RasterCaps));
                Row("ScissorTest", YesNo(0x01000000, caps9.RasterCaps));
                Row("SlopeDepthBias", YesNo(0x02000000, caps9.RasterCaps));
                Row("WBuffer", YesNo(0x00040000, caps9.RasterCaps));
                Row("WFog", YesNo(0x00100000, caps9.RasterCaps));
                Row("ZBufferlessHsr", YesNo(0x00008000, caps9.RasterCaps));
                Row("ZFog", YesNo(0x00200000, caps9.RasterCaps));
                Row("ZTest", YesNo(0x00000010, caps9.RasterCaps));

                Head("SecTextureCaps");
                Row("AlphaTexturePixels", YesNo(0x00000004, caps9.TextureCaps));
                Row("AlphaFromPalette", YesNo(0x00000008, caps9.TextureCaps));
                Row("CubeTextures", YesNo(0x00000200, caps9.TextureCaps));
                Row("CubePow2", YesNo(0x00040000, caps9.TextureCaps));
                Row("MipmappedCube", YesNo(0x00010000, caps9.TextureCaps));
                Row("MipmappedTextures", YesNo(0x00000400, caps9.TextureCaps));
                Row("MipmappedVolume", YesNo(0x00000800, caps9.TextureCaps));
                Row("ConditionalPow2", YesNo(0x00008000, caps9.TextureCaps));
                Row("ProjectedBumpEnv", YesNo(0x00000010, caps9.TextureCaps));
                Row("PerspectiveCorrection", YesNo(0x00000001, caps9.TextureCaps));
                Row("Pow2Required", YesNo(0x00000002, caps9.TextureCaps));
                Row("ProjectedTransform", YesNo(0x00000010, caps9.TextureCaps));
                Row("SquareOnly", YesNo(0x00000020, caps9.TextureCaps));
                Row("RepeatNotScaled", YesNo(0x00000040, caps9.TextureCaps));
                Row("VolumeTextures", YesNo(0x00002000, caps9.TextureCaps));
                Row("VolumePow2", YesNo(0x00080000, caps9.TextureCaps));

                Head("SecShaderCaps");
                Row("AlphaGouraud", YesNo(0x00004000, caps9.ShadeCaps));
                Row("ColorGouraud", YesNo(0x00000008, caps9.ShadeCaps));
                Row("FogGouraud", YesNo(0x00080000, caps9.ShadeCaps));
                Row("SpecularGouraud", YesNo(0x00000200, caps9.ShadeCaps));

                Head("SecSourceBlend");
                foreach (var (key, bit) in BlendRows) Row(key, YesNo(bit, caps9.SrcBlendCaps));
                Head("SecDestBlend");
                foreach (var (key, bit) in BlendRows) Row(key, YesNo(bit, caps9.DestBlendCaps));

                Head("SecZCmp");
                foreach (var (key, bit) in CmpRows) Row(key, Cmp(caps9.ZCmpCaps, bit));
                Head("SecAlphaCmp");
                foreach (var (key, bit) in CmpRows) Row(key, Cmp(caps9.AlphaCmpCaps, bit));
                break;
            }

            case "AdvDx10":
            {
                // D3D10 设备在混合显卡上常常建不出来；用该适配器的 D3D11 特性级别反推（10.1 即可报告 10.1）。
                var level10 = GraphicsCaps.D3D11Level(dxgiIndex);
                var supports10 = level10 is "10.0" or "10.1" or "11.0" or "11.1";
                var feature10 = supports10 ? (level10 is "10.1" or "11.0" or "11.1" ? "10.1" : "10.0") : Loc.Get("L.Common.No");
                items.Add(new HardwareItem(group, "L.Hardware.Adv.Supported", Loc.Get(supports10 ? "L.Common.Yes" : "L.Common.No")));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.FeatureLevel", feature10));
                break;
            }

            case "AdvDx11":
            {
                // 顺序完全照 GPU-Z 的 DirectX 11 分节（pro\GPU-Z\DirectX 11.txt）。
                var level11 = GraphicsCaps.D3D11Level(dxgiIndex);
                var f11 = GraphicsCaps.D3D11(dxgiIndex);
                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.SecGeneral", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.FeatureLevel", level11 ?? Loc.Get("L.Common.No")));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DriverConcurrentCreates", YesNo(f11?.ConcurrentCreates)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DriverCommandLists", YesNo(f11?.CommandLists)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DoublePrecision", YesNo(f11?.DoublePrecision)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ComputeShaders", ComputeShaderLevel(level11)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.Sec111", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.FeatureLevel11_1", YesNo(f11?.FeatureLevel11_1)));
                string[] optionKeys =
                [
                    "LogicOps", "UavOnlyForced", "DiscardSupported", "NewCopySemantics", "ClearViewSupported",
                    "CopyWithOverlap", "CbPartialUpdate", "CbOffsetting", "MapNoOverwriteCb", "MapNoOverwriteSrv",
                    "MultisampleRtv", "Sad4", "Fma", "ExtendedResourceSharing",
                ];
                for (var index = 0; index < optionKeys.Length; index++)
                {
                    var value = f11 is not null && index < f11.Options.Count && f11.Options[index];
                    items.Add(new HardwareItem(group, "L.Hardware.Adv." + optionKeys[index], YesNo(f11 is null ? null : value)));
                }
                items.Add(new HardwareItem(group, "L.Hardware.Adv.TileBased", YesNo(f11?.TileBased)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.ShaderMinPrecision", f11 is null ? "—" : f11.MinPrecision16 ? "16-Bit" : Loc.Get("L.Common.No")));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.AllStagesMinPrecision", f11 is null ? "—" : f11.AllStagesMinPrecision16 ? "16-Bit" : Loc.Get("L.Common.No")));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.Sec112", string.Empty));
                var has112 = f11 is not null && (f11.TiledTier > 0 || f11.MinMaxFiltering || f11.MapOnDefaultBuffers);
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.Supported", YesNo(has112)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.TiledResources", TierOf(f11?.TiledTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.MinMaxFiltering", YesNo(f11?.MinMaxFiltering)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.ClearViewDepth", YesNo(f11?.ClearViewDepth)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.MapDefaultBuffers", YesNo(f11?.MapOnDefaultBuffers)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.DataMarker", YesNo(f11?.MarkerSupport)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.Sec113", string.Empty));
                var has113 = f11 is not null && (f11.Rovs || f11.TypedUavExtra || f11.MapOnDefaultTextures || f11.StandardSwizzle);
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.Supported", YesNo(has113)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.PsStencilRef", YesNo(f11?.PsStencilRef)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.TypedUavExtra", YesNo(f11?.TypedUavExtra)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.Rovs", YesNo(f11?.Rovs)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ConservativeRaster", TierOf(f11?.ConservativeTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.TiledResources", TierOf(f11?.TiledTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.MapDefaultTextures", YesNo(f11?.MapOnDefaultTextures)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.StandardSwizzle", YesNo(f11?.StandardSwizzle)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.UnifiedMemory", YesNo(f11?.UnifiedMemory)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.Sec114", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.Supported", YesNo(f11 is null ? null : f11.VpRtWithoutGs)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.VpRtArrayIndex", YesNo(f11?.VpRtWithoutGs)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx11.Sec115", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.Supported", YesNo(f11 is null ? null : f11.SharedResourceTier >= 1)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx11.ShareNv12", YesNo(f11 is null ? null : f11.SharedResourceTier >= 1)));
                break;
            }

            case "AdvDx12":
            {
                // 顺序完全照 GPU-Z 的 DirectX 12 分节（pro\GPU-Z\DirectX 12.txt）。
                var level12 = GraphicsCaps.D3D12Level();
                var f12 = GraphicsCaps.D3D12(dxgiIndex);
                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecGeneral", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.FeatureLevel", level12 ?? Loc.Get("L.Common.No")));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecArchitecture", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ShaderModel", f12?.ShaderModel ?? "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.TileBased", YesNo(f12?.TileBased)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.UmaSupported", YesNo(f12?.Uma)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CacheCoherentUma", YesNo(f12?.CacheCoherentUma)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.IsolatedMmu", YesNo(f12?.IsolatedMmu)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VaProcess", f12 is null || f12.MaxVaProcess == 0 ? "—" : f12.MaxVaProcess.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VaResource", f12 is null || f12.MaxVaResource == 0 ? "—" : f12.MaxVaResource.ToString()));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecRaytracing", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Supported", TierName(f12?.RaytracingTier)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecVrs", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Supported", TierName(f12?.VrsTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VrsAdditional", YesNo(f12?.AdditionalShadingRates)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VrsPerPrimitive", YesNo(f12?.PerPrimitiveVrs)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VrsTile", f12 is null || f12.VrsTileSize == 0 ? "—" : f12.VrsTileSize + " × " + f12.VrsTileSize));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecShaderCache", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ShaderCacheSinglePso", YesNo(f12?.SinglePso)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ShaderCachePipelineLibrary", YesNo(f12?.PipelineLibrary)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ShaderCacheMemory", YesNo(f12?.CacheInMemory)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ShaderCacheDisk", YesNo(f12?.CacheOnDisk)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecMesh", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Supported", TierName(f12?.MeshShaderTier)));

                items.Add(new HardwareItem(group, "H:L.Hardware.Dx12.SecCapabilities", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.DoublePrecisionOps", YesNo(f12?.DoublePrecisionOps)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.LogicOps", YesNo(f12?.OutputMergerLogicOp)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.PsStencilRef", YesNo(f12?.PsStencilRef)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.TypedUav", YesNo(f12?.TypedUav)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Rovs", YesNo(f12?.Rovs)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Swizzle64", YesNo(f12?.StandardSwizzle64)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.CrossAdapterRowMajor", YesNo(f12?.CrossAdapterRowMajor)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.VpRtNoGs", YesNo(f12?.VpRtNoGs)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.MinPrecision", f12 is null ? "—" : (f12.MinPrecision & 0x1) != 0 ? "16-bit" : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.TiledResources", TierOf(f12?.TiledResourcesTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.ResourceBindings", TierOf(f12?.ResourceBindingTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.ConservativeRaster", TierOf(f12?.ConservativeTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.CrossNode", TierOf(f12?.CrossNodeTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.ResourceHeap", TierOf(f12?.HeapTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.WaveOps", YesNo(f12?.WaveOps)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.WaveLanes", f12 is null || f12.WaveLaneMax == 0 ? "—" : f12.WaveLaneMin + " to " + f12.WaveLaneMax));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.TotalLanes", f12 is null || f12.TotalLanes == 0 ? "—" : f12.TotalLanes.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.ExpandedStates", YesNo(f12?.ExpandedStates)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Int64Ops", YesNo(f12?.Int64Ops)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.DepthBounds", YesNo(f12?.DepthBounds)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.SamplePositions", TierOf(f12?.ProgrammableSampleTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Barycentrics", YesNo(f12?.Barycentrics)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.CastTyped", YesNo(f12?.CastFullyTyped)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.CopyQueueTimestamps", YesNo(f12?.CopyQueueTimestamps)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.ViewInstancing", TierOf(f12?.ViewInstancingTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.WriteBufferLists", "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.ReservedBuffer", "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.Native16Bit", YesNo(f12?.Native16Bit)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.SharedResources", TierOf(f12?.SharedResourceCompatTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.RenderPasses", TierOf(f12?.RenderPassesTier)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.SrvOnlySparse", YesNo(f12?.SrvOnlyTier3)));
                items.Add(new HardwareItem(group, "L.Hardware.Dx12.BackgroundProcessing", YesNo(f12?.BackgroundProcessing)));
                break;
            }

            case "AdvOpenCL":
            {
                var rows = GraphicsCaps.OpenClItems(adapterIndex, adapter?.Description);
                if (rows.Count == 0)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.DxState", caps.OpenCL));
                    break;
                }
                // 顺序与 GPU-Z 的 OpenCL 分节一致；取不到的项在数据层就是「—」。
                foreach (var (labelKey, value) in rows)
                {
                    items.Add(new HardwareItem(group, labelKey, value));
                }
                break;
            }

            case "AdvVulkan":
            {
                // 每个适配器单独取物理设备（实例级 vkEnumerateInstanceVersion 只作兜底）。
                var vulkanDevice = GraphicsCaps.Vulkan(dxgiIndex);
                if (vulkanDevice is null)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.ApiVersion", caps.Vulkan));
                    break;
                }
                string Version(uint value) => ((value >> 22) & 0x7F) + "." + ((value >> 12) & 0x3FF) + "." + (value & 0xFFF);
                string DriverVersion(uint value) => vulkanDevice.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                    ? ((value >> 22) & 0x3FF) + "." + ((value >> 14) & 0xFF) + "." + ((value >> 6) & 0xFF) + "." + (value & 0x3F)
                    : ((value >> 22) & 0x3FF) + "." + ((value >> 12) & 0x3FF) + "." + (value & 0xFFF);
                var deviceType = vulkanDevice.DeviceType switch
                {
                    1 => "Integrated GPU",
                    2 => "Discrete GPU",
                    3 => "Virtual GPU",
                    4 => "CPU",
                    _ => "Other",
                };
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkVersion", Version(vulkanDevice.ApiVersion)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkDriver", DriverVersion(vulkanDevice.DriverVersion)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkDevice", vulkanDevice.Name));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkDeviceType", deviceType));
                string YesNo(bool value) => Loc.Get(value ? "L.Common.Yes" : "L.Common.No");
                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionSparse", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkSparseSingle2D", YesNo(vulkanDevice.SparseSingleSample2D)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkSparseMulti2D", YesNo(vulkanDevice.SparseMultiSample2D)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkSparse3D", YesNo(vulkanDevice.Sparse3DStandard)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkSparseAligned", YesNo(vulkanDevice.SparseResidencyAlignedMip)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkSparseStrict", YesNo(vulkanDevice.SparseResidencyNonResidentStrict)));
                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionMemory", string.Empty));
                var memoryIndex = 0;
                foreach (var entry in vulkanDevice.MemoryTypes)
                {
                    var flags = new List<string>();
                    if ((entry.Flags & 0x1) != 0) flags.Add("Device-Local");
                    if ((entry.Flags & 0x2) != 0) flags.Add("Host-Visible");
                    if ((entry.Flags & 0x4) != 0) flags.Add("Host-Coherent");
                    if ((entry.Flags & 0x8) != 0) flags.Add("Host-Cached");
                    if ((entry.Flags & 0x10) != 0) flags.Add("Lazily-Allocated");
                    if ((entry.Flags & 0x20) != 0) flags.Add("Protected");
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkHeap",
                        "Memory " + (++memoryIndex) + "\t" + (entry.Size / 1024 / 1024) + " MB\t" + (flags.Count == 0 ? "—" : string.Join(", ", flags))));
                }

                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionQueues", string.Empty));
                var family = 0;
                foreach (var queue in vulkanDevice.Queues)
                {
                    var capabilities = new List<string>();
                    if ((queue.Flags & 0x1) != 0) capabilities.Add("Graphics");
                    if ((queue.Flags & 0x2) != 0) capabilities.Add("Compute");
                    if ((queue.Flags & 0x4) != 0) capabilities.Add("Transfer");
                    if ((queue.Flags & 0x8) != 0) capabilities.Add("Sparse Resources");
                    if ((queue.Flags & 0x10) != 0) capabilities.Add("Protected");
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkQueueFamily",
                        "Family " + (++family) + " Capabilities\t" + (capabilities.Count == 0 ? "—" : string.Join(", ", capabilities))));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkQueueFamily", "Family " + family + " Queue Count\t" + queue.QueueCount));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkQueueFamily", "Family " + family + " Timestamp Bits\t" + queue.TimestampBits));
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkQueueFamily",
                        "Family " + family + " Image Transfer Granularity\t" + queue.GranularityW + " x " + queue.GranularityH + " x " + queue.GranularityD));
                }

                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionFeatures", string.Empty));
                foreach (var feature in vulkanDevice.Features)
                {
                    items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkFeature:" + feature.Name, YesNo(feature.Value)));
                }

                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionInstanceExtensions", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkCount", vulkanDevice.InstanceExtensions.Count.ToString()));
                foreach (var extension in vulkanDevice.InstanceExtensions)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkExtension", extension.Name + "\t" + extension.Version));
                }

                items.Add(new HardwareItem(group, "H:L.Hardware.Adv.VkSectionDeviceExtensions", string.Empty));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.VkCount", vulkanDevice.DeviceExtensions.Count.ToString()));
                foreach (var extension in vulkanDevice.DeviceExtensions)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.VkExtension", extension.Name + "\t" + extension.Version));
                }
                break;
            }

            case "AdvCuda":
            {
                // 与 GPU-Z 的 CUDA 分节对齐；能通过 nvcuda 驱动 API 读到的填实，读不到的留「—」。
                var cuda = CudaProbe.Read(NvidiaOrdinal(adapterIndex));
                if (cuda is null)
                {
                    items.Add(new HardwareItem(group, "L.Hardware.Adv.Unverified", "—"));
                    break;
                }
                var coresPerSm = cuda.Major switch
                {
                    8 => 128,
                    7 => 64,
                    6 => 64,
                    5 => 128,
                    _ => 0,
                };
                var capability = cuda.Major + "." + cuda.Minor;
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaDeviceName", cuda.Name));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaComputeCapability", capability));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaProcessorCount", cuda.MultiProcessors.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaCoresPerProcessor", coresPerSm > 0 ? coresPerSm.ToString() : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaGpuClock", (cuda.ClockKhz / 1000.0).ToString("0.0") + " MHz"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMemoryClock", (cuda.MemoryClockKhz / 1000.0).ToString("0.0") + " MHz"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaBusWidth", cuda.BusWidth.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaL2Cache", (cuda.L2Cache / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaL2Persist",
                    cuda.PersistingL2 > 0 ? "up to " + (cuda.PersistingL2 / 1024 / 1024) + " MB" : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaGlobalMemory", (cuda.GlobalMemory / 1024 / 1024) + " MB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaAsyncEngines", cuda.AsyncEngines.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaSpDpRatio", cuda.Major >= 8 ? "1:64" : "—"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaEcc", YesNo(cuda.EccEnabled != 0)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaTcc", YesNo(cuda.TccDriver != 0)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaComputeMode", cuda.ComputeMode == 0 ? "Default" : cuda.ComputeMode.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaIntegrated", YesNo(cuda.Integrated != 0)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMapHost", YesNo(cuda.CanMapHostMemory != 0)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaThreadsPerSm", cuda.MaxThreadsPerMultiProcessor.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaShmemPerSm", (cuda.MaxSharedPerMultiProcessor / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaBlocksPerSm", cuda.MaxBlocksPerMultiProcessor.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMaxBlockSize",
                    cuda.MaxBlockX + " x " + cuda.MaxBlockY + " x " + cuda.MaxBlockZ));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMaxThreadsPerBlock", cuda.MaxThreadsPerBlock.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaShmemPerBlock", (cuda.MaxSharedPerBlock / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaShmemPerBlockOptin", (cuda.MaxSharedPerBlockOptin / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMaxGridSize",
                    cuda.MaxGridX + " x " + cuda.MaxGridY + " x " + cuda.MaxGridZ));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaRegistersPerBlock", cuda.MaxRegistersPerBlock.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaRegistersPerSm", cuda.MaxRegistersPerMultiProcessor.ToString()));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaConstantMemory", (cuda.TotalConstant / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaWarpSize", cuda.WarpSize + " Threads"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaMaxPitch", (cuda.MaxPitch / 1024) + " KB"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaTextureAlignment", cuda.TextureAlignment + " Bytes"));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaGpuOverlap", YesNo(cuda.GpuOverlap != 0)));
                items.Add(new HardwareItem(group, "L.Hardware.Adv.CudaKernelTimeout", YesNo(cuda.KernelTimeout != 0)));
                break;
            }

            case "AdvDlss":
                items.Add(new HardwareItem(group, "L.Hardware.Adv.DlssVersion", DlssVersion()));
                break;
        }

        if (items.Count == 0) items.Add(new HardwareItem(group, "L.Hardware.Adv.Unverified", "—"));
        return items;
    }

    /// <summary>NVIDIA 显卡在 CUDA 里的序号（0 起），按注册表里的 NVIDIA 适配器顺序计算。</summary>
    private static int NvidiaOrdinal(int adapterIndex)
    {
        var identities = ReadAdapterIdentities();
        var ordinal = 0;
        for (var index = 0; index < identities.Count; index++)
        {
            var matching = identities[index].MatchingDeviceId ?? string.Empty;
            var isNvidia = matching.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);
            if (index == adapterIndex) return isNvidia ? ordinal : -1;
            if (isNvidia) ordinal++;
        }
        return -1;
    }

    /// <summary>VBIOS 版本：nvidia-smi 的 vbios_version 与 GPU-Z 显示一致（如 95.06.1E.00.89）。</summary>
    private static string? NvidiaVbios(int adapterIndex)
    {
        var ordinal = NvidiaOrdinal(adapterIndex);
        if (ordinal < 0) return null;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                "--query-gpu=vbios_version --format=csv,noheader")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(4000);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return ordinal < lines.Length ? lines[ordinal].Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>驱动日期：优先用注册表里的 DriverDate，取不到时用适配器记录里的值。</summary>
    private static string? DriverDateOf(int adapterIndex, string? fallback)
    {
        try
        {
            using var sub = GpuClassKey(adapterIndex);
            if (sub?.GetValue("DriverDate") is string date && date.Length >= 10) return date;
        }
        catch
        {
        }
        return fallback;
    }

    private static string RegistryPath(int adapterIndex)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key is null) return "—";
            var names = key.GetSubKeyNames().Where(name => name.Length == 4 && name.All(char.IsDigit)).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (adapterIndex < names.Length) return @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\" + names[adapterIndex];
        }
        catch
        {
        }
        return "—";
    }

    private const string GpuClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>显示适配器（0000/0001…）的 Class 子键。</summary>
    private static Microsoft.Win32.RegistryKey? GpuClassKey(int adapterIndex = 0)
    {
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(GpuClassPath);
            return root?.OpenSubKey(adapterIndex.ToString("D4"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Class 根键（下面挂着 0000/0001…）。</summary>
    private static Microsoft.Win32.RegistryKey? GpuClassRoot()
    {
        try
        {
            return Microsoft.Win32.Registry.LocalMachine.OpenSubKey(GpuClassPath);
        }
        catch
        {
            return null;
        }
    }

    private static string DchDriver(int adapterIndex)
    {
        using var key = GpuClassKey(adapterIndex);
        return Loc.Get(key?.GetValue("DCHUVen") is not null ? "L.Common.Yes" : "L.Common.No");
    }

    private static string Ulps(int adapterIndex)
    {
        using var key = GpuClassKey(adapterIndex);
        if (key?.GetValue("EnableUlps") is int value) return Loc.Get(value == 0 ? "L.Hardware.Adv.UlpsDisabled" : "L.Hardware.Adv.UlpsEnabled");
        return Loc.Get("L.Hardware.Adv.UlpsUnsupported");
    }

    private static string CsmState() => FirmwareType() == "UEFI" ? "已禁用" : "已启用";

    private static string GptBoot()
    {
        try
        {
            var info = new System.IO.DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:");
            // Windows 安装在 NTFS 且固件为 UEFI 时，系统盘必然是 GPT。
            return FirmwareType() == "UEFI" && info.DriveFormat == "NTFS" ? "是" : "—";
        }
        catch
        {
            return "—";
        }
    }

    /// <summary>WDDM 分节按显卡渲染：内存来自 DXGI 的该适配器，UMD/BIOS 来自该适配器的注册表子键。</summary>
    private static GraphicsCaps.WddmInfo Wddm(int adapterIndex, int dxgiIndex)
    {
        var adapter = GraphicsCaps.AdapterAt(dxgiIndex);
        var isNvidia = IsNvidia(adapterIndex);
        var umd = "—";
        var bios = "—";
        using (var key = AdapterClassKey(adapterIndex))
        {
            if (key?.GetValue("UserModeDriverName") is string[] umdNames && umdNames.Length > 0) umd = umdNames[0];
            else if (key?.GetValue("InstalledDisplayDrivers") is string drivers) umd = drivers;
            if (key?.GetValue("HardwareInformation.BiosString") is byte[] raw)
            {
                var text = System.Text.Encoding.Unicode.GetString(raw).Trim('\0', ' ');
                if (text.Length > 0) bios = text;
            }
        }
        if (isNvidia && NvidiaVbios(adapterIndex) is { Length: > 0 } vbios)
        {
            // GPU-Z 在 WDDM 页把 NVIDIA VBIOS 显示成「Version + 十六进制串」。
            bios = "Version" + vbios.ToLowerInvariant();
        }
        var dac = isNvidia ? "Integrated RAMDAC" : Loc.Get("L.Hardware.Adv.InternalDac");
        var chip = isNvidia ? adapter?.Name ?? "—" : Codename(bios);
        return new GraphicsCaps.WddmInfo(WddmVersion(), umd,
            adapter?.DedicatedVideo ?? 0, adapter?.DedicatedSystem ?? 0, adapter?.SharedSystem ?? 0,
            adapter?.Name ?? "—", bios, dac, chip, HagsState());
    }

    private static Dictionary<string, string>? _nvidiaSmi;

    /// <summary>一次 nvidia-smi 查询，返回 power.limit 等键值；非 NVIDIA 或无驱动时为空。</summary>
    private static Dictionary<string, string>? NvidiaSmiValues()
    {
        if (_nvidiaSmi is not null) return _nvidiaSmi.Count > 0 ? _nvidiaSmi : null;
        _nvidiaSmi = [];
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("nvidia-smi",
                "--query-gpu=power.default_limit,power.min_limit,power.max_limit,pci.bus_id --format=csv,noheader,nounits")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            var line = output.Split(new[] { (char)10 }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (line is null) return null;
            var parts = line.Split(',').Select(part => part.Trim()).ToArray();
            var keys = new[] { "power.default_limit", "power.min_limit", "power.max_limit", "pci.bus_id" };
            for (var index = 0; index < Math.Min(keys.Length, parts.Length); index++) _nvidiaSmi[keys[index]] = parts[index];
        }
        catch
        {
            return null;
        }
        return _nvidiaSmi.Count > 0 ? _nvidiaSmi : null;
    }

    /// <summary>从 PnP 设备节点的 LocationInformation（"PCI bus 3, device 0, function 0"）取位置。</summary>
    private static string? PnpLocation(int adapterIndex)
    {
        try
        {
            using var key = GpuClassKey(adapterIndex);
            var matching = key?.GetValue("MatchingDeviceId") as string;
            if (string.IsNullOrWhiteSpace(matching)) return null;
            // MatchingDeviceId 形如 PCI\VEN_1002&DEV_15BF&SUBSYS_…&REV_C1，取前两段去 Enum\PCI 下找实例。
            var parts = matching.Split('\\');
            var family = parts.Length > 1 ? parts[1].ToUpperInvariant() : matching.ToUpperInvariant();
            var head = string.Join("&", family.Split('&').Take(2));
            using var pci = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            var instanceName = pci?.GetSubKeyNames().FirstOrDefault(name => name.StartsWith(head, StringComparison.OrdinalIgnoreCase));
            if (instanceName is null) return null;
            using var familyKey = pci!.OpenSubKey(instanceName);
            var childName = familyKey?.GetSubKeyNames().FirstOrDefault();
            if (childName is null) return null;
            using var node = familyKey!.OpenSubKey(childName);
            if (node?.GetValue("LocationInformation") is not string text) return null;
            var bus = System.Text.RegularExpressions.Regex.Match(text, @"bus\s+(\d+)");
            var device = System.Text.RegularExpressions.Regex.Match(text, @"device\s+(\d+)");
            var function = System.Text.RegularExpressions.Regex.Match(text, @"function\s+(\d+)");
            if (!bus.Success || !device.Success || !function.Success) return null;
            return string.Format("Bus {0}, Device {1}, Function {2}", bus.Groups[1].Value, device.Groups[1].Value, function.Groups[1].Value);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>nvidia-smi 的 pci.bus_id（00000000:01:00.0）转成「Bus 1, Device 0, Function 0」。</summary>
    private static string? NvidiaPciLocation()
    {
        var smi = NvidiaSmiValues();
        if (smi is null || !smi.TryGetValue("pci.bus_id", out var raw)) return null;
        var tail = raw.Split(':');
        if (tail.Length < 3) return null;
        var deviceFunction = tail[2].Split('.');
        if (deviceFunction.Length < 2) return null;
        if (!int.TryParse(tail[1], System.Globalization.NumberStyles.HexNumber, null, out var bus)) return null;
        if (!int.TryParse(deviceFunction[0], System.Globalization.NumberStyles.HexNumber, null, out var device)) return null;
        if (!int.TryParse(deviceFunction[1], System.Globalization.NumberStyles.HexNumber, null, out var function)) return null;
        return string.Format("Bus {0}, Device {1}, Function {2}", bus, device, function);
    }

    private static double? SmiPower(Dictionary<string, string>? smi, string key)
        => smi is not null && smi.TryGetValue(key, out var text)
            && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    /// <summary>按适配器名称找 DXGI 枚举序号（顺序可能与注册表不同）。</summary>
    private static int DxgiIndexFor(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return 0;
        for (var index = 0; index < 8; index++)
        {
            var candidate = GraphicsCaps.AdapterAt(index);
            if (candidate is null) continue;
            if (string.Equals(candidate.Name, description, StringComparison.OrdinalIgnoreCase)) return index;
            if (candidate.Name.Contains(description, StringComparison.OrdinalIgnoreCase)
                || description.Contains(candidate.Name, StringComparison.OrdinalIgnoreCase)) return index;
        }
        return 0;
    }

    private static Microsoft.Win32.RegistryKey? AdapterClassKey(int adapterIndex) => GpuClassKey(adapterIndex);

    /// <summary>硬件加速 GPU 计划（HwSchMode=2 为开）。</summary>
    private static string HagsState()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEMCurrentControlSetGraphicsDrivers");
            if (key?.GetValue("HwSchMode") is int mode) return mode == 2 ? "On" : "Off";
        }
        catch
        {
        }
        // 注册表没写时，Windows 11（22000+）默认对支持的显卡开启。
        return Environment.OSVersion.Version.Build >= 22000 ? "On" : "Off";
    }

    private static string Bytes(long value) => value <= 0 ? "—" : (value / 1024 / 1024) + " MB";

    private static readonly (string Key, int Bit)[] BlendRows =
    [
        ("BlendFactor", 0x2000), ("BothInvSrcAlpha", 0x1000), ("BothSrcAlpha", 0x800), ("DestAlpha", 0x40),
        ("DestColor", 0x100), ("InvDestAlpha", 0x80), ("InvDestColor", 0x200), ("InvSrcAlpha", 0x20),
        ("InvSrcColor", 0x8), ("InvSrcColor2", 0x8000), ("One", 0x2), ("SrcAlpha", 0x10),
        ("SrcAlphaSat", 0x400), ("SrcColor", 0x4), ("SrcColor2", 0x4000), ("Zero", 0x1),
    ];

    private static readonly (string Key, int Bit)[] CmpRows =
    [
        ("Always", 8), ("Equal", 4), ("Greater", 5), ("GreaterEqual", 7), ("Less", 2), ("LessEqual", 3), ("Never", 1), ("NotEqual", 6),
    ];

    private static string Megabytes(long value) => (value / 1024.0 / 1024.0).ToString("0") + " MB";

    /// <summary>按 Bytes/KB/MB 自动选单位的小尺寸文本（缓存、队列等）。</summary>
    private static string SizeText(ulong bytes)
    {
        if (bytes == 0) return "—";
        if (bytes < 1024) return bytes + " Bytes";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        return (bytes / 1024.0 / 1024.0).ToString("0.#") + " MB";
    }

    /// <summary>DXVA 解码配置 GUID 到常见编解码器的映射，未知时原样显示 GUID。</summary>
    private static string DecoderName(string guid) => guid.ToUpperInvariant() switch
    {
        // 名称对齐 GPU-Z 的 DXVA 分节（同一 GUID 在 GPU-Z 里就叫这些名字）。
        "1B81BE68-A0C7-11D3-B984-00C04F2E73C5" => "H.264 variable-length, no film grain",
        "4245F676-2BBC-4166-A0BB-54E7B849C380" => "H.264 variable-length, no film grain, Flash",
        "9901CCD3-CA12-4B7E-867A-E2223D9255C3" => "H.264 multiview variable-length",
        "F9AACCBB-C2B6-4CFC-8779-5707B1760552" => "H.264 stereo high profile",
        "D79BE8DA-0CF1-4C81-B82A-69A4E236F43D" => "H.264 stereo high profile, mbs",
        "1B81BEA3-A0C7-11D3-B984-00C04F2E73C5" => "VC-1 variable-length",
        "EE27417F-5E28-4E65-BEEA-1D26B508ADC9" => "MPEG-2 variable-length",
        "86695F12-340E-4F04-9FD3-9253DD327460" => "MPEG-2 & MPEG-1 variable-length",
        "5B11D51B-2F4C-4452-BCC3-09F2A1160CC0" => "HEVC Main profile",
        "107AF0E0-EF1A-4D19-ABA8-67A163073D13" => "HEVC Main 10 profile",
        "463707F8-A1D0-4585-876D-83AA6D60B89E" => "VP9 profile 0",
        "A4C749EF-6ECF-48AA-8448-50A7A1165FF7" => "VP9 profile 2 10-bit",
        "D1C20509-AE7B-4E72-AE3B-49F88D58992F" => "MJPEG variable-length (AMD)",
        "C58B9A06-7E89-11E1-BB00-70B34824019B" => "Engine interface (AMD)",
        "84AD67F6-4C21-419A-9F0B-24F0578906C1" => "Encode engine interface (AMD)",
        // UUID 已经单独一列，未识别的解码器只写 Unknown。
        _ => "Unknown",
    };

    private static string WddmVersion() => Environment.OSVersion.Version.Build switch
    {
        >= 26100 => "3.2",
        >= 22621 => "3.1",
        >= 22000 => "3.0",
        >= 19041 => "2.9",
        >= 18362 => "2.6",
        >= 17763 => "2.5",
        >= 17134 => "2.4",
        >= 16299 => "2.3",
        _ => "—",
    };

    private static string BiosFromRegistry(RegistryKey adapter)
    {
        if (adapter.GetValue("HardwareInformation.BiosString") is byte[] bytes && bytes.Length > 1)
        {
            var text = System.Text.Encoding.Unicode.GetString(bytes).Trim('\0', ' ');
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "—";
    }

    private static string BusInterface(GpuAdl.Snapshot snapshot) => "PCIe";

    private static int? Temperature(IReadOnlyDictionary<int, int> sensors)
    {
        foreach (var id in new[] { 8, 28, 32 })
        {
            if (sensors.TryGetValue(id, out var value) && value > 0) return value;
        }
        return null;
    }

    private static string FileVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return "—";
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.FileVersion) ? "—" : info.FileVersion;
        }
        catch
        {
            return "—";
        }
    }

    private static string DlssVersion()
    {
        foreach (var candidate in new[]
        {
            Path.Combine(Environment.SystemDirectory, "nvngx_dlss.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "nvngx_dlss.dll"),
        })
        {
            var version = FileVersion(candidate);
            if (version != "—") return version;
        }
        return "—";
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetFirmwareType(out uint type);

    private static string FirmwareType()
    {
        try
        {
            if (GetFirmwareType(out var type)) return type == 2 ? "UEFI" : "BIOS";
        }
        catch
        {
        }
        return "—";
    }

    private static string ComputeShaderLevel(string? level) => level switch
    {
        "11.1" or "11.0" => "5.0",
        "10.1" => "4.1",
        "10.0" => "4.0",
        _ => "—",
    };

    private static string YesNo(bool? value)
        => value is null ? "—" : Loc.Get(value.Value ? "L.Common.Yes" : "L.Common.No");

    private static string ShaderVersion(uint version)
        => version == 0 ? "—" : ((version >> 8) & 0xFF) + "." + (version & 0xFF);

    /// <summary>D3D12 的 Tier 枚举：0 = 不支持，1..9 = Tier 1..9，10/11/12 = 1.0/1.1/1.2。</summary>
    private static string TierName(int? tier)
    {
        if (tier is null) return "—";
        var value = tier.Value;
        if (value <= 0) return Loc.Get("L.Common.No");
        if (value >= 10) return "Tier 1." + (value - 10);
        return "Tier " + value;
    }

    /// <summary>D3D 能力层级：0 = 不支持，n = Tier n。</summary>
    private static string TierOf(int? tier)
    {
        if (tier is null || tier.Value < 0) return "—";
        return tier.Value == 0 ? Loc.Get("L.Common.No") : "Tier " + tier.Value;
    }

    private static readonly Dictionary<int, string> SensorLabels = new()
    {
        [1] = "L.Hardware.Gpu.SensorGfxClock",
        [2] = "L.Hardware.Gpu.SensorMemClock",
        [3] = "L.Hardware.Gpu.SensorSocClock",
        [7] = "L.Hardware.Gpu.SensorVcnClock",
        [8] = "L.Hardware.Gpu.SensorGpuTemp",
        [14] = "L.Hardware.Gpu.SensorFanRpm",
        [15] = "L.Hardware.Gpu.SensorFanPercent",
        [16] = "L.Hardware.Gpu.SensorSocVoltage",
        [17] = "L.Hardware.Gpu.SensorSocPower",
        [18] = "L.Hardware.Gpu.SensorSocCurrent",
        [19] = "L.Hardware.Gpu.SensorGpuLoad",
        [20] = "L.Hardware.Gpu.SensorMemLoad",
        [21] = "L.Hardware.Gpu.SensorGpuVoltage",
        [22] = "L.Hardware.Gpu.SensorMemVoltage",
        [23] = "L.Hardware.Gpu.SensorAsicPower",
        [27] = "L.Hardware.Gpu.SensorHotspot",
        [28] = "L.Hardware.Gpu.SensorGfxTemp",
        [29] = "L.Hardware.Gpu.SensorSocTemp",
        [30] = "L.Hardware.Gpu.SensorGfxPower",
        [31] = "L.Hardware.Gpu.SensorGfxCurrent",
        [32] = "L.Hardware.Gpu.SensorCpuTemp",
        [33] = "L.Hardware.Gpu.SensorCpuPower",
        [34] = "L.Hardware.Gpu.SensorCpuClock",
        [35] = "L.Hardware.Gpu.SensorThrottle",
        [38] = "L.Hardware.Gpu.SensorPowerShiftCpu",
        [39] = "L.Hardware.Gpu.SensorPowerShiftDgpu",
        [40] = "L.Hardware.Gpu.SensorBusSpeed",
        [41] = "L.Hardware.Gpu.SensorBusLanes",
        [44] = "L.Hardware.Gpu.SensorFclk",
        [45] = "L.Hardware.Gpu.SensorCpuThrottle",
    };

    private static string SensorValue(int id, int value) => id switch
    {
        1 or 2 or 3 or 7 or 34 or 44 => value + " MHz",
        14 => value + " RPM",
        15 or 19 or 20 => value + " %",
        16 or 21 => (value / 1000.0).ToString("0.###") + " V",
        17 or 23 or 30 or 33 => value + " W",
        18 or 31 => (value / 10.0).ToString("0.#") + " A",
        35 or 45 => "0x" + value.ToString("X2"),
        40 => "Gen" + value,
        41 => "x" + value,
        _ => value + " °C",
    };
}
