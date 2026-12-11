using System.Text.Json;

namespace DeepSeekCHAN.Services.Apps;

public sealed class AppsSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeepSeekCHAN", "apps.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public bool ShowFilterPane { get; set; } = true;
    public bool ShowDetailsPane { get; set; } = true;

    public int SearchMode { get; set; }
    public bool ExactMatch { get; set; }
    public bool IncludeSimilar { get; set; } = true;
    public bool RealTimeSearch { get; set; } = true;
    public bool CaseSensitive { get; set; }
    public bool IgnoreSpecialChars { get; set; }

    public bool ScanResidue { get; set; } = true;
    public bool SelectFileResidue { get; set; } = true;
    public bool SelectRegistryResidue { get; set; } = true;

    public bool InteractiveInstall { get; set; }
    public bool RemoveDataOnUninstall { get; set; }
    public bool RunAsAdministrator { get; set; }
    public bool SkipHashCheck { get; set; }
    public bool InstallPreRelease { get; set; }
    public bool UninstallPreviousVersions { get; set; }
    public string DefaultArchitecture { get; set; } = "";
    public string DefaultScope { get; set; } = "";
    public List<string> HiddenPages { get; set; } = new();
    public Dictionary<string, string> PythonRequests { get; set; } = new();

    public static AppsSettings Current { get; private set; } = Load();

    public event EventHandler? Changed;

    private static AppsSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppsSettings>(json, JsonOptions);
                if (loaded is not null) return loaded;
            }
        }
        catch
        {
            // Fall back to defaults when the settings file cannot be read.
        }
        return new AppsSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // Settings are best-effort; the UI remains usable without persistence.
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Reset()
    {
        ShowFilterPane = true;
        ShowDetailsPane = true;
        SearchMode = 0;
        ExactMatch = false;
        IncludeSimilar = true;
        RealTimeSearch = true;
        CaseSensitive = false;
        IgnoreSpecialChars = false;
        ScanResidue = true;
        SelectFileResidue = true;
        SelectRegistryResidue = true;
        InteractiveInstall = false;
        RemoveDataOnUninstall = false;
        RunAsAdministrator = false;
        SkipHashCheck = false;
        InstallPreRelease = false;
        UninstallPreviousVersions = false;
        DefaultArchitecture = "";
        DefaultScope = "";
        HiddenPages = new();
        PythonRequests = new();
        Save();
    }
}