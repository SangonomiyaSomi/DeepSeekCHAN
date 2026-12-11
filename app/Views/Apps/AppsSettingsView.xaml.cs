using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Apps;

public sealed partial class AppsSettingsView : UserControl
{
    public AppsSettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadFromSettings();
    }

    private void LoadFromSettings()
    {
        var settings = AppsSettings.Current;
        FilterPaneSwitch.IsOn = settings.ShowFilterPane;
        DetailsPaneSwitch.IsOn = settings.ShowDetailsPane;
        SearchModeBox.SelectedIndex = Math.Clamp(settings.SearchMode, 0, 2);
        ExactSwitch.IsOn = settings.ExactMatch;
        SimilarSwitch.IsOn = settings.IncludeSimilar;
        RealtimeSwitch.IsOn = settings.RealTimeSearch;
        CaseSwitch.IsOn = settings.CaseSensitive;
        IgnoreSpecialSwitch.IsOn = settings.IgnoreSpecialChars;
        ScanResidueSwitch.IsOn = settings.ScanResidue;
        SelectFolderSwitch.IsOn = settings.SelectFileResidue;
        SelectRegistrySwitch.IsOn = settings.SelectRegistryResidue;
        InteractiveSwitch.IsOn = settings.InteractiveInstall;
        RemoveDataSwitch.IsOn = settings.RemoveDataOnUninstall;
        AdminSwitch.IsOn = settings.RunAsAdministrator;
        SkipHashSwitch.IsOn = settings.SkipHashCheck;
        PreReleaseSwitch.IsOn = settings.InstallPreRelease;
        UninstallPreviousSwitch.IsOn = settings.UninstallPreviousVersions;
        ArchitectureBox.SelectedIndex = settings.DefaultArchitecture switch { "x64" => 1, "x86" => 2, "arm64" => 3, _ => 0 };
        ScopeBox.SelectedIndex = settings.DefaultScope switch { "user" => 1, "machine" => 2, _ => 0 };
        StatusText.Text = "";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppsSettings.Current;
        settings.ShowFilterPane = FilterPaneSwitch.IsOn;
        settings.ShowDetailsPane = DetailsPaneSwitch.IsOn;
        settings.SearchMode = Math.Max(0, SearchModeBox.SelectedIndex);
        settings.ExactMatch = ExactSwitch.IsOn;
        settings.IncludeSimilar = SimilarSwitch.IsOn;
        settings.RealTimeSearch = RealtimeSwitch.IsOn;
        settings.CaseSensitive = CaseSwitch.IsOn;
        settings.IgnoreSpecialChars = IgnoreSpecialSwitch.IsOn;
        settings.ScanResidue = ScanResidueSwitch.IsOn;
        settings.SelectFileResidue = SelectFolderSwitch.IsOn;
        settings.SelectRegistryResidue = SelectRegistrySwitch.IsOn;
        settings.InteractiveInstall = InteractiveSwitch.IsOn;
        settings.RemoveDataOnUninstall = RemoveDataSwitch.IsOn;
        settings.RunAsAdministrator = AdminSwitch.IsOn;
        settings.SkipHashCheck = SkipHashSwitch.IsOn;
        settings.InstallPreRelease = PreReleaseSwitch.IsOn;
        settings.UninstallPreviousVersions = UninstallPreviousSwitch.IsOn;
        settings.DefaultArchitecture = ArchitectureBox.SelectedIndex switch { 1 => "x64", 2 => "x86", 3 => "arm64", _ => "" };
        settings.DefaultScope = ScopeBox.SelectedIndex switch { 1 => "user", 2 => "machine", _ => "" };
        settings.Save();
        StatusText.Text = Loc.Get("L.Apps.SettingsSaved");
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        AppsSettings.Current.Reset();
        LoadFromSettings();
        StatusText.Text = Loc.Get("L.Apps.SettingsReset");
    }
}