using System.Text.Json;

namespace DeepSeekCHAN.Services.Drivers;

public sealed class DriverStoreSettings
{
    public string Backend { get; set; } = "Native";

    public string OfflinePath { get; set; } = string.Empty;

    public bool IncludeBootCritical { get; set; }

    public bool WarnBeforeUnused { get; set; } = true;

    public bool ShowDetails { get; set; } = true;

    public double DetailsWidth { get; set; } = 360;

    public static string SettingsPath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "drivers.json");
        }
    }

    public static DriverStoreSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                return JsonSerializer.Deserialize<DriverStoreSettings>(File.ReadAllText(SettingsPath)) ?? new DriverStoreSettings();
            }
        }
        catch
        {
        }

        return new DriverStoreSettings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    public DriverBackend BackendValue => Enum.TryParse<DriverBackend>(this.Backend, out var backend) ? backend : DriverBackend.Native;
}
