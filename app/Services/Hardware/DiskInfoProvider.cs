using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Hardware;

/// <summary>
/// 磁盘信息读取。实现路径参照 CrystalDiskInfo 9.9.5 源码（pro\CrystalDiskInfo9_9_5Src）：
/// 用 \\.\PhysicalDriveN 打开物理盘 → IOCTL_STORAGE_QUERY_PROPERTY 取型号/固件/总线
/// → IOCTL_ATA_PASS_THROUGH_DIRECT 发 ATA IDENTIFY / SMART READ DATA 取序列号与健康数据。
/// CrystalDiskInfo 还会对 USB 桥接盘做 ATA 直通兼容处理，并按厂商规则换算健康百分比；
/// 这里只做通用部分，遇到不支持的设备（如 USB 桥或 NVMe 的 ATA 直通失败）显示可用字段并标注。
/// </summary>
public static class DiskInfoProvider
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlAtaPassThroughDirect = 0x0004D02C;
    private const int StorageDeviceProperty = 0;
    private const int StorageAdapterProtocolSpecificProperty = 49;
    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const int NvmeSmartLogRequest = 0x02;
    private const int NvmeDataTypeIdentify = 0x01;
    private const ushort AtaFlagsDataIn = 0x0002;

    /// <summary>温度显示单位：false = 摄氏度，true = 华氏度（对应「高级设置 → 温度类型」）。</summary>
    public static bool UseFahrenheit { get; set; }

    /// <summary>一块物理盘：硬件信息条目 + SMART 明细（NVMe 或 ATA），供磁盘页横向并列显示。</summary>
    public sealed record DiskDevice(int Index, string Path, string Model, string Serial, string BusName, long CapacityBytes,
        List<HardwareItem> Items, List<SmartRow> Smart, bool HasSmart);

    /// <summary>兼容旧调用：把每块盘的信息条目拍平。</summary>
    public static List<HardwareItem> Read() => ReadDisks().SelectMany(disk => disk.Items).ToList();

    /// <summary>枚举所有可访问的物理盘（最多 16 个）；每块盘独立返回硬件信息与 SMART 明细。</summary>
    private static readonly object ReadGate = new();

    public static List<DiskDevice> ReadDisks()
    {
        // 同一时刻只允许一轮枚举：多轮并发会对同一块盘同时发 SMART/ATA 命令。
        lock (ReadGate)
        {
            return ReadDisksCore();
        }
    }

    private static List<DiskDevice> ReadDisksCore()
    {
        var disks = new List<DiskDevice>();

        // 先用存储 cmdlet 拿到「系统认为存在哪几块盘」；没有管理员权限时 PhysicalDrive 打不开，
        // 这几条基础信息就是全部可见内容（绝不把多块盘合并成一条）。
        var basic = ReadDisksViaCmdlets();
        if (basic.Count > 0)
        {
            foreach (var fallback in basic)
            {
                DiskDevice? built = null;
                try
                {
                    built = BuildDisk(fallback.Index);
                }
                catch (Exception ex)
                {
                    LastSmartError = "Disk" + fallback.Index + ": " + ex.GetType().Name + " " + ex.Message;
                }
                disks.Add(built ?? fallback);
            }
            return disks;
        }

        for (var index = 0; index < 16; index++)
        {
            DiskDevice? disk;
            try
            {
                disk = BuildDisk(index);
            }
            catch (Exception ex)
            {
                // 单块盘读失败不能拖垮整页：记下原因后跳过这块盘。
                LastSmartError = "Disk" + index + ": " + ex.GetType().Name + " " + ex.Message;
                disk = null;
            }
            if (disk is not null) disks.Add(disk);
        }

        if (disks.Count == 0)
        {
            disks.Add(new DiskDevice(0, string.Empty, Loc.Get("L.Hardware.Disk.None"), "", "", 0,
                [new HardwareItem("Disk", "L.Hardware.Disk.None", "—")], [], false));
        }
        return disks;
    }

    /// <summary>用 Get-PhysicalDisk 枚举全部物理盘（按 DeviceId 排序）；每块盘单独一条记录。</summary>
    private static List<DiskDevice> ReadDisksViaCmdlets()
    {
        var result = new List<DiskDevice>();
        const string script =
            "Get-PhysicalDisk | Select-Object DeviceId,FriendlyName,SerialNumber,FirmwareVersion,MediaType,BusType,Size,HealthStatus | ConvertTo-Json -Compress";
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"" + script + "\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return result;
            var json = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(8000);
            json = json.Trim();
            if (json.Length == 0) return result;

            using var document = System.Text.Json.JsonDocument.Parse(json);
            var rows = document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToList()
                : new List<System.Text.Json.JsonElement> { document.RootElement };

            foreach (var row in rows)
            {
                string Text(string name)
                {
                    if (!row.TryGetProperty(name, out var value)) return "—";
                    return value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.String => Clean(value.GetString()),
                        System.Text.Json.JsonValueKind.Number => value.ToString(),
                        _ => "—",
                    };
                }

                var index = int.TryParse(Text("DeviceId"), out var id) ? id : result.Count;
                var prefix = "Disk" + index;
                var model = Text("FriendlyName");
                var serial = Text("SerialNumber");
                var firmware = Text("FirmwareVersion");
                var bus = Text("BusType");
                var media = Text("MediaType");
                var capacity = row.TryGetProperty("Size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
                var health = Text("HealthStatus");

                var items = new List<HardwareItem>
                {
                    new(prefix, "L.Hardware.Disk.Model", model),
                    new(prefix, "L.Hardware.Disk.Firmware", firmware),
                    new(prefix, "L.Hardware.Disk.Serial", serial),
                    new(prefix, "L.Hardware.Disk.BusType",
                        bus == "—" ? media : media is "—" or "Unspecified" ? bus : bus + " · " + media),
                    new(prefix, "L.Hardware.Disk.Capacity", capacity > 0 ? (capacity / 1000000000) + " GB" : "—"),
                    new(prefix, "L.Hardware.Disk.Health",
                        health == "Healthy" ? Loc.Get("L.Hardware.Disk.HealthGood") : health),
                    new(prefix, "L.Hardware.Disk.SmartHint", Loc.Get("L.Hardware.Disk.AdminForSmart")),
                };

                result.Add(new DiskDevice(index, string.Empty, model, serial, bus, capacity, items, [], false));
            }
        }
        catch
        {
            // 存储服务不可用时保持空列表，由调用方回退到 PhysicalDrive 循环。
        }
        return result.OrderBy(disk => disk.Index).ToList();
    }

    /// <summary>读取一块物理盘；打不开或不是存储设备时返回 null。</summary>
    private static DiskDevice? BuildDisk(int index)
    {
        var path = @"\\.\PhysicalDrive" + index;
        // 管理员下用读写句柄（SMART 直通需要写权限）；普通用户退回只读，至少还能读型号与容量。
        var handle = CreateFileW(path, FileAccessRead | FileAccessWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        var writable = !handle.IsInvalid;
        var readOnlyHandle = writable ? null : CreateFileW(path, FileAccessRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!writable && (readOnlyHandle is null || readOnlyHandle.IsInvalid))
        {
            handle.Dispose();
            return null;
        }
        using var device = writable ? handle : readOnlyHandle!;

        var descriptor = ReadDescriptor(device);

        var prefix = "Disk" + index;
        var items = new List<HardwareItem>();
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Device", path));

        var identify = AtaIdentify(device);
        var model = identify?.Model ?? descriptor?.Product;
        var serial = identify?.Serial ?? descriptor?.Serial;
        var firmware = identify?.Firmware ?? descriptor?.Revision;
        var busName = BusName(descriptor?.BusType ?? 0);
        var capacity = CapacityOf(device);

        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Model", Clean(model)));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Firmware", Clean(firmware)));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Serial", Clean(serial)));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.BusType", busName));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Capacity",
            capacity > 0 ? (capacity / 1000000000) + " GB" : "—"));

        var smart = new List<SmartRow>();
        var nvme = NvmeSmartLog(device);
        if (nvme is not null)
        {
            AppendNvmeItems(items, prefix, nvme);
            smart = NvmeRows(nvme);

            var identifyController = NvmeIdentifyController(device);
            if (identifyController is not null)
            {
                var version = BitConverter.ToUInt32(identifyController, 80);
                var major = (version >> 16) & 0xFFFF;
                var minor = (version >> 8) & 0xFF;
                if (major > 0) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Standard", "NVM Express " + major + "." + minor));

                var oncs = identifyController.Length >= 522 ? BitConverter.ToUInt16(identifyController, 520) : (ushort)0;
                var vwc = identifyController.Length >= 526 ? identifyController[525] : (byte)0;
                var features = new List<string> { "S.M.A.R.T." };
                if ((oncs & 0x0001) != 0) features.Add("TRIM");
                if ((vwc & 0x01) != 0) features.Add("VolatileWriteCache");
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Features", string.Join(" / ", features)));
            }

            // PCIe 链路与 NVMe 规范无关，IDENTIFY 失败也要尝试。
            if (PcieLinkOf(index) is { } link)
            {
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.TransferMode", link));
                items.RemoveAll(item => item.LabelKey == "L.Hardware.Disk.BusType");
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.BusType", "NVMe (" + link + ")"));
            }

        }
        else
        {
            var attributes = AtaSmartRead(device);
            if (attributes is null || attributes.Count == 0)
            {
                // ATA 直通失败时按 USB 桥接（SAT）再试一次，对应 CrystalDiskInfo 的
                // CMD_TYPE_SAT / SCSI_ATA_TRANSLATION 路径。
                var sat = AtaSmartReadSat(device);
                if (sat is not null)
                {
                    attributes = sat;
                    smart = SatRows(device, sat, items, prefix);
                }
            }

            if (attributes is { Count: > 0 })
            {
                var temperature = attributes.FirstOrDefault(x => x.Id is 194 or 190);
                var hours = attributes.FirstOrDefault(x => x.Id == 9);
                var powerCycles = attributes.FirstOrDefault(x => x.Id == 12);
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Temperature",
                    temperature is null ? "—" : FormatTemperature(AttributeValue(temperature, temperature))));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.PowerOnHours", hours is null ? "—" : hours.Raw.ToString()));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.PowerCycles", powerCycles is null ? "—" : powerCycles.Raw.ToString()));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Health", HealthOf(attributes)));
                var reallocated = attributes.FirstOrDefault(x => x.Id == 5);
                var pending = attributes.FirstOrDefault(x => x.Id == 197);
                var uncorrectable = attributes.FirstOrDefault(x => x.Id == 198);
                // 这三项在 ATA 的 SMART 表里已有同名行，只有在没有属性表时才作为硬件信息展示，避免重复。
                if (attributes.Count == 0)
                {
                    items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Reallocated", reallocated?.Raw.ToString() ?? "—"));
                    items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Pending", pending?.Raw.ToString() ?? "—"));
                    items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Uncorrectable", uncorrectable?.Raw.ToString() ?? "—"));
                }
                if (smart.Count == 0) smart = AtaRows(attributes);
            }
            else
            {
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Health", "—"));
                if (writable)
                {
                    var reason = string.IsNullOrEmpty(LastSmartError) ? "—" : LastSmartError;
                    items.Add(new HardwareItem(prefix, "L.Hardware.Disk.SmartUnavailable", reason));
                }
            }
        }

        var letter = DriveLetterOf(index);
        if (letter is not null) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.DriveLetter", letter));

        // 型号和容量都拿不到时视为空槽（读卡器空位等），不计入磁盘列表。
        if (string.IsNullOrWhiteSpace(Clean(model)) && capacity == 0) return null;

        // CDI 的信息面板固定 14 项：该类硬盘没有的项也保留，值留空并用括号说明。
        items = NormalizeItems(items, prefix, nvme is not null);
        return new DiskDevice(index, path, Clean(model), Clean(serial), busName, capacity, items, smart, smart.Count > 0);
    }

    /// <summary>CDI 面板的 14 项磁盘信息，顺序固定。</summary>
    private static readonly string[] DiskFieldOrder =
    [
        "Model", "Firmware", "Serial", "BusType", "Rpm", "TransferMode", "DriveLetter",
        "Standard", "Features", "Capacity", "Health", "Temperature", "PowerOnHours", "PowerCycles",
    ];

    /// <summary>把已有信息按固定 14 项重排，缺失项填「—（原因）」，保证不同盘的行数一致。</summary>
    private static List<HardwareItem> NormalizeItems(List<HardwareItem> items, string prefix, bool nvme)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = item.LabelKey.StartsWith("L.Hardware.Disk.", StringComparison.Ordinal)
                ? item.LabelKey["L.Hardware.Disk.".Length..]
                : item.LabelKey;
            values.TryAdd(key, item.Value);
        }

        var ordered = new List<HardwareItem>();
        foreach (var field in DiskFieldOrder)
        {
            var key = "L.Hardware.Disk." + field;
            ordered.Add(values.TryGetValue(field, out var value) && !string.IsNullOrWhiteSpace(value) && value != "—"
                ? new HardwareItem(prefix, key, value)
                : new HardwareItem(prefix, key, Placeholder(field, nvme)));
        }
        return ordered;
    }

    private static string Placeholder(string field, bool nvme) => field switch
    {
        "Rpm" => Loc.Get(nvme ? "L.Hardware.Disk.NoRpmSsd" : "L.Hardware.Disk.NoRpm"),
        "TransferMode" => Loc.Get("L.Hardware.Disk.NoTransferMode"),
        "DriveLetter" => Loc.Get("L.Hardware.Disk.NoDriveLetter"),
        "Standard" => Loc.Get("L.Hardware.Disk.NoStandard"),
        "Features" => Loc.Get("L.Hardware.Disk.NoFeatures"),
        _ => Loc.Get("L.Hardware.Disk.NoValue"),
    };

    /// <summary>用 STORAGE_DEVICE_NUMBER 反查这块物理盘对应的盘符（CDI 的“驱动器号”）。</summary>
    private static Dictionary<int, string>? _driveLetters;
    private static Dictionary<int, string?>? _pcieLinks;

    /// <summary>PCIe 链路：Get-Disk 的 PnP 路径 → DEVPKEY_PciDevice_CurrentLinkSpeed/Width。</summary>
    private static string? PcieLinkOf(int index)
    {
        _pcieLinks ??= new Dictionary<int, string?>();
        if (_pcieLinks.TryGetValue(index, out var cached)) return cached;
        string? link = null;
        try
        {
            // 直接用索引裁掉 "\\?\" 与 "#{GUID}"，避开正则转义在不同宿主下的差异。
            var script = "$d = Get-Disk -Number " + index + " -ErrorAction Stop; "
                + "$id = $d.Path; "
                + "$i = $id.IndexOf('scsi#'); if ($i -ge 0) { $id = $id.Substring($i) }; "
                + "$j = $id.IndexOf('#{'); if ($j -ge 0) { $id = $id.Substring(0, $j) }; "
                + "$id = $id -replace '#','\\'; "
                + "$parent = (Get-PnpDeviceProperty -InstanceId $id -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue).Data; "
                + "if ($parent) { Get-PnpDeviceProperty -InstanceId $parent -KeyName 'DEVPKEY_PciDevice_CurrentLinkSpeed','DEVPKEY_PciDevice_CurrentLinkWidth' -ErrorAction SilentlyContinue | "
                + "ForEach-Object { $_.KeyName + '=' + $_.Data } }";
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"" + script + "\"")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEnd();
                _ = process.StandardError.ReadToEnd();
                process.WaitForExit(5000);
                int speed = 0, width = 0;
                foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Trim().Split('=');
                    if (parts.Length != 2 || !int.TryParse(parts[1].Trim(), out var value)) continue;
                    if (parts[0].EndsWith("CurrentLinkSpeed", StringComparison.Ordinal)) speed = value;
                    else if (parts[0].EndsWith("CurrentLinkWidth", StringComparison.Ordinal)) width = value;
                }
                var gen = speed switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 5, _ => 0 };
                if (gen > 0) link = "PCIe " + gen + ".0" + (width > 0 ? " x" + width : string.Empty);
            }
        }
        catch
        {
            link = null;
        }
        _pcieLinks[index] = link;
        return link;
    }

    private static string? DriveLetterOf(int index)
    {
        _driveLetters ??= LoadDriveLetters();
        return _driveLetters.TryGetValue(index, out var letter) ? letter : null;
    }

    /// <summary>用 Get-Partition 建立「物理盘号 → 盘符」映射；卷句柄在部分机器上直接打开会被拒。</summary>
    private static Dictionary<int, string> LoadDriveLetters()
    {
        var map = new Dictionary<int, string>();
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -Command \"Get-Partition | Where-Object { $_.DriveLetter } | ForEach-Object { $_.DiskNumber.ToString() + '|' + $_.DriveLetter }\"")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return map;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(4000);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('|');
                if (parts.Length == 2 && int.TryParse(parts[0], out var number) && parts[1].Length > 0)
                {
                    map[number] = parts[1] + ":";
                }
            }
        }
        catch
        {
            // 盘符只是附加信息，取不到就留空。
        }
        return map;
    }

    /// <summary>摄氏/华氏按「温度类型」设置输出。</summary>
    private static string FormatTemperature(string celsiusText)
    {
        if (!UseFahrenheit) return celsiusText + " °C";
        return int.TryParse(celsiusText, out var celsius)
            ? (celsius * 9 / 5 + 32) + " °F"
            : celsiusText;
    }

    private static List<SmartRow> AtaRows(List<SmartAttribute> attributes)
    {
        var rows = new List<SmartRow>();
        foreach (var attribute in attributes)
        {
            if (attribute.Id == 0) continue;
            var warning = attribute.Threshold > 0 && attribute.Value <= attribute.Threshold;
            // 原始值默认显示十进制，与 CDI 的默认一致；设置里勾了“原始值以十六进制显示”才用 0x 形式。
            var raw = App.Settings.DiskRawHex ? "0x" + attribute.Raw.ToString("X12") : attribute.Raw.ToString();
            rows.Add(new SmartRow(attribute.Id, SmartName(attribute.Id), attribute.Value.ToString(),
                attribute.Worst.ToString("X2"), attribute.Threshold.ToString("X2"), raw, warning));
        }
        return rows;
    }


    private static void ReadViaStorageCmdlets(List<HardwareItem> items)
    {
        const string script =
            "Get-PhysicalDisk | Select-Object FriendlyName,SerialNumber,FirmwareVersion,MediaType,BusType,Size,HealthStatus | ConvertTo-Json -Compress";
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"" + script + "\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return;
            var json = process.StandardOutput.ReadToEnd();
            process.WaitForExit(8000);
            ParseStorageJson(items, json);
        }
        catch
        {
            // 读数失败时保留“未发现物理磁盘”，不把异常抛给界面。
        }
    }

    private static void ParseStorageJson(List<HardwareItem> items, string json)
    {
        json = json.Trim();
        if (json.Length == 0) return;
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var disks = document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToList()
            : new List<System.Text.Json.JsonElement> { document.RootElement };

        var index = 0;
        foreach (var disk in disks)
        {
            var prefix = $"Disk{index++}";
            string Text(string name)
            {
                if (!disk.TryGetProperty(name, out var value)) return "—";
                return value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => Clean(value.GetString()),
                    System.Text.Json.JsonValueKind.Number => value.ToString(),
                    _ => "—",
                };
            }

            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Model", Text("FriendlyName")));
            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Firmware", Text("FirmwareVersion")));
            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Serial", Text("SerialNumber")));
            var bus = Text("BusType");
            var media = Text("MediaType");
            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.BusType",
                bus == "—" ? media : media is "—" or "Unspecified" ? bus : bus + " · " + media));
            var size = disk.TryGetProperty("Size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes)
                ? HardwareFormat.Bytes(bytes)
                : "—";
            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Capacity", size));
            var health = Text("HealthStatus");
            items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Health",
                health == "Healthy" ? Loc.Get("L.Hardware.Disk.HealthGood") : health));
        }
    }

    private static string AttributeValue(SmartAttribute attribute, SmartAttribute display)
    {
        // 温度属性的 raw 低字节是摄氏度，部分盘把高字节当最小值，直接按低 16 位显示。
        var value = attribute.Raw & 0xFFFF;
        return value == 0 ? display.Value.ToString() : value.ToString();
    }

    private static string HealthOf(List<SmartAttribute> attributes)
    {
        // 与 CDI 的判定接近：只看真正有害的属性计数（0x05/0xBB/0xC5/0xC6 等），
        // 不再因为“当前值 200 / 最差值 200 / 阈值 0”这类正常属性而误报注意。
        // 与 CDI 一致：UltraDMA CRC(0xC7) 等接口类计数不清零不代表磁盘故障，不计入告警。
        var critical = new[] { 5, 187, 188, 196, 197, 198, 0xC5, 0xC6 };
        var bad = attributes.Any(a => critical.Contains(a.Id) && a.Raw != 0);
        return Loc.Get(bad ? "L.Hardware.Disk.HealthCaution" : "L.Hardware.Disk.HealthGood");
    }
    // SCSI_PASS_THROUGH_DIRECT 路径在这块 WD 桥接上恒为 121 超时，已弃用；见下方缓冲版实现。
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct ScsiPassThroughBuffered
    {
        [FieldOffset(0)] public ushort Length;
        [FieldOffset(2)] public byte ScsiStatus;
        [FieldOffset(3)] public byte PathId;
        [FieldOffset(4)] public byte TargetId;
        [FieldOffset(5)] public byte Lun;
        [FieldOffset(6)] public byte CdbLength;
        [FieldOffset(7)] public byte SenseInfoLength;
        [FieldOffset(8)] public byte DataIn;
        [FieldOffset(12)] public uint DataTransferLength;
        [FieldOffset(16)] public uint TimeOutValue;
        [FieldOffset(24)] public ulong DataBufferOffset;
        [FieldOffset(32)] public uint SenseInfoOffset;
        [FieldOffset(36)] public ulong CdbLow;
        [FieldOffset(44)] public ulong CdbHigh;
        [FieldOffset(52)] public uint CdbTail;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiAddress
    {
        public uint Length;
        public byte PortNumber;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
    }

    internal static int SatSenseOffset;
    internal static int SatDataOffset;

    private const uint IoctlScsiPassThrough = 0x0004D004;
    private const uint IoctlScsiGetAddress = 0x00041018;
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint IoctlScsiMiniport = 0x0004D008;

    /// <summary>最近一次 SAT/ATA 直通失败原因，用于界面提示。</summary>
    public static string LastSmartError { get; private set; } = string.Empty;

    /// <summary>
    /// USB 桥接 ATA PASS-THROUGH (12)，完全照 CrystalDiskInfo 的 CMD_TYPE_SAT：
    /// CDB[0]=0xA1、CDB[1]=0x08（PIO Data-In）、CDB[2]=0x0E、目标设备号放在 CDB[8]，
    /// 数据缓冲与 sense 缓冲跟在结构体后面（SCSI_PASS_THROUGH 缓冲版）。
    /// </summary>
    private static byte[]? SatAtaPass(SafeFileHandle handle, byte target, byte features, byte sectorCount,
        byte lbaLow, byte lbaMid, byte lbaHigh, byte command, int dataLength, out int error)
    {
        error = 0;
        var structSize = Marshal.SizeOf<ScsiPassThroughBuffered>();
        var senseOffset = SatSenseOffset > 0 ? SatSenseOffset : structSize + 4;
        var dataOffset = SatDataOffset > 0 ? SatDataOffset : senseOffset + 32;
        const int senseLength = 24;
        var total = dataOffset + dataLength;
        var raw = Marshal.AllocHGlobal(total);
        try
        {
            for (var index = 0; index < total; index++) Marshal.WriteByte(raw, index, 0);
            // 缓冲版 IOCTL 需要与设备真实 SCSI 地址一致，否则返回 ERROR_INVALID_PARAMETER(87)。
            var addressSize = Marshal.SizeOf<ScsiAddress>();
            var addressRaw = Marshal.AllocHGlobal(addressSize);
            byte pathId = 0, targetId = 0, lun = 0;
            try
            {
                for (var index = 0; index < addressSize; index++) Marshal.WriteByte(addressRaw, index, 0);
                Marshal.WriteInt32(addressRaw, addressSize);
                if (DeviceIoControl(handle, IoctlScsiGetAddress, addressRaw, addressSize, addressRaw, addressSize, out _, IntPtr.Zero))
                {
                    var address = (ScsiAddress)Marshal.PtrToStructure(addressRaw, typeof(ScsiAddress))!;
                    pathId = address.PathId;
                    targetId = address.TargetId;
                    lun = address.Lun;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(addressRaw);
            }

            var packet = new ScsiPassThroughBuffered
            {
                Length = (ushort)structSize,
                PathId = pathId,
                TargetId = targetId,
                Lun = lun,
                CdbLength = 12,
                SenseInfoLength = senseLength,
                DataIn = 1,
                DataTransferLength = (uint)dataLength,
                TimeOutValue = 2,
                DataBufferOffset = (ulong)dataOffset,
                SenseInfoOffset = (uint)senseOffset,
                CdbLow = 0,
                CdbHigh = 0,
                CdbTail = 0,
            };
            var cdb = new byte[16];
            cdb[0] = 0xA1;
            cdb[1] = 4 << 1;
            cdb[2] = 0x0E;
            cdb[3] = features;
            cdb[4] = sectorCount;
            cdb[5] = lbaLow;
            cdb[6] = lbaMid;
            cdb[7] = lbaHigh;
            cdb[8] = target;
            cdb[9] = command;
            packet.CdbLow = BitConverter.ToUInt64(cdb, 0);
            packet.CdbHigh = BitConverter.ToUInt64(cdb, 8);
            packet.CdbTail = BitConverter.ToUInt32(cdb, 12);

            Marshal.StructureToPtr(packet, raw, false);
            var transferSize = total;
            var ok = DeviceIoControl(handle, IoctlScsiPassThrough, raw, transferSize, raw, transferSize, out var returned, IntPtr.Zero);
            if (!ok)
            {
                error = Marshal.GetLastWin32Error();
                return null;
            }

            var status = (ScsiPassThroughBuffered)Marshal.PtrToStructure(raw, typeof(ScsiPassThroughBuffered))!;
            if (status.ScsiStatus != 0)
            {
                error = 0xE000 + status.ScsiStatus;
                return null;
            }

            if (returned < dataOffset + dataLength) error = 0xE000 + 0x100;
            var data = new byte[dataLength];
            Marshal.Copy(raw + dataOffset, data, 0, dataLength);
            return data;
        }
        finally
        {
            Marshal.FreeHGlobal(raw);
        }
    }

    /// <summary>USB 桥接盘 SMART READ DATA：先试设备号 0xA0，再试 0xB0（与 CDI 一致）。</summary>
    private static List<SmartAttribute>? AtaSmartReadSat(SafeFileHandle handle)
    {
        var notes = new List<string>();
        // CDI 的 SCSI_PASS_THROUGH_WITH_BUFFERS24 布局：结构(56) + SenseBuf(24) + DataBuf，数据在偏移 80。
        var combos = new (int Sense, int Data)[] { (56, 80) };
        foreach (var combo in combos)
        {
            SatSenseOffset = combo.Sense;
            SatDataOffset = combo.Data;
            var data = SatAtaPass(handle, 0xA0, 0xD0, 1, 1, 0x4F, 0xC2, 0xB0, 512, out var error);
            if (data is null)
            {
                notes.Add(error.ToString());
                continue;
            }

            var attributes = new List<SmartAttribute>();
            for (var offset = 2; offset + 12 <= 362; offset += 12)
            {
                var id = data[offset];
                if (id == 0) continue;
                var flags = (ushort)(data[offset + 1] | (data[offset + 2] << 8));
                var raw = 0UL;
                for (var byteIndex = 5; byteIndex < 11; byteIndex++)
                {
                    raw |= (ulong)data[offset + byteIndex] << (8 * (byteIndex - 5));
                }
                attributes.Add(new SmartAttribute(id, flags, data[offset + 3], data[offset + 4], data[offset + 1], raw));
            }
            if (attributes.Count > 0)
            {
                LastSmartError = string.Empty;
                return attributes;
            }
            notes.Add(combo.Sense + "/" + combo.Data + ":empty");
        }
        LastSmartError = LastSmartError.Length > 0 ? LastSmartError : string.Join(" ", notes);
        return null;
    }

    /// <summary>USB 桥接盘 IDENTIFY（0xEC），用来补型号/序列号/固件。</summary>
    private static byte[]? SatIdentify(SafeFileHandle handle)
    {
        foreach (byte target in new byte[] { 0xA0, 0xB0 })
        {
            var data = SatAtaPass(handle, target, 0x00, 1, 0, 0, 0, 0xEC, 512, out _);
            if (data is not null) return data;
        }
        return null;
    }

    /// <summary>NVMe 属性名也走 i18n：L.Hardware.Disk.SmartNvme.XX，缺失时回退英文。</summary>
    private static string NvmeName(byte id, string english)
    {
        var key = "L.Hardware.Disk.SmartNvme." + id.ToString("X2");
        var text = Loc.Get(key);
        return text == key ? english : text;
    }

    /// <summary>IDENTIFY 的字符串按 16 位字存放且高低字节相反，必须逐字交换后再解码。</summary>
    private static string IdentifyString(byte[] data, int offset, int length)
    {
        if (offset + length > data.Length) return string.Empty;
        var buffer = new byte[length];
        Array.Copy(data, offset, buffer, 0, length);
        for (var index = 0; index + 1 < length; index += 2)
        {
            (buffer[index], buffer[index + 1]) = (buffer[index + 1], buffer[index]);
        }
        return Encoding.ASCII.GetString(buffer).Trim(' ', '\0');
    }

    private static int ToWord(byte[] data, int index) => index * 2 + 1 < data.Length ? data[index * 2] | (data[index * 2 + 1] << 8) : 0;

    /// <summary>ATA 主版本号（IDENTIFY word 80）映射到 ACS/ATA 标准名，与 CrystalDiskInfo 的显示习惯一致。</summary>
    private static string StandardOf(int major) => major switch
    {
        var value when (value & 0x0400) != 0 => "ACS-3",
        var value when (value & 0x0200) != 0 => "ACS-2",
        var value when (value & 0x0100) != 0 => "ACS",
        var value when (value & 0x0080) != 0 => "ATA8-ACS",
        var value when (value & 0x0020) != 0 => "ATA/ATAPI-7",
        _ => "—",
    };

    /// <summary>USB 桥接盘：SAT 拿到属性后补型号/序列号/固件，并返回属性行。</summary>
    private static List<SmartRow> SatRows(SafeFileHandle handle, List<SmartAttribute> attributes, List<HardwareItem> items, string prefix)
    {
        var identify = SatIdentify(handle);
        if (identify is not null)
        {
            var model = IdentifyString(identify, 54, 40);
            var serial = IdentifyString(identify, 20, 20);
            var firmware = IdentifyString(identify, 46, 8);
            var rpm = ToWord(identify, 217);
            var major = ToWord(identify, 80);
            var sata = ToWord(identify, 76) | (ToWord(identify, 77) << 16);
            var features = new List<string>();
            if ((ToWord(identify, 82) & 0x0001) != 0 || (ToWord(identify, 84) & 0x0001) != 0) features.Add("S.M.A.R.T.");
            if ((sata & 0x0100) != 0) features.Add("NCQ");
            if ((ToWord(identify, 169) & 0x0001) != 0) features.Add("TRIM");
            if ((ToWord(identify, 76) & 0x0040) != 0) features.Add("GPL");
            if ((ToWord(identify, 83) & 0x0008) != 0) features.Add("APM");
            if (model.Length > 0)
            {
                items.RemoveAll(item => item.LabelKey is "L.Hardware.Disk.Model" or "L.Hardware.Disk.Serial" or "L.Hardware.Disk.Firmware");
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Model", model));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Firmware", firmware));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Serial", serial));
                if (rpm == 1) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Rpm", "SSD"));
                else if (rpm > 1 && rpm < 0x0401) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Rpm", rpm + " RPM"));
                var link = ToWord(identify, 76);
                var transfer = (link & 0x0008) != 0 ? "SATA/600" : (link & 0x0004) != 0 ? "SATA/300" : (link & 0x0002) != 0 ? "SATA/150" : null;
                if (transfer is not null) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.TransferMode", transfer));
                items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Standard", StandardOf(major)));
                if (features.Count > 0) items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Features", string.Join(" / ", features)));
            }
        }
        return AtaRows(attributes);
    }

    private static long CapacityOf(SafeFileHandle handle)
    {
        var buffer = new byte[8];
        return DeviceIoControlOut(handle, IoctlDiskGetLengthInfo, IntPtr.Zero, 0, buffer, buffer.Length, out var returned, IntPtr.Zero) && returned >= 8
            ? BitConverter.ToInt64(buffer, 0) : 0;
    }
    private static string Capacity(SafeFileHandle handle)
    {
        var buffer = new byte[8];
        if (DeviceIoControlOut(handle, IoctlDiskGetLengthInfo, IntPtr.Zero, 0, buffer, buffer.Length, out var returned, IntPtr.Zero) && returned >= 8)
        {
            var length = BitConverter.ToInt64(buffer, 0);
            return HardwareFormat.Bytes(length);
        }
        return "—";
    }

    /// <summary>
    /// 读 NVMe SMART/Health Information Log（log page 0x02）。
    /// 结构参照 CrystalDiskInfo 的 StorageQuery.h：STORAGE_PROPERTY_QUERY(8) + STORAGE_PROTOCOL_SPECIFIC_DATA(40) + 4096 字节数据，
    /// 驱动把数据放在 ProtocolDataOffset（= 40，相对协议结构起点的偏移）处。
    /// </summary>
    private static byte[]? NvmeSmartLog(SafeFileHandle handle)
    {
        const int headerSize = 48;
        var buffer = new byte[headerSize + 4096];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), StorageAdapterProtocolSpecificProperty);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), 0); // PropertyStandardQuery
        BitConverter.TryWriteBytes(buffer.AsSpan(8), ProtocolTypeNvme);
        BitConverter.TryWriteBytes(buffer.AsSpan(12), NvmeDataTypeLogPage);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), NvmeSmartLogRequest);
        BitConverter.TryWriteBytes(buffer.AsSpan(20), 0u);
        BitConverter.TryWriteBytes(buffer.AsSpan(24), 40); // ProtocolDataOffset，相对 ProtocolSpecific 起点
        BitConverter.TryWriteBytes(buffer.AsSpan(28), 4096);

        if (!DeviceIoControlBuffers(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < headerSize + 512)
        {
            // 部分驱动要求 SubValue 为 0xFFFFFFFF 才返回 SMART 日志。
            BitConverter.TryWriteBytes(buffer.AsSpan(20), 0xFFFFFFFFu);
            if (!DeviceIoControlBuffers(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out returned, IntPtr.Zero) || returned < headerSize + 512)
            {
                return null;
            }
        }

        var log = new byte[512];
        Array.Copy(buffer, headerSize, log, 0, 512);
        return log;
    }

    /// <summary>NVMe Identify Controller（CNS=1）：拿 NVMe 规范版本、ONCS/VWC 特性位。</summary>
    private static byte[]? NvmeIdentifyController(SafeFileHandle handle)
    {
        const int headerSize = 48;
        var buffer = new byte[headerSize + 4096];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), StorageAdapterProtocolSpecificProperty);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), 0);
        BitConverter.TryWriteBytes(buffer.AsSpan(8), ProtocolTypeNvme);
        BitConverter.TryWriteBytes(buffer.AsSpan(12), NvmeDataTypeIdentify);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), 1u); // CNS = Identify Controller
        BitConverter.TryWriteBytes(buffer.AsSpan(20), 0u);
        BitConverter.TryWriteBytes(buffer.AsSpan(24), 40);
        BitConverter.TryWriteBytes(buffer.AsSpan(28), 4096);
        if (!DeviceIoControlBuffers(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < headerSize + 512)
        {
            BitConverter.TryWriteBytes(buffer.AsSpan(20), 0xFFFFFFFFu);
            if (!DeviceIoControlBuffers(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out returned, IntPtr.Zero) || returned < headerSize + 512)
            {
                return null;
            }
        }
        // Identify Controller 是 4096 字节，ONCS/VWC 在 520/525 附近，必须整份拷出。
        var length = Math.Min(Math.Max(returned - headerSize, 512), 4096);
        var identify = new byte[length];
        Array.Copy(buffer, headerSize, identify, 0, length);
        return identify;
    }

    /// <summary>NVMe 日志字段偏移取自 CrystalDiskInfo 的 NVMeInterpreter.cpp。</summary>
    private static void AppendNvmeItems(List<HardwareItem> items, string prefix, byte[] log)
    {
        var kelvin = BitConverter.ToUInt16(log, 1);
        var used = log[5];
        var powerCycles = BitConverter.ToUInt64(log, 112);
        var powerOnHours = BitConverter.ToUInt64(log, 128);
        var mediaErrors = BitConverter.ToUInt64(log, 160);
        // Data Units Written：128 位小数，单位 1000 × 512 字节。
        var writtenLow = BitConverter.ToUInt64(log, 48);
        var writtenHigh = BitConverter.ToUInt64(log, 56);
        var written = writtenLow * 1000UL * 512UL;

        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Temperature", kelvin > 0 ? FormatTemperature((kelvin - 273).ToString()) : "—"));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Health", Loc.Get("L.Hardware.Disk.LifeLeft", (100 - Math.Min((int)used, 100)))));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.PowerOnHours", powerOnHours.ToString()));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.PowerCycles", powerCycles.ToString()));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.Written", writtenHigh > 0 ? written.ToString() : HardwareFormat.Bytes((long)written)));
        items.Add(new HardwareItem(prefix, "L.Hardware.Disk.MediaErrors", mediaErrors.ToString()));
    }

    private static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        var trimmed = value.Trim();
        var builder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (ch is >= ' ' and < (char)127) builder.Append(ch);
        }
        var result = builder.ToString().Replace('_', ' ').Trim();
        return string.IsNullOrWhiteSpace(result) ? "—" : result;
    }

    private sealed record Descriptor(string? Vendor, string? Product, string? Revision, string? Serial, uint BusType);

    private static Descriptor? ReadDescriptor(SafeFileHandle handle)
    {
        var query = new byte[12];
        BitConverter.TryWriteBytes(query.AsSpan(0), StorageDeviceProperty);
        BitConverter.TryWriteBytes(query.AsSpan(4), 0);
        var buffer = new byte[1024];
        if (!DeviceIoControlBuffers(handle, IoctlStorageQueryProperty, query, query.Length, buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < 36)
        {
            return null;
        }
        string? ReadString(int offset)
        {
            if (offset <= 0 || offset >= returned) return null;
            var end = offset;
            while (end < returned && buffer[end] != 0) end++;
            return Encoding.ASCII.GetString(buffer, offset, end - offset);
        }
        var vendorOffset = BitConverter.ToInt32(buffer, 12);
        var productOffset = BitConverter.ToInt32(buffer, 16);
        var revisionOffset = BitConverter.ToInt32(buffer, 20);
        var serialOffset = BitConverter.ToInt32(buffer, 24);
        var busType = BitConverter.ToUInt32(buffer, 28);
        return new Descriptor(ReadString(vendorOffset), ReadString(productOffset), ReadString(revisionOffset), ReadString(serialOffset), busType);
    }

    private static string BusName(uint busType) => busType switch
    {
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        11 => "SATA",
        12 => "SCSI",
        17 => "NVMe",
        _ => busType == 0 ? "—" : "Bus " + busType,
    };

    private sealed record IdentifyResult(string Model, string Serial, string Firmware);

    private static IdentifyResult? AtaIdentify(SafeFileHandle handle)
    {
        var data = AtaCommand(handle, 0xEC, 0x00, 0x00, 0x00, 0xA0, 512);
        if (data is null) return null;
        string Words(int start, int count)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var value = BitConverter.ToUInt16(data, (start + i) * 2);
                builder.Append((char)(value >> 8)).Append((char)(value & 0xFF));
            }
            return builder.ToString().Trim(' ', '\0');
        }
        var model = Words(27, 20);
        var serial = Words(10, 10);
        var firmware = Words(23, 4);
        if (model.Length == 0 && serial.Length == 0) return null;
        return new IdentifyResult(model, serial, firmware);
    }

    private sealed record SmartAttribute(byte Id, ushort Flags, byte Value, byte Worst, byte Threshold, ulong Raw);

    private static List<SmartAttribute>? AtaSmartRead(SafeFileHandle handle)
    {
        var data = AtaCommand(handle, 0xB0, 0xD0, 0x01, 0x4F, 0xC2, 512);
        if (data is null) return null;
        var thresholds = AtaCommand(handle, 0xB0, 0xD1, 0x01, 0x4F, 0xC2, 512);
        var attributes = new List<SmartAttribute>();
        for (var i = 0; i < 30; i++)
        {
            var offset = 2 + i * 12;
            if (offset + 12 > data.Length) break;
            var id = data[offset];
            if (id == 0) continue;
            var flags = BitConverter.ToUInt16(data, offset + 1);
            var value = data[offset + 3];
            var worst = data[offset + 4];
            var rawBytes = new byte[6];
            Array.Copy(data, offset + 5, rawBytes, 0, 6);
            var raw = BitConverter.ToUInt64(rawBytes.Concat(new byte[2]).ToArray(), 0);
            byte threshold = 0;
            if (thresholds is not null && offset + 12 <= thresholds.Length)
            {
                threshold = thresholds[offset + 1];
            }
            attributes.Add(new SmartAttribute(id, flags, value, worst, threshold, raw));
        }
        return attributes.Count > 0 ? attributes : null;
    }

    /// <summary>发一条 ATA PASS-THROUGH 命令，成功时返回 512 字节数据段。</summary>
    /// <summary>一条 SMART 属性（NVMe 没有阈值/最差值，用 -1 表示不适用）。</summary>
    public sealed record SmartRow(byte Id, string Name, string Current, string Worst, string Threshold, string Raw, bool Warning);

    /// <summary>读 SMART 明细表：ATA 走 SMART READ DATA，NVMe 走 log page 0x02（与 CrystalDiskInfo 同源）。</summary>
    public static List<SmartRow> ReadSmart(out string device)
    {
        device = "";
        var rows = new List<SmartRow>();
        for (uint index = 0; index < 8; index++)
        {
            var path = @"\\.\PhysicalDrive" + index;
            using var handle = CreateFileW(path, FileAccessRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) continue;
            var descriptor = ReadDescriptor(handle);
            if (descriptor is null) continue;
            device = descriptor.Product ?? descriptor.Vendor ?? path;

            if (descriptor.BusType == 0x11 || descriptor.BusType == 0x0A)
            {
                var log = NvmeSmartLog(handle);
                if (log is not null) return NvmeRows(log);
                continue;
            }

            var attributes = AtaSmartRead(handle);
            if (attributes is null) continue;
            foreach (var attribute in attributes)
            {
                if (attribute.Id == 0) continue;
                var name = SmartName(attribute.Id);
                var warning = attribute.Threshold > 0 && attribute.Value <= attribute.Threshold;
                rows.Add(new SmartRow(attribute.Id, name, attribute.Value.ToString(), attribute.Worst.ToString("X2"),
                    attribute.Threshold.ToString("X2"), "0x" + attribute.Raw.ToString("X12"), warning));
            }
            return rows;
        }
        return rows;
    }

    /// <summary>ATA SMART 属性名（CrystalDiskInfo 用同一套民间通用命名）。</summary>
    private static string SmartName(byte id)
    {
        var key = "L.Hardware.Disk.Smart." + id.ToString("X2");
        var text = Loc.Get(key);
        return text == key ? SmartNameEnglish(id) : text;
    }

    private static string SmartNameEnglish(byte id) => id switch
    {
        1 => "Raw Read Error Rate",
        2 => "Throughput Performance",
        3 => "Spin-Up Time",
        4 => "Start/Stop Count",
        5 => "Reallocated Sectors Count",
        6 => "Read Channel Margin",
        7 => "Seek Error Rate",
        8 => "Seek Time Performance",
        9 => "Power-On Hours",
        10 => "Spin Retry Count",
        11 => "Recalibration Retries",
        12 => "Power Cycle Count",
        13 => "Soft Read Error Rate",
        22 => "Helium Level",
        170 => "Available Reserved Space",
        171 => "SSD Program Fail Count",
        172 => "SSD Erase Fail Count",
        173 => "SSD Wear Leveling Count",
        174 => "Unexpected Power Loss Count",
        175 => "Power Loss Protection Failure",
        176 => "Erase Fail Count",
        177 => "Wear Range Delta",
        178 => "Used Reserved Block Count",
        179 => "Used Reserved Block Count Total",
        180 => "Unused Reserved Block Count Total",
        181 => "Program Fail Count Total",
        182 => "Erase Fail Count",
        183 => "Runtime Bad Block",
        184 => "End-to-End Error",
        185 => "Head Stability",
        186 => "Induced Op-Vibration Detection",
        187 => "Reported Uncorrectable Errors",
        188 => "Command Timeout",
        189 => "High Fly Writes",
        190 => "Airflow Temperature",
        191 => "G-Sense Error Rate",
        192 => "Power-Off Retract Count",
        193 => "Load Cycle Count",
        194 => "Temperature",
        195 => "Hardware ECC Recovered",
        196 => "Reallocation Event Count",
        197 => "Current Pending Sector Count",
        198 => "Offline Uncorrectable",
        199 => "UltraDMA CRC Error Count",
        200 => "Multi-Zone Error Rate",
        201 => "Soft Read Error Rate",
        202 => "Data Address Mark Errors",
        203 => "Run Out Cancel",
        204 => "Soft ECC Correction",
        205 => "Thermal Asperity Rate",
        206 => "Flying Height",
        207 => "Spin High Current",
        208 => "Spin Buzz",
        209 => "Offline Seek Performance",
        220 => "Disk Shift",
        221 => "G-Sense Error Rate",
        222 => "Loaded Hours",
        223 => "Load/Unload Retry Count",
        224 => "Load Friction",
        225 => "Load/Unload Cycle Count",
        226 => "Load-In Time",
        227 => "Torque Amplification Count",
        228 => "Power-Off Retract Count",
        230 => "GMR Head Amplitude",
        231 => "Temperature",
        232 => "Available Reserved Space",
        233 => "Media Wearout Indicator",
        240 => "Head Flying Hours",
        241 => "Total LBAs Written",
        242 => "Total LBAs Read",
        250 => "Read Error Retry Rate",
        _ => string.Format("ID {0:X2}", id)
    };

    /// <summary>把 NVMe SMART/Health Information Log 拆成 CDI 风格的属性行。</summary>
    private static List<SmartRow> NvmeRows(byte[] log)
    {
        ushort Word(int offset) => (ushort)(log[offset] | (log[offset + 1] << 8));
        ulong Qword(int offset) => BitConverter.ToUInt64(log, offset);

        var rows = new List<SmartRow>();
        rows.Add(new SmartRow(0x01, NvmeName(0x01, "Critical Warning"), "0x" + log[0].ToString("X2"), "—", "—", log[0].ToString(), log[0] != 0));
        rows.Add(new SmartRow(0x02, NvmeName(0x02, "Composite Temperature"), FormatTemperature((Word(1) - 273).ToString()), "—", "—", Word(1).ToString(), false));
        rows.Add(new SmartRow(0x03, NvmeName(0x03, "Available Spare"), log[3] + " %", "—", "—", log[3].ToString(), log[3] < 10));
        rows.Add(new SmartRow(0x04, NvmeName(0x04, "Available Spare Threshold"), log[4] + " %", "—", "—", log[4].ToString(), false));
        rows.Add(new SmartRow(0x05, NvmeName(0x05, "Percentage Used"), log[5] + " %", "—", "—", log[5].ToString(), log[5] >= 100));
        static string Bytes(ulong units)
        {
            var bytes = units * 512000UL;
            return bytes >= 1_000_000_000_000UL
                ? (bytes / 1_000_000_000_000UL) + " TB"
                : (bytes / 1_000_000_000UL) + " GB";
        }
        rows.Add(new SmartRow(0x06, NvmeName(0x06, "Data Units Read"), Bytes(Qword(32)), "—", "—", Qword(32).ToString(), false));
        rows.Add(new SmartRow(0x07, NvmeName(0x07, "Data Units Written"), Bytes(Qword(48)), "—", "—", Qword(48).ToString(), false));
        rows.Add(new SmartRow(0x08, NvmeName(0x08, "Host Read Commands"), Qword(64).ToString(), "—", "—", Qword(64).ToString(), false));
        rows.Add(new SmartRow(0x09, NvmeName(0x09, "Host Write Commands"), Qword(80).ToString(), "—", "—", Qword(80).ToString(), false));
        rows.Add(new SmartRow(0x0A, NvmeName(0x0A, "Controller Busy Time"), Qword(96) + " min", "—", "—", Qword(96).ToString(), false));
        rows.Add(new SmartRow(0x0B, NvmeName(0x0B, "Power Cycles"), Qword(112).ToString(), "—", "—", Qword(112).ToString(), false));
        rows.Add(new SmartRow(0x0C, NvmeName(0x0C, "Power On Hours"), Qword(128).ToString(), "—", "—", Qword(128).ToString(), false));
        rows.Add(new SmartRow(0x0D, NvmeName(0x0D, "Unsafe Shutdowns"), Qword(144).ToString(), "—", "—", Qword(144).ToString(), false));
        rows.Add(new SmartRow(0x0E, NvmeName(0x0E, "Media and Data Integrity Errors"), Qword(160).ToString(), "—", "—", Qword(160).ToString(), Qword(160) > 0));
        rows.Add(new SmartRow(0x0F, NvmeName(0x0F, "Number of Error Information Log Entries"), Qword(176).ToString(), "—", "—", Qword(176).ToString(), Qword(176) > 0));
        rows.Add(new SmartRow(0x10, NvmeName(0x10, "Warning Composite Temperature Time"), BitConverter.ToUInt32(log, 192) + " min", "—", "—", BitConverter.ToUInt32(log, 192).ToString(), false));
        rows.Add(new SmartRow(0x11, NvmeName(0x11, "Critical Composite Temperature Time"), BitConverter.ToUInt32(log, 196) + " min", "—", "—", BitConverter.ToUInt32(log, 196).ToString(), false));
        for (var sensor = 0; sensor < 8; sensor++)
        {
            var offset = 200 + sensor * 2;
            if (offset + 1 >= log.Length) break;
            var temperature = Word(offset) - 273;
            if (temperature <= 0) continue;
            var sensorName = string.Format(NvmeName(0x12, "Temperature Sensor {0}"), sensor + 1);
            rows.Add(new SmartRow((byte)(0x12 + sensor), sensorName, FormatTemperature(temperature.ToString()), "—", "—", Word(offset).ToString(), false));
        }
        return rows;
    }

    /// <summary>设置 AAM（ATA SET FEATURES 0xEF / 0x42）或 APM（0xEF / 0x05）。</summary>
    public static bool SetAam(byte value)
    {
        using var handle = OpenFirstAta();
        if (handle is null) return false;
        AtaCommand(handle, 0xEF, 0x42, value, 0, 0, 0);
        return true;
    }

    public static bool SetApm(byte value)
    {
        using var handle = OpenFirstAta();
        if (handle is null) return false;
        AtaCommand(handle, 0xEF, 0x05, value, 0, 0, 0);
        return true;
    }

    private static SafeFileHandle? OpenFirstAta()
    {
        for (uint index = 0; index < 8; index++)
        {
            var handle = CreateFileW(@"\\.\PhysicalDrive" + index, FileAccessRead, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) continue;
            var descriptor = ReadDescriptor(handle);
            if (descriptor is not null && descriptor.BusType is not (0x11 or 0x0A)) return handle;
            handle.Dispose();
        }
        return null;
    }

    private static byte[]? AtaCommand(SafeFileHandle handle, byte command, byte features, byte sectorCount, byte cylLow, byte cylHigh, int length)
    {
        var headerSize = Marshal.SizeOf<AtaPassThrough>();
        var total = headerSize + length;
        var buffer = Marshal.AllocHGlobal(total);
        try
        {
            for (var i = 0; i < total; i++) Marshal.WriteByte(buffer, i, 0);
            var header = new AtaPassThrough
            {
                Length = (ushort)headerSize,
                AtaFlags = AtaFlagsDataIn,
                TimeOutValue = 4,
                DataTransferLength = (uint)length,
                DataBufferOffset = (IntPtr)headerSize,
                CurrentTaskFile = [features, sectorCount, 0x01, cylLow, cylHigh, 0xA0, command, 0x00],
            };
            Marshal.StructureToPtr(header, buffer, false);
            if (!DeviceIoControl(handle, IoctlAtaPassThroughDirect, buffer, total, buffer, total, out _, IntPtr.Zero))
            {
                return null;
            }
            var result = new byte[length];
            Marshal.Copy((IntPtr)(buffer.ToInt64() + headerSize), result, 0, length);
            var status = Marshal.ReadByte(buffer, headerSize - 8 + 6);
            if ((status & 0x01) != 0) return null; // error bit
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileAccessRead = GenericRead;
    private const uint FileAccessWrite = GenericWrite;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct AtaPassThrough
    {
        public ushort Length;
        public ushort AtaFlags;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte ReservedAsUchar;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public uint ReservedAsUlong;
        public IntPtr DataBufferOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] PreviousTaskFile;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] CurrentTaskFile;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, IntPtr inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
    private static extern bool DeviceIoControlOut(SafeFileHandle device, uint controlCode, IntPtr inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")]
    private static extern bool DeviceIoControlBuffers(SafeFileHandle device, uint controlCode, byte[] inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}