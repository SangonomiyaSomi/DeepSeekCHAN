using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Apps;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using UniGetUI.PackageEngine.Enums;

namespace DeepSeekCHAN.Views.Apps;

public enum AppsWorkspaceMode
{
    Installed,
    Updates,
    Discover,
}

public sealed class SourceFilter : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public required string Name { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class AppsWorkspace : UserControl
{
    private readonly ObservableCollection<AppItem> _rows = new();
    private readonly ObservableCollection<SourceFilter> _sources = new();
    private List<AppItem> _all = new();
    private AppItem? _selected;
    private Uri? _homepage;
    private bool _loaded;
    private bool _busy;
    private bool _initialized;
    private bool _suppressUi;
    private bool _selectAllGuard;

    public AppsWorkspace()
    {
        InitializeComponent();
        AppsList.ItemsSource = _rows;
        SourceList.ItemsSource = _sources;
        AppsSettings.Current.Changed += Settings_Changed;
        Unloaded += (_, _) => AppsSettings.Current.Changed -= Settings_Changed;
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            ApplyModeUi();
            ApplySettingsToControls();
            ApplyPaneVisibility();
            _initialized = true;
            if (Mode != AppsWorkspaceMode.Discover) _ = LoadAsync();
            else StatusText.Text = Loc.Get("L.Apps.DiscoverHint");
        };
    }

    public AppsWorkspaceMode Mode { get; set; } = AppsWorkspaceMode.Installed;

    public void Configure(AppsWorkspaceMode mode)
    {
        Mode = mode;
        if (_loaded)
        {
            ApplyModeUi();
            if (mode != AppsWorkspaceMode.Discover) _ = LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        SetBusy(true);
        StatusText.Text = Mode == AppsWorkspaceMode.Updates
            ? Loc.Get("L.Apps.LoadingUpdates")
            : Loc.Get("L.Apps.LoadingInstalled");
        try
        {
            var items = Mode == AppsWorkspaceMode.Updates
                ? await AppsEngine.GetUpdatesAsync()
                : await AppsEngine.GetInstalledAsync();
            SetItems(items);
            StatusText.Text = items.Count == 0
                ? (Mode == AppsWorkspaceMode.Updates ? Loc.Get("L.Apps.UpToDate") : Loc.Get("L.Apps.EmptyInstalled"))
                : string.Format(Loc.Get("L.Apps.LoadedAt"), DateTime.Now.ToString("HH:mm:ss"));
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetItems(IReadOnlyList<AppItem> items)
    {
        foreach (var item in _all) item.PropertyChanged -= Item_PropertyChanged;
        _all = items.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var item in _all) item.PropertyChanged += Item_PropertyChanged;
        RebuildSources();
        ApplyFilter();
    }

    private void RebuildSources()
    {
        var selected = _sources.Where(source => source.IsSelected).Select(source => source.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = _all.Select(item => item.Source).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToArray();
        _sources.Clear();
        foreach (var name in names)
            _sources.Add(new SourceFilter { Name = name, IsSelected = selected.Count == 0 || selected.Contains(name) });
    }

    private void ApplyFilter()
    {
        if (!_initialized) return;
        var query = SearchBox.Text.Trim();
        var selectedSources = _sources.Where(source => source.IsSelected).Select(source => source.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var comparer = AppsSettings.Current.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var rows = new List<AppItem>();
        foreach (var app in _all)
        {
            if (selectedSources.Count > 0 && !selectedSources.Contains(app.Source)) continue;
            if (query.Length == 0 || Matches(app, query, comparer)) rows.Add(app);
        }

        _rows.Clear();
        foreach (var item in rows) _rows.Add(item);
        CountText.Text = string.Format(Loc.Get("L.Apps.Count"), _rows.Count);
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = Mode == AppsWorkspaceMode.Discover ? Loc.Get("L.Apps.DiscoverEmpty") : Loc.Get("L.Apps.Empty");
        if (_selected is not null && !_rows.Contains(_selected))
        {
            _selected = null;
            ShowDetails(null);
        }
        UpdateActions();
    }

    private bool Matches(AppItem app, string query, StringComparison comparison)
    {
        var mode = AppsSettings.Current.SearchMode;
        var target = mode switch
        {
            1 => app.Id,
            2 => app.Name + " " + app.Id,
            _ => app.Name,
        };
        if (AppsSettings.Current.IgnoreSpecialChars)
        {
            query = KeepQueryChars(query);
            target = KeepQueryChars(target);
        }

        if (AppsSettings.Current.ExactMatch) return string.Equals(target, query, comparison);
        if (!AppsSettings.Current.IncludeSimilar) return target.Contains(query, comparison);

        foreach (var token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!target.Contains(token, comparison)) return false;
        return true;
    }

    private static string KeepQueryChars(string value)
    {
        var chars = value.Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch)).ToArray();
        return new string(chars);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyRing.IsActive = busy;
        RefreshButton.IsEnabled = !busy;
        SearchButton.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        UpdateActions();
    }

    private void UpdateActions()
    {
        var checkedCount = _all.Count(item => item.IsChecked);
        var actionEnabled = !_busy && checkedCount > 0;
        UninstallButton.IsEnabled = actionEnabled;
        UpdateButton.IsEnabled = actionEnabled;
        UpdateAllButton.IsEnabled = !_busy && _rows.Count > 0;
        InstallButton.IsEnabled = actionEnabled;
        if (PrimaryActionButton is not null) PrimaryActionButton.IsEnabled = !_busy && _selected is not null;

        _selectAllGuard = true;
        var visible = _rows.Count;
        var checkedVisible = _rows.Count(item => item.IsChecked);
        SelectAllCheck.IsChecked = visible > 0 && checkedVisible == visible ? true : checkedVisible == 0 ? false : null;
        _selectAllGuard = false;
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppItem.IsChecked)) UpdateActions();
    }

    private void ApplyModeUi()
    {
        UninstallButton.Visibility = Mode == AppsWorkspaceMode.Installed ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Visibility = Mode == AppsWorkspaceMode.Updates ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllButton.Visibility = Mode == AppsWorkspaceMode.Updates ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.Visibility = Mode == AppsWorkspaceMode.Discover ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.Visibility = Mode == AppsWorkspaceMode.Discover ? Visibility.Visible : Visibility.Visible;
        PrimaryActionButton.Content = Mode switch
        {
            AppsWorkspaceMode.Updates => Loc.Get("L.Apps.Update"),
            AppsWorkspaceMode.Discover => Loc.Get("L.Apps.Install"),
            _ => Loc.Get("L.Apps.Uninstall"),
        };
    }

    private void ApplySettingsToControls()
    {
        _suppressUi = true;
        try
        {
            var settings = AppsSettings.Current;
            SearchNameRadio.IsChecked = settings.SearchMode == 0;
            SearchIdRadio.IsChecked = settings.SearchMode == 1;
            SearchBothRadio.IsChecked = settings.SearchMode == 2;
            ExactCheck.IsChecked = settings.ExactMatch;
            SimilarCheck.IsChecked = settings.IncludeSimilar;
            RealtimeCheck.IsChecked = settings.RealTimeSearch;
            CaseCheck.IsChecked = settings.CaseSensitive;
            IgnoreSpecialCheck.IsChecked = settings.IgnoreSpecialChars;
            FilterToggle.IsChecked = settings.ShowFilterPane;
            DetailsToggle.IsChecked = settings.ShowDetailsPane;
        }
        finally
        {
            _suppressUi = false;
        }
    }

    private void ApplyPaneVisibility()
    {
        // 窄窗口时优先保住列表：先收起详情，再收起筛选，和 UniGetUI 的行为一致。
        var width = ActualWidth > 0 ? ActualWidth : 1200;
        // 详情面板分三档：宽屏 300，中等 240，窄屏才隐藏。
        var showDetails = DetailsToggle.IsChecked == true && width >= 880;
        var detailsWidth = width >= 1180 ? 300 : 240;
        var showFilter = FilterToggle.IsChecked == true && width >= 760;

        FilterColumn.Width = showFilter ? new GridLength(200) : new GridLength(0);
        FilterPane.Visibility = showFilter ? Visibility.Visible : Visibility.Collapsed;
        DetailsColumn.Width = showDetails ? new GridLength(detailsWidth) : new GridLength(0);
        DetailsPane.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyPaneVisibility();

    private void Settings_Changed(object? sender, EventArgs e)
    {
        if (!_initialized) return;
        ApplySettingsToControls();
        ApplyPaneVisibility();
        ApplyFilter();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (Mode == AppsWorkspaceMode.Discover)
        {
            await SearchAsync();
            return;
        }
        await LoadAsync();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_initialized || _suppressUi) return;
        if (AppsSettings.Current.RealTimeSearch && Mode != AppsWorkspaceMode.Discover) ApplyFilter();
    }

    private async void Search_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        if (Mode == AppsWorkspaceMode.Discover) await SearchAsync();
        else ApplyFilter();
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        if (Mode == AppsWorkspaceMode.Discover) await SearchAsync();
        else ApplyFilter();
    }

    private async Task SearchAsync()
    {
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            SetItems(Array.Empty<AppItem>());
            StatusText.Text = Loc.Get("L.Apps.NoResult");
            return;
        }
        if (_busy) return;
        SetBusy(true);
        StatusText.Text = Loc.Get("L.Apps.Searching");
        try
        {
            var items = await AppsEngine.SearchAsync(query);
            SetItems(items);
            StatusText.Text = items.Count == 0 ? Loc.Get("L.Apps.NoResult") : string.Format(Loc.Get("L.Apps.ResultCount"), items.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Source_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressUi) return;
        ApplyFilter();
        await Task.CompletedTask;
    }

    private void SearchOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressUi) return;
        var settings = AppsSettings.Current;
        settings.SearchMode = SearchIdRadio.IsChecked == true ? 1 : SearchBothRadio.IsChecked == true ? 2 : 0;
        settings.ExactMatch = ExactCheck.IsChecked == true;
        settings.IncludeSimilar = SimilarCheck.IsChecked == true;
        settings.RealTimeSearch = RealtimeCheck.IsChecked == true;
        settings.CaseSensitive = CaseCheck.IsChecked == true;
        settings.IgnoreSpecialChars = IgnoreSpecialCheck.IsChecked == true;
        settings.Save();
        ApplyFilter();
    }

    private void PaneToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressUi) return;
        AppsSettings.Current.ShowFilterPane = FilterToggle.IsChecked == true;
        AppsSettings.Current.ShowDetailsPane = DetailsToggle.IsChecked == true;
        AppsSettings.Current.Save();
        ApplyPaneVisibility();
    }

    private void SelectAll_Changed(object sender, RoutedEventArgs e)
    {
        if (_selectAllGuard) return;
        var value = SelectAllCheck.IsChecked == true;
        foreach (var item in _rows) item.IsChecked = value;
        UpdateActions();
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = AppsList.SelectedItem as AppItem;
        ShowDetails(_selected);
        UpdateActions();
    }

    private async void ShowDetails(AppItem? item)
    {
        if (item is null)
        {
            DetailsContent.Visibility = Visibility.Collapsed;
            DetailsEmpty.Visibility = Visibility.Visible;
            _homepage = null;
            HomepageButton.IsEnabled = false;
            return;
        }

        DetailsEmpty.Visibility = Visibility.Collapsed;
        DetailsContent.Visibility = Visibility.Visible;
        DetailName.Text = item.Name;
        DetailId.Text = item.Id;
        DetailVersion.Text = item.VersionText;
        DetailSource.Text = item.Source;
        DetailManager.Text = item.Manager;
        DetailPublisher.Text = "—";
        DetailAuthor.Text = "—";
        DetailLicense.Text = "—";
        DetailDate.Text = "—";
        DetailInstaller.Text = "";
        DetailDescription.Text = Loc.Get("L.Apps.LoadingDetails");
        ScreenshotImage.Visibility = Visibility.Collapsed;
        ScreenshotImage.Source = null;
        _homepage = null;
        HomepageButton.IsEnabled = false;
        PrimaryActionButton.IsEnabled = !_busy;

        try
        {
            var details = item.Package.Details;
            await details.Load();
            if (!ReferenceEquals(_selected, item)) return;
            DetailDescription.Text = string.IsNullOrWhiteSpace(details.Description) ? "—" : details.Description;
            DetailPublisher.Text = string.IsNullOrWhiteSpace(details.Publisher) ? "—" : details.Publisher;
            DetailAuthor.Text = string.IsNullOrWhiteSpace(details.Author) ? "—" : details.Author;
            DetailLicense.Text = string.IsNullOrWhiteSpace(details.License) ? "—" : details.License;
            DetailDate.Text = string.IsNullOrWhiteSpace(details.UpdateDate) ? "—" : details.UpdateDate;
            DetailInstaller.Text = FormatInstaller(details);
            _homepage = details.HomepageUrl;
            HomepageButton.IsEnabled = _homepage is not null;

            var screenshots = item.Package.GetScreenshots();
            if (screenshots.Count > 0)
            {
                ScreenshotImage.Source = new BitmapImage(screenshots[0]);
                ScreenshotImage.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_selected, item)) DetailDescription.Text = ex.Message;
        }
    }

    private static string FormatInstaller(UniGetUI.PackageEngine.Interfaces.IPackageDetails details)
    {
        if (string.IsNullOrWhiteSpace(details.InstallerType) && details.InstallerSize <= 0) return "";
        var size = details.InstallerSize > 0 ? $" · {details.InstallerSize / 1024d / 1024d:0.0} MB" : "";
        return string.Format(Loc.Get("L.Apps.InstallerFormat"), details.InstallerType ?? "—", size);
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        switch (Mode)
        {
            case AppsWorkspaceMode.Updates:
                await RunUpdatesAsync(new[] { _selected });
                break;
            case AppsWorkspaceMode.Discover:
                await RunInstallsAsync(new[] { _selected });
                break;
            default:
                await UninstallAsync(new[] { _selected });
                break;
        }
    }

    private async void Uninstall_Click(SplitButton sender, SplitButtonClickEventArgs args) => await UninstallAsync(CheckedItems());
    private async void Update_Click(object sender, RoutedEventArgs e) => await RunUpdatesAsync(CheckedItems());
    private async void UpdateAll_Click(object sender, RoutedEventArgs e) => await RunUpdatesAsync(_rows.ToList(), bulk: true);
    private async void Install_Click(object sender, RoutedEventArgs e) => await RunInstallsAsync(CheckedItems());

    private List<AppItem> CheckedItems() => _all.Where(item => item.IsChecked).ToList();

    private async Task UninstallAsync(IReadOnlyList<AppItem> items)
    {
        if (_busy || items.Count == 0) return;
        var names = string.Join("\n", items.Select(app => "• " + app.Name));
        if (!await ConfirmAsync(string.Format(Loc.Get("L.Apps.ConfirmUninstall"), items.Count + "\n\n" + names), Loc.Get("L.Apps.Uninstall")))
            return;

        var snapshots = AppsSettings.Current.ScanResidue
            ? items.Select(app => (App: app, Snapshot: ResidualScanner.Capture(app))).ToList()
            : new List<(AppItem App, ResidueSnapshot Snapshot)>();

        SetBusy(true);
        var success = 0;
        var succeeded = new HashSet<AppItem>();
        string? failureStatus = null;
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                StatusText.Text = string.Format(Loc.Get("L.Apps.WorkingApp"), item.Name, index + 1, items.Count);
                var result = await AppsEngine.RunOperationAsync(item.Package, OperationType.Uninstall,
                    AppsSettings.Current.InteractiveInstall, AppsSettings.Current.RemoveDataOnUninstall);
                if (result.Success) { success++; succeeded.Add(item); }
                else
                {
                    failureStatus = string.Format(Loc.Get("L.Apps.OperationFailed"), result.Verdict);
                    StatusText.Text = failureStatus;
                }
            }
            // 卸载失败的应用仍在使用；它的残留快照不能交给清理器，否则“清理残留”会变成破坏性强制卸载。
            await ShowResiduesAsync(snapshots.Where(entry => succeeded.Contains(entry.App)).ToList());
            if (failureStatus is not null) StatusText.Text = failureStatus;
            else StatusText.Text = string.Format(Loc.Get("L.Apps.RemovedCount"), success, items.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
            await LoadAsync();
        }
    }

    private async Task RunUpdatesAsync(IReadOnlyList<AppItem> items, bool bulk = false)
    {
        if (_busy || items.Count == 0) return;
        var heldBackCount = 0;
        if (bulk)
        {
            var heldBack = items.Where(AppsEngine.IsInstalledProgramUnconfirmed).ToList();
            if (heldBack.Count > 0)
            {
                items = items.Where(item => !heldBack.Contains(item)).ToList();
                heldBackCount = heldBack.Count;
                StatusText.Text = string.Format(Loc.Get("L.Apps.UnattendedHeldBack"), heldBackCount);
            }
            if (items.Count == 0) return;
        }
        SetBusy(true);
        var success = 0;
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                StatusText.Text = string.Format(Loc.Get("L.Apps.WorkingApp"), item.Name, index + 1, items.Count);
                var result = await AppsEngine.RunOperationAsync(item.Package, OperationType.Update,
                    AppsSettings.Current.InteractiveInstall, AppsSettings.Current.RemoveDataOnUninstall, PythonRequest(item));
                if (result.Success) success++;
                else StatusText.Text = string.Format(Loc.Get("L.Apps.OperationFailed"), result.Verdict);
            }
            StatusText.Text = string.Format(Loc.Get("L.Apps.UpdatedCount"), success, items.Count);
            if (heldBackCount > 0) StatusText.Text += " " + string.Format(Loc.Get("L.Apps.UnattendedHeldBack"), heldBackCount);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
            await LoadAsync();
        }
    }

    private async Task RunInstallsAsync(IReadOnlyList<AppItem> items)
    {
        if (_busy || items.Count == 0) return;
        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Apps.Title"),
            Content = string.Format(Loc.Get("L.Apps.ConfirmInstall"), items.Count),
            PrimaryButtonText = Loc.Get("L.Apps.Install"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        var success = 0;
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                StatusText.Text = string.Format(Loc.Get("L.Apps.WorkingApp"), item.Name, index + 1, items.Count);
                var result = await AppsEngine.RunOperationAsync(item.Package, OperationType.Install,
                    AppsSettings.Current.InteractiveInstall, AppsSettings.Current.RemoveDataOnUninstall, PythonRequest(item));
                if (result.Success) success++;
                else StatusText.Text = string.Format(Loc.Get("L.Apps.OperationFailed"), result.Verdict);
            }
            StatusText.Text = string.Format(Loc.Get("L.Apps.InstalledCount"), success, items.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ShowResiduesAsync(List<(AppItem App, ResidueSnapshot Snapshot)> snapshots)
    {
        if (snapshots.Count == 0) return;
        var active = snapshots;
        var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var round = 0; round < 5; round++)
        {
            var residue = new List<ResidueItem>();
            foreach (var (_, snapshot) in active) residue.AddRange(ResidualScanner.ScanAfterUninstall(snapshot));
            residue = residue.Where(item => !deferred.Contains(CleanupTarget(item))).ToList();
            if (residue.Count == 0)
            {
                if (round == 0) StatusText.Text = Loc.Get("L.Apps.NoResidue");
                return;
            }
            foreach (var item in residue)
            {
                // 文件夹与快捷方式算“文件类”残留，注册表键/值与卸载后仍保留的应用包注册算“注册项类”。
                var isFile = item.Kind == ResidueKind.Folder || item.Kind == ResidueKind.File;
                item.IsSelected = isFile
                    ? AppsSettings.Current.SelectFileResidue
                    : AppsSettings.Current.SelectRegistryResidue;
            }

            var dialog = new ResidueDialog(string.Join("、", snapshots.Select(entry => entry.App.Name)), residue)
            {
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            // 只有真实删除、原本不存在、登记重启、失败、安全拒绝分别计数，不把“尝试过”当作已清理。
            var selected = dialog.Selected.ToList();
            if (selected.Count == 0) return;
            var removal = await ResidueRemovalEngine.RemoveAsync(selected, CancellationToken.None);
            StatusText.Text = removal.Summary;
            foreach (var attempt in removal.Attempts.Where(a => a.Outcome == RemovalOutcome.NeedsReboot))
                deferred.Add(attempt.Target);

            // 卸载器退出、文件解锁或首轮删除后会出现新痕迹：例如卸载后才写入的 Compatibility Assistant、
            // 变空的快捷方式父目录、内容目录已删但注册仍在的 AppX。重新 Capture 同一应用再复检，
            // 已登记待重启的对象不重复提交，避免不断产生重复的 MoveFileEx 记录。
            active = active.Select(entry => (entry.App, ResidualScanner.Capture(entry.App))).ToList();
        }
    }

    private static string CleanupTarget(ResidueItem item) => item.Kind switch
    {
        ResidueKind.Folder => item.FolderPath,
        ResidueKind.File => item.FilePath,
        ResidueKind.AppxPackage => item.PackageFullName,
        _ => item.SubKey,
    };

    private async void ForceDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = CheckedItems();
        if (_busy || items.Count == 0) return;
        if (!await ConfirmAsync(string.Format(Loc.Get("L.Apps.ConfirmForceDelete"), items.Count), Loc.Get("L.Apps.ForceDelete")))
            return;
        // 强制删除：先把与程序关联的文件/注册表项全部扫出来，列在一个对话框里确认，再一次删干净。
        var plans = items.Select(app => (App: app, Snapshot: ResidualScanner.Capture(app))).ToList();
        var scanned = plans.Select(entry => (entry.App, Residue: ResidualScanner.Scan(entry.Snapshot).ToList())).ToList();
        var residue = scanned.SelectMany(entry => entry.Residue).ToList();
        foreach (var item in residue) item.IsSelected = true;

        var selected = new List<ResidueItem>();
        if (residue.Count > 0)
        {
            var dialog = new ResidueDialog(string.Join("、", items.Select(entry => entry.Name)), residue)
            {
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            selected = dialog.Selected.ToList();
        }

        SetBusy(true);
        var success = 0;
        try
        {
            // 所选残留只在这里交给统一执行器一次；随后每个应用仍由 ForceDelete 保证安装目录与 ARP 必需项进入计划。
            var total = new ResidueRemovalResult();
            foreach (var (app, scannedResidue) in scanned)
            {
                var report = await AppsEngine.ForceDeleteWithReportAsync(app, scannedResidue, CancellationToken.None);
                if (report.Result.Success) success++;
                if (report.Removal != null)
                {
                    total.Attempts.AddRange(report.Removal.Attempts);
                    total.Cancelled |= report.Removal.Cancelled;
                }
            }
            StatusText.Text = $"强制卸载：{success}/{items.Count} 个应用完成。{total.Summary}";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
            await LoadAsync();
        }
    }

    private async void DeleteEntry_Click(object sender, RoutedEventArgs e)
    {
        var items = CheckedItems().Where(item => item.Arp is not null).ToList();
        if (items.Count == 0)
        {
            StatusText.Text = Loc.Get("L.Apps.NoArpEntry");
            return;
        }
        if (!await ConfirmAsync(string.Format(Loc.Get("L.Apps.ConfirmDeleteEntry"), items.Count), Loc.Get("L.Apps.DeleteEntry")))
            return;
        var deleted = 0;
        foreach (var item in items)
        {
            try
            {
                AppsEngine.DeleteArpEntry(item.Arp!);
                deleted++;
            }
            catch (Exception ex) { StatusText.Text = ex.Message; }
        }
        StatusText.Text = string.Format(Loc.Get("L.Apps.EntryDeleted"), deleted, items.Count);
        await LoadAsync();
    }

    private void OpenRegistry_Click(object sender, RoutedEventArgs e)
    {
        var item = CheckedItems().FirstOrDefault(entry => entry.Arp is not null) ?? _selected;
        if (item?.Arp is null)
        {
            StatusText.Text = Loc.Get("L.Apps.NoArpEntry");
            return;
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit");
            key?.SetValue("LastKey", item.Arp.RegistryPath, RegistryValueKind.String);
            Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = CheckedItems().FirstOrDefault() ?? _selected;
        var folder = item?.InstallLocation;
        if (string.IsNullOrWhiteSpace(folder) && item?.Arp?.DisplayIcon is { Length: > 0 } icon)
        {
            try { folder = Path.GetDirectoryName(icon.Trim('"', ' ')); } catch { }
        }
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            StatusText.Text = Loc.Get("L.Apps.NoInstallFolder");
            return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private static string PythonKey(AppItem item) => (item.Manager ?? "") + "|" + (item.Id ?? "");

    private static string? PythonRequest(AppItem item)
    {
        if (!string.Equals(item.Package.Manager?.Id, "uv", StringComparison.OrdinalIgnoreCase)) return null;
        return AppsSettings.Current.PythonRequests.TryGetValue(PythonKey(item), out var request) ? request : null;
    }

    private async void Options_Click(object sender, RoutedEventArgs e)
    {
        var interactive = new CheckBox { Content = Loc.Get("L.Apps.InteractiveInstall"), IsChecked = AppsSettings.Current.InteractiveInstall };
        var removeData = new CheckBox { Content = Loc.Get("L.Apps.RemoveData"), IsChecked = AppsSettings.Current.RemoveDataOnUninstall };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(interactive);
        panel.Children.Add(removeData);
        ComboBox? pythonBox = null;
        if (_selected is not null && string.Equals(_selected.Package.Manager?.Id, "uv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var choices = _selected.Package.Manager.OperationHelper.ListPythonInterpreters();
                if (choices.Count > 0)
                {
                    pythonBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Header = Loc.Get("L.Apps.PythonVersion") };
                    pythonBox.Items.Add(new ComboBoxItem { Content = Loc.Get("L.Apps.PythonDefault"), Tag = "" });
                    foreach (var choice in choices)
                    {
                        var suffix = choice.Installed ? "" : choice.Downloadable ? " ↓" : " ✕";
                        pythonBox.Items.Add(new ComboBoxItem { Content = choice.DisplayName + suffix, Tag = choice.Request });
                    }
                    var stored = AppsSettings.Current.PythonRequests.TryGetValue(PythonKey(_selected), out var request) ? request : "";
                    for (var i = 0; i < pythonBox.Items.Count; i++)
                    {
                        if (pythonBox.Items[i] is ComboBoxItem { Tag: string tag } && string.Equals(tag, stored, StringComparison.Ordinal))
                        { pythonBox.SelectedIndex = i; break; }
                    }
                    if (pythonBox.SelectedIndex < 0) pythonBox.SelectedIndex = 0;
                    panel.Children.Add(new TextBlock { Text = Loc.Get("L.Apps.PythonHint"), Style = (Style)Application.Current.Resources["QuietText"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
                    panel.Children.Add(pythonBox);
                }
            }
            catch (Exception ex)
            {
                panel.Children.Add(new TextBlock { Text = ex.Message, Style = (Style)Application.Current.Resources["QuietText"], TextWrapping = TextWrapping.Wrap });
            }
        }
        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Apps.InstallOptions"),
            Content = panel,
            PrimaryButtonText = Loc.Get("L.Common.Save"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        AppsSettings.Current.InteractiveInstall = interactive.IsChecked == true;
        AppsSettings.Current.RemoveDataOnUninstall = removeData.IsChecked == true;
        if (pythonBox is not null && _selected is not null && pythonBox.SelectedItem is ComboBoxItem { Tag: string pythonTag })
            AppsSettings.Current.PythonRequests[PythonKey(_selected)] = pythonTag;
        AppsSettings.Current.Save();
        StatusText.Text = Loc.Get("L.Apps.OptionsSaved");
    }

    private async void Homepage_Click(object sender, RoutedEventArgs e)
    {
        if (_homepage is null) return;
        try { await Windows.System.Launcher.LaunchUriAsync(_homepage); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private async Task<bool> ConfirmAsync(string message, string primaryText)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Apps.Title"),
            Content = message,
            PrimaryButtonText = primaryText,
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
