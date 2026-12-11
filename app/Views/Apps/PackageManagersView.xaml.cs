using System.Collections.ObjectModel;
using System.Diagnostics;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Apps;

public sealed partial class PackageManagersView : UserControl
{
    private readonly ObservableCollection<AppManagerInfo> _managers = new();
    private AppManagerInfo? _selected;
    private bool _loaded;
    private bool _busy;
    private bool _updating;

    public PackageManagersView()
    {
        InitializeComponent();
        ManagerList.ItemsSource = _managers;
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _ = LoadAsync();
        };
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = Loc.Get("L.Apps.ManagerLoading");
        var selectedId = _selected?.Id;
        try
        {
            var managers = await AppsEngine.GetManagersAsync();
            _updating = true;
            _managers.Clear();
            foreach (var manager in managers) _managers.Add(manager);
            _updating = false;

            AppManagerInfo? pick = null;
            if (selectedId is not null)
                pick = _managers.FirstOrDefault(m => string.Equals(m.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            pick ??= _managers.FirstOrDefault();
            ManagerList.SelectedItem = pick;
            ShowDetails(pick);

            StatusText.Text = managers.Count == 0
                ? Loc.Get("L.Apps.ManagerNone")
                : string.Format(Loc.Get("L.Apps.ManagerCount"), managers.Count);
        }
        catch (Exception ex)
        {
            _updating = false;
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private void ShowDetails(AppManagerInfo? manager)
    {
        _selected = manager;
        _updating = true;
        if (manager is null)
        {
            DetailNoSelection.Visibility = Visibility.Visible;
            DetailName.Text = "";
            DetailId.Text = "";
            DetailStatus.Text = "";
            DetailVersion.Text = "";
            DetailPath.Text = "";
            DetailEnabled.IsOn = false;
            DetailEnabled.IsEnabled = false;
            ReloadButton.IsEnabled = false;
            OpenFolderButton.IsEnabled = false;
            SavePathButton.IsEnabled = false;
            ResetPathButton.IsEnabled = false;
            PathBox.Text = "";
            DetailResult.Text = "";
            _updating = false;
            return;
        }

        DetailNoSelection.Visibility = Visibility.Collapsed;
        DetailName.Text = manager.DisplayName;
        DetailId.Text = manager.Id;
        DetailStatus.Text = manager.StatusText;
        var version = manager.Version.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        DetailVersion.Text = string.IsNullOrWhiteSpace(version) ? "—" : version;
        DetailPath.Text = string.IsNullOrWhiteSpace(manager.ExecutablePath) ? "—" : manager.ExecutablePath;
        DetailEnabled.IsOn = manager.Enabled;
        DetailEnabled.IsEnabled = true;
        ReloadButton.IsEnabled = true;
        OpenFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(manager.ExecutablePath);
        SavePathButton.IsEnabled = true;
        ResetPathButton.IsEnabled = !string.IsNullOrWhiteSpace(manager.ExecutablePath);
        PathBox.Text = "";
        DetailResult.Text = "";
        _updating = false;
    }

    private async void ManagerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        ShowDetails(ManagerList.SelectedItem as AppManagerInfo);
        await Task.CompletedTask;
    }

    private async void ManagerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updating || sender is not ToggleSwitch { Tag: string id } toggle) return;
        var manager = _managers.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (manager is null || manager.Enabled == toggle.IsOn) return;

        var ok = AppsEngine.SetManagerEnabled(id, toggle.IsOn);
        if (!ok)
        {
            _updating = true;
            toggle.IsOn = !toggle.IsOn;
            _updating = false;
            StatusText.Text = Loc.Get("L.Apps.ManagerEnableFailed");
            return;
        }

        StatusText.Text = Loc.Get("L.Apps.ManagerSaved");
        await Task.Delay(900);
        await LoadAsync();
    }

    private async void DetailEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updating || _selected is null) return;
        var ok = AppsEngine.SetManagerEnabled(_selected.Id, DetailEnabled.IsOn);
        if (!ok)
        {
            _updating = true;
            DetailEnabled.IsOn = !DetailEnabled.IsOn;
            _updating = false;
            DetailResult.Text = Loc.Get("L.Apps.ManagerEnableFailed");
            return;
        }
        DetailResult.Text = Loc.Get("L.Apps.ManagerSaved");
        await Task.Delay(900);
        await LoadAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        try
        {
            await AppsEngine.ReloadManagerAsync(_selected.Id);
            await Task.Delay(600);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            DetailResult.Text = ex.Message;
        }
    }

    private async void BrowsePath_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFileAsync(App.Shell, "*.exe");
        if (path is not null) PathBox.Text = path;
    }

    private async void SavePath_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var path = PathBox.Text.Trim();
        if (path.Length > 0 && !File.Exists(path))
        {
            DetailResult.Text = Loc.Get("L.Apps.ManagerPathInvalid");
            return;
        }

        var ok = AppsEngine.SetManagerPath(_selected.Id, path);
        DetailResult.Text = ok ? Loc.Get("L.Apps.ManagerPathSaved") : Loc.Get("L.Apps.ManagerEnableFailed");
        if (!ok) return;
        await Task.Delay(900);
        await LoadAsync();
    }

    private async void ResetPath_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        AppsEngine.SetManagerPath(_selected.Id, "");
        DetailResult.Text = Loc.Get("L.Apps.ManagerPathSaved");
        await Task.Delay(900);
        await LoadAsync();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _selected?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            DetailResult.Text = Loc.Get("L.Apps.ManagerMissing");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DetailResult.Text = ex.Message;
        }
    }
}