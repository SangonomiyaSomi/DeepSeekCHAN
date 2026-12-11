namespace DeepSeekCHAN.Services.Hardware;

/// <summary>一条硬件信息：Group/LabelKey 是 i18n 键（L.Hardware.*），Value 是已格式化文本。</summary>
public sealed record HardwareItem(string Group, string LabelKey, string Value);

public static class HardwareFormat
{
    public static string Bytes(long value)
    {
        if (value <= 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = value;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return size >= 100 ? $"{size:0} {units[unit]}" : $"{size:0.#} {units[unit]}";
    }

    public static string Mhz(uint value) => value == 0 ? "—" : $"{value} MHz";
}
