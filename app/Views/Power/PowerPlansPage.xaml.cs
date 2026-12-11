using System.Collections.ObjectModel;
using System.Diagnostics;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Power;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace DeepSeekCHAN.Views.Power;

public sealed partial class PowerPlansPage : Page
{
    private PowerSnapshot? _snapshot;
    private PowerSettingItem? _selected;
    private bool _updating;
    private bool _busy;

    public PowerPlansPage()
    {
        InitializeComponent();
        Loaded += PowerPlansPage_Loaded;
    }

    private static void Dbg(string message) { }

    private async void PowerPlansPage_Loaded(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async Task ReloadAsync()
    {
        if (_busy) return;
        SetBusy(true);
        StatusText.Text = Loc.Get("L.Power.Loading");
        FooterStatus.Text = Loc.Get("L.Power.Loading");
        try
        {
            PowerSnapshot snapshot = await Task.Run(PowerPlanService.Load);
            _snapshot = snapshot;
            _selected = null;
            PlanSummaryText.Text = string.Format(Loc.Get("L.Power.Summary"), snapshot.Schemes.Count, snapshot.Settings.Count);
            BuildTree(SearchBox.Text);
            SelectedTitle.Text = Loc.Get("L.Power.NoSelection");
            SelectedSubgroup.Text = "";
            SelectedDescription.Text = "";
            SelectedRange.Text = "";
            SelectedGuid.Text = "";
            HiddenCheck.IsChecked = false;
            HiddenCheck.IsEnabled = false;
            OpenRegistryButton.IsEnabled = false;
            ValuesList.ItemsSource = null;
            ApplyButton.IsEnabled = false;
            StatusText.Text = Loc.Get("L.Power.Loaded");
            FooterStatus.Text = string.Format(Loc.Get("L.Power.LoadedDetail"), snapshot.Schemes.Count, snapshot.Settings.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
            FooterStatus.Text = StatusText.Text;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Progress.IsActive = busy;
        RefreshButton.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy && _snapshot is not null;
        UnhideAllButton.IsEnabled = !busy && _snapshot is not null;
        SaveScriptButton.IsEnabled = !busy && _snapshot is not null;
        ApplyButton.IsEnabled = !busy && _snapshot is not null && _snapshot.Settings.Any(s => s.Dirty);
    }

    private void BuildTree(string? filter)
    {
        SettingsTree.RootNodes.Clear();
        if (_snapshot is null) return;
        string query = (filter ?? "").Trim();
        bool HasMatch(PowerSettingItem item) =>
            query.Length == 0 ||
            item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            item.SubgroupName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            item.Id.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);

        foreach (var group in _snapshot.Settings.GroupBy(s => s.SubgroupName))
        {
            var all = group.ToList();
            var shown = all.Where(HasMatch).ToList();
            if (shown.Count == 0 && !group.Key.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (shown.Count == 0) shown = all;
            var groupItem = new PowerTreeItem { IsGroup = true, Name = $"{group.Key} ({shown.Count})" };
            TreeViewNode groupNode = new() { Content = groupItem, IsExpanded = true };
            foreach (PowerSettingItem setting in shown)
            {
                string subtitle = string.IsNullOrWhiteSpace(setting.Description) ? setting.Id.ToString() : setting.Description;
                groupNode.Children.Add(new TreeViewNode { Content = new PowerTreeItem { Name = setting.Name, Subtitle = subtitle, Setting = setting } });
            }
            SettingsTree.RootNodes.Add(groupNode);
        }
    }

    private void SettingsTree_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args)
    {
        if (sender.SelectedNode?.Content is PowerTreeItem item && item.Setting is not null)
        {
            ShowSetting(item.Setting);
        }
    }

    private void SettingsTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is PowerTreeItem { Setting: PowerSettingItem setting })
            ShowSetting(setting);
    }

    private void ShowSetting(PowerSettingItem setting)
    {
        _selected = setting;
        _updating = true;
        try
        {
            SelectedTitle.Text = setting.Name;
            SelectedSubgroup.Text = setting.SubgroupName;
            SelectedDescription.Text = string.IsNullOrWhiteSpace(setting.Description) ? Loc.Get("L.Power.NoDescription") : setting.Description;
            SelectedRange.Text = setting.IsRanged
                ? string.Format(Loc.Get("L.Power.RangeText"), setting.Min, setting.Max, setting.Increment, setting.Units)
                : string.Format(Loc.Get("L.Power.PossibleText"), setting.PossibleValues.Count);
            SelectedGuid.Text = $"{setting.SubgroupId:D} / {setting.Id:D}";
            HiddenCheck.IsEnabled = true;
            HiddenCheck.IsChecked = setting.Hidden;
            OpenRegistryButton.IsEnabled = true;
            var rows = new List<PowerValueRow>();
            foreach (PowerSchemeInfo scheme in _snapshot!.Schemes.Concat(_snapshot.Overlays))
            {
                var row = new PowerValueRow(setting, scheme, _snapshot.IsMobile);
                row.DirtyChanged += (_, _) => UpdateDirty();
                rows.Add(row);
            }
            ValuesList.ItemsSource = rows;
            UpdateDirty();
        }
        finally
        {
            _updating = false;
        }
    }

    private void UpdateDirty()
    {
        ApplyButton.IsEnabled = !_busy && _snapshot is not null && _snapshot.Settings.Any(s => s.Dirty);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        SetBusy(true);
        try
        {
            bool ok = PowerPlanService.Apply(_snapshot.Settings);
            StatusText.Text = ok ? Loc.Get("L.Power.Applied") : Loc.Get("L.Power.ApplyPartial");
            FooterStatus.Text = StatusText.Text;
            UpdateDirty();
            if (_selected is not null) ShowSetting(_selected);
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
        }
        finally
        {
            SetBusy(false);
            UpdateDirty();
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || App.Shell is null) return;
        string? path = await PickerHelper.PickSaveFileAsync(App.Shell, "power-settings.xml", ".xml", "XML");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            PowerPlanService.Export(path, _snapshot);
            StatusText.Text = Loc.Get("L.Power.Exported");
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        string? path = await PickerHelper.PickFileAsync(App.Shell, "*.xml");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            int changes = PowerPlanService.Import(path);
            StatusText.Text = string.Format(Loc.Get("L.Power.Imported"), changes);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.ImportFailed"), ex.Message);
        }
    }

    private async void UnhideAll_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        try
        {
            int count = 0;
            foreach (PowerSettingItem setting in _snapshot.Settings.Where(s => s.Hidden).ToArray())
            {
                setting.Hidden = false;
                count++;
            }
            StatusText.Text = string.Format(Loc.Get("L.Power.Unhidden"), count);
            if (_selected is not null) ShowSetting(_selected);
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
        }
        await Task.CompletedTask;
    }

    private async void SaveScript_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || App.Shell is null) return;
        string? path = await PickerHelper.PickSaveFileAsync(App.Shell, "apply-power-settings.cmd", ".cmd", "Command script");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            PowerPlanService.SaveScript(path, _snapshot);
            StatusText.Text = Loc.Get("L.Power.ScriptSaved");
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
        }
    }

    private void OpenWindows_Click(object sender, RoutedEventArgs e) => PowerPlanService.OpenWindowsPowerSettings();

    private void OpenRegistry_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit");
            key?.SetValue("Lastkey", _selected.GetRegistryPath());
            Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = string.Format(Loc.Get("L.Power.Error"), ex.Message);
        }
    }

    private void HiddenCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_updating || _selected is null || HiddenCheck.IsChecked is null) return;
        try
        {
            _selected.Hidden = HiddenCheck.IsChecked.Value;
            StatusText.Text = Loc.Get("L.Power.HiddenChanged");
        }
        catch (Exception ex)
        {
            _updating = true;
            HiddenCheck.IsChecked = _selected.Hidden;
            _updating = false;
            StatusText.Text = string.Format(Loc.Get("L.Power.HiddenFailed"), ex.Message);
        }
    }

    private void SetActive_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PowerValueRow row } || _snapshot is null) return;
        bool ok = row.IsOverlay ? PowerPlanService.SetActiveOverlay(row.Scheme.Id) : PowerPlanService.SetActiveScheme(row.Scheme.Id);
        if (!ok)
        {
            StatusText.Text = Loc.Get("L.Power.SetActiveFailed");
            return;
        }
        foreach (PowerValueRow item in ((IEnumerable<PowerValueRow>)ValuesList.ItemsSource))
        {
            item.IsActive = item.Scheme.IsOverlay ? _snapshot.ActiveOverlay == item.Scheme.Id : _snapshot.ActiveScheme == item.Scheme.Id;
        }
        StatusText.Text = Loc.Get("L.Power.SetActiveDone");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => BuildTree(SearchBox.Text);
}