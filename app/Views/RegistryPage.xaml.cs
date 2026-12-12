using System.Collections.ObjectModel;
using System.Diagnostics;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Views.RegistryTools;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class RegistryPage : Page
{
    private RegistrySettings _settings = RegistrySettings.Load();
    private readonly ObservableCollection<RegistryCategoryRow> _categories = new();
    private readonly ObservableCollection<RegistryIssueRow> _issues = new();
    private readonly ObservableCollection<RegistryHiveRow> _hives = new();
    private readonly Dictionary<string, RegistryCategoryInfo> _categoryInfo = RegistryScanner.Categories.ToDictionary(c => c.Key);
    private CancellationTokenSource? _cts;
    private bool _busy;

    public RegistryPage()
    {
        InitializeComponent();
        CategoryList.ItemsSource = _categories;
        IssueList.ItemsSource = _issues;
        HiveList.ItemsSource = _hives;
        foreach (var category in RegistryScanner.Categories)
        {
            _categories.Add(new RegistryCategoryRow
            {
                Key = category.Key,
                Label = Loc.Get(category.LabelKey),
                Description = Loc.Get(category.DescriptionKey),
                RecommendedOnly = category.RecommendedOnlyDefault,
                IsChecked = _settings.ScanCategories.Count == 0 || _settings.ScanCategories.Contains(category.Key, StringComparer.OrdinalIgnoreCase),
            });
        }
        StatusText.Text = Loc.Get("L.Registry.Ready");
        OptimizeStatusText.Text = Loc.Get("L.Registry.Ready");
        UpdateCleanActions();
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => _ = ScanAsync();

    private async Task ScanAsync()
    {
        if (_busy) return;
        var selected = _categories.Where(c => c.IsChecked).Select(c => c.Key).ToList();
        if (selected.Count == 0) { StatusText.Text = Loc.Get("L.Registry.SelectCategory"); return; }
        _busy = true;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        _issues.Clear();
        IssueEmpty.Visibility = Visibility.Collapsed;
        CountText.Text = "";
        StatusText.Text = Loc.Get("L.Registry.Scanning");
        try
        {
            var progress = new Progress<RegistryScanProgress>(p =>
            {
                StatusText.Text = string.Format(Loc.Get("L.Registry.ScanningProgress"), p.CategoryIndex, p.CategoryCount, p.Found);
            });
            var issues = await RegistryCleanerService.ScanAsync(selected, _settings, progress, _cts.Token);
            foreach (var issue in issues)
            {
                var info = _categoryInfo.GetValueOrDefault(issue.CategoryKey);
                var row = new RegistryIssueRow
                {
                    Issue = issue,
                    CategoryLabel = info is null ? issue.CategoryKey : Loc.Get(info.LabelKey),
                    RecommendationText = issue.Recommended ? Loc.Get("L.Registry.Recommended") : Loc.Get("L.Registry.Caution"),
                    IsChecked = info is null || !info.RecommendedOnlyDefault || issue.Recommended,
                };
                row.PropertyChanged += (_, _) => UpdateCleanActions();
                _issues.Add(row);
            }
            IssueEmpty.Visibility = _issues.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CountText.Text = string.Format(Loc.Get("L.Registry.Count"), _issues.Count);
            StatusText.Text = _issues.Count == 0 ? Loc.Get("L.Registry.CleanNone") : Loc.Get("L.Registry.ScanDone");
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.Get("L.Registry.Cancelled"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            _busy = false;
            SetBusy(false);
            UpdateCleanActions();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ScanButton.IsEnabled = !busy;
        AnalyzeButton.IsEnabled = !busy;
        OptimizeButton.IsEnabled = !busy && _hives.Any(h => h.CanOptimize && h.IsChecked);
        CleanProgress.IsActive = busy;
        OptimizeProgress.IsActive = busy;
        ScanButton.IsEnabled = !busy;
        UpdateCleanActions();
    }

    private void UpdateCleanActions()
    {
        var checkedCount = _issues.Count(i => i.IsChecked);
        CleanButton.IsEnabled = !_busy && checkedCount > 0;
        CountText.Text = string.Format(Loc.Get("L.Registry.Count"), _issues.Count) +
                         (checkedCount > 0 ? " · " + string.Format(Loc.Get("L.Registry.CheckedCount"), checkedCount) : "");
    }

    /// <summary>全选：扫描类别与扫描结果一起勾上，避免「只勾了半边」的错觉。</summary>
    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var category in _categories) category.IsChecked = true;
        foreach (var row in _issues) row.IsChecked = true;
        UpdateCleanActions();
    }

    /// <summary>全不选：扫描类别与扫描结果一起取消。</summary>
    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var category in _categories) category.IsChecked = false;
        foreach (var row in _issues) row.IsChecked = false;
        UpdateCleanActions();
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RegistrySettingsDialog(_settings, _categories) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _settings = dialog.Result;
        foreach (var category in _categories)
            category.IsChecked = dialog.Result.ScanCategories.Count == 0 ||
                                 dialog.Result.ScanCategories.Contains(category.Key, StringComparer.OrdinalIgnoreCase);
        StatusText.Text = Loc.Get("L.Registry.SettingsSaved");
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var selected = _issues.Where(i => i.IsChecked).Select(i => i.Problem()).ToList();
        if (selected.Count == 0) { StatusText.Text = Loc.Get("L.Registry.NothingSelected"); return; }
        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Registry.Clean"),
            Content = string.Format(Loc.Get("L.Registry.CleanConfirm"), selected.Count) + "\n\n" +
                      (_settings.BackupBeforeClean ? Loc.Get("L.Registry.BackupOn") : Loc.Get("L.Registry.BackupOff")) + "\n" +
                      (_settings.CreateRestorePoint ? Loc.Get("L.Registry.RestorePointOn") : Loc.Get("L.Registry.RestorePointOff")),
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        _busy = true;
        SetBusy(true);
        StatusText.Text = Loc.Get("L.Registry.Cleaning");
        try
        {
            var result = await RegistryCleanerService.CleanAsync(selected, _settings,
                new Progress<string>(text => StatusText.Text = text));
            StatusText.Text = string.Format(Loc.Get("L.Registry.CleanDone"), result.Deleted, result.Failed) +
                              (result.BackupPath is null ? "" : " " + Loc.Get("L.Registry.BackupAt") + result.BackupPath);
            foreach (var row in _issues.Where(i => i.IsChecked).ToList()) _issues.Remove(row);
            IssueEmpty.Visibility = _issues.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CountText.Text = string.Format(Loc.Get("L.Registry.Count"), _issues.Count);
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.Get("L.Registry.Cancelled"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; SetBusy(false); UpdateCleanActions(); }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        var shell = App.Shell;
        if (shell is null) return;
        var file = await PickerHelper.PickFileAsync(shell, ".reg");
        if (string.IsNullOrEmpty(file)) return;
        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Registry.Restore"),
            Content = Loc.Get("L.Registry.RestoreConfirm") + "\n\n" + file,
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        StatusText.Text = Loc.Get("L.Registry.Restoring");
        try
        {
            var result = await RegistryCleanerService.RestoreAsync(file);
            StatusText.Text = result.ExitCode == 0 ? Loc.Get("L.Registry.RestoreDone") : result.Error.Trim();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.BackupFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _settings.BackupFolder + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void Analyze_Click(object sender, RoutedEventArgs e) => _ = AnalyzeAsync();

    private async Task AnalyzeAsync()
    {
        if (_busy) return;
        _busy = true;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        _hives.Clear();
        OptimizeStatusText.Text = Loc.Get("L.Registry.Optimize.Analyzing");
        try
        {
            var analyses = await RegistryOptimizerService.AnalyzeAsync(
                new Progress<string>(name => OptimizeStatusText.Text = name), _cts.Token);
            foreach (var analysis in analyses)
            {
                var row = new RegistryHiveRow { Analysis = analysis };
                row.PropertyChanged += (_, _) => UpdateOptimizeActions();
                _hives.Add(row);
            }
            OptimizeStatusText.Text = string.Format(Loc.Get("L.Registry.Optimize.Analyzed"), _hives.Count);
        }
        catch (OperationCanceledException) { OptimizeStatusText.Text = Loc.Get("L.Registry.Cancelled"); }
        catch (Exception ex) { OptimizeStatusText.Text = ex.Message; }
        finally { _busy = false; SetBusy(false); }
    }

    private void UpdateOptimizeActions()
        => OptimizeButton.IsEnabled = !_busy && _hives.Any(h => h.CanOptimize && h.IsChecked);

    private async void Optimize_Click(object sender, RoutedEventArgs e)
    {
        var selected = _hives.Where(h => h.CanOptimize && h.IsChecked).Select(h => h.Analysis).ToList();
        if (selected.Count == 0) { OptimizeStatusText.Text = Loc.Get("L.Registry.Optimize.Nothing"); return; }
        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Registry.Optimize.Compact"),
            Content = string.Format(Loc.Get("L.Registry.Optimize.Confirm"), selected.Count),
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        _busy = true;
        SetBusy(true);
        OptimizeStatusText.Text = Loc.Get("L.Registry.Optimize.Working");
        try
        {
            var result = await RegistryOptimizerService.OptimizeAsync(selected,
                new Progress<string>(name => OptimizeStatusText.Text = name));
            OptimizeStatusText.Text = string.Format(Loc.Get("L.Registry.Optimize.Done"), result.Completed, result.Failed,
                RegistryHiveRow.Format(result.SavedBytes)) +
                (result.NeedsReboot ? " " + Loc.Get("L.Registry.Optimize.Reboot") : "") +
                (string.IsNullOrWhiteSpace(result.Detail) ? "" : " " + result.Detail);
            if (result.NeedsReboot)
            {
                // 不自动重启：由用户保存工作后自行重启。
            }
        }
        catch (Exception ex) { OptimizeStatusText.Text = ex.Message; }
        finally { _busy = false; SetBusy(false); UpdateOptimizeActions(); }
    }
}

internal static class RegistryIssueRowExtensions
{
    public static RegistryIssue Problem(this RegistryIssueRow row) => row.Issue;
}