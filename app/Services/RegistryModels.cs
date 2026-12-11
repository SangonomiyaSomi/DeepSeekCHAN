using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services;

public enum RegHiveKind { LocalMachine, CurrentUser, Users }

public sealed record RegistryCategoryInfo(string Key, string LabelKey, string DescriptionKey, bool RecommendedOnlyDefault = false);

public sealed record RegistryIssue(
    string CategoryKey, RegHiveKind Hive, string HiveLabel, string KeyPath, string? ValueName,
    string Detail, bool Recommended = true, bool Removable = false)
{
    public bool IsKey => ValueName is null;
    public string FullPath => HiveLabel + "\\" + KeyPath;
    public string Target => IsKey ? FullPath : (ValueName!.Length == 0 ? FullPath + "  (默认值)" : FullPath + "  ::  " + ValueName);
}

public sealed record RegistryScanProgress(int CategoryIndex, int CategoryCount, string CategoryLabel, int Found, string Current);

public sealed record RegistryCleanResult(int Deleted, int Failed, string? BackupPath, bool NeedsAdmin);

public sealed record HiveAnalysis(string Name, string RootPath, string FilePath, long OriginalBytes, long CompactedBytes, bool CanOptimize, string? Error)
{
    public long SavedBytes => Math.Max(0, OriginalBytes - CompactedBytes);
    public double SavedPercent => OriginalBytes <= 0 ? 0 : SavedBytes * 100.0 / OriginalBytes;
}

public sealed record RegistryOptimizeResult(int Completed, int Failed, long SavedBytes, bool NeedsReboot, string Detail);

public sealed class RegistrySettings
{
    public bool BackupBeforeClean { get; set; }
    public bool CreateRestorePoint { get; set; }
    public string UserScope { get; set; } = "AllUsers";
    public List<string> Exclusions { get; set; } = new();
    public List<string> ScanCategories { get; set; } = new();
    [JsonIgnore] public string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN", "registry.json");
    [JsonIgnore] public string BackupFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN", "RegistryBackups");

    public static RegistrySettings Load()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN", "registry.json");
            if (File.Exists(path))
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<RegistrySettings>(File.ReadAllText(path));
                if (loaded is not null) return loaded;
            }
        }
        catch { }
        return new RegistrySettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}