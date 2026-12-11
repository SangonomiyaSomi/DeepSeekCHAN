using System.Text.Json;

namespace DeepSeekCHAN.Services;

public sealed class AppSettings
{
    public string Language { get; set; } = "zh-Hans";
    public bool ExpertMode { get; set; }
    public int CleanupDifferMode { get; set; } = 2;
    public string CompactOsCompression { get; set; } = "Xpress4k";
    /// <summary>碎片整理使用的引擎：0 = Windows、1 = O&amp;O Defrag、2 = DSH（自研）。</summary>
    public int DefragEngine { get; set; }

    // 磁盘页（对照 CrystalDiskInfo 的「高级设置」与「特殊方案」）
    public int DiskRefreshSeconds { get; set; } = 5;
    public int DiskTempWarning { get; set; } = 55;
    public bool DiskHideSerial { get; set; }
    public bool DiskRawHex { get; set; }
    public bool DiskHideNonSmart { get; set; }
    public int DiskAam { get; set; } = 254;
    public int DiskApm { get; set; } = 128;
    public bool DiskAutoAamApm { get; set; }
    public int DiskHealthTemp { get; set; } = 60;
    public int DiskAlertTemp { get; set; } = 55;
    /// <summary>0 = 摄氏度，1 = 华氏度。</summary>
    public int DiskTempType { get; set; }
    public bool DiskAutoDetect { get; set; } = true;

    public int DiskSortMode { get; set; }
    public int DiskMaxDrives { get; set; } = 9;
    public bool DiskAdvancedSearch { get; set; }
    public bool DiskAtaPassThrough { get; set; } = true;
    /// <summary>USB 桥接（SCSI_ATA_TRANSLATION）里已启用的桥名单；空表示全部禁用。</summary>
    public List<string> DiskUsbBridges { get; set; } = [];
    /// <summary>CSMI 模式：0 自动检测、1 仅 RAID 卷、2 所有硬盘、3 禁用。</summary>
    public int DiskCsmiMode { get; set; }
    public bool DiskAmdRc2 { get; set; }
    public bool DiskMegaRaid { get; set; }
    public bool DiskIntelVroc { get; set; }

    public bool DiskHideSmart { get; set; }
    public bool DiskHideRaid { get; set; }
    public bool DiskSpecialSamsung { get; set; }
    public bool DiskSpecialIe8 { get; set; }
    public bool DiskSpecialIgnoreC4 { get; set; }

    /// <summary>硬件信息页上次停留的标签（0 CPU / 1 磁盘 / 2 GPU）。</summary>
    public int HardwareTab { get; set; }
    public int HardwareGpuTab { get; set; }

    /// <summary>高级页上次选择的分类（如 AdvGeneral / AdvOpenCL）。</summary>
    public string HardwareAdvCategory { get; set; } = "AdvGeneral";

    /// <summary>启动时默认选中的导航页 Tag，空或未知时回落到第一个导航项。</summary>
    public string StartPage { get; set; } = "hardware";

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (loaded is not null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}