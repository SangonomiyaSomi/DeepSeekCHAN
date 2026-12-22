using System.Collections.ObjectModel;
using DeepSeekCHAN.Rules;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class CleanupPage : Page
{
    private readonly ObservableCollection<CleanupRow> _rows = new();
    private List<CleanupItem> _allItems = new();
    private ScanEngine? _engine;
    private CancellationTokenSource? _cts;
    private bool _initializingOptions;

    public CleanupPage()
    {
        InitializeComponent();
        ItemsList.ItemsSource = _rows;
        _initializingOptions = true;
        ExpertSwitch.IsOn = App.Settings.ExpertMode;
        DifferModeBox.SelectedIndex = Math.Clamp(App.Settings.CleanupDifferMode, 0, 2);
        CompactOsBox.SelectedIndex = CompactOsIndex(App.Settings.CompactOsCompression);
        _initializingOptions = false;
        LoadRules();
        BuildRows();

        if (!AdminHelper.IsAdministrator)
        {
            AdminBar.Message = Loc.Get("L.Common.NotAdmin");
            ElevateButton.Content = Loc.Get("L.Common.RestartAdmin");
            AdminBar.IsOpen = true;
        }
    }

    private void LoadRules()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Data.xml");
            _allItems = DataRuleParser.Parse(path);
            CleanupLocalizer.Apply(_allItems);
            _engine = new ScanEngine(new ScanContext { IsElevated = AdminHelper.IsAdministrator });
            StatusText.Text = string.Format(Loc.Get("L.Cleanup.RulesCount"), _allItems.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Get("L.Cleanup.NoRules") + ": " + ex.Message;
            ScanButton.IsEnabled = false;
            CleanButton.IsEnabled = false;
        }
    }

    private void BuildRows()
    {
        _rows.Clear();
        var items = _allItems
            .Where(i => App.Settings.ExpertMode || !i.IsExpertOnly)
            .GroupBy(i => i.Group);

        foreach (var group in items)
        {
            var groupItems = group.ToList();
            _rows.Add(new CleanupRow
            {
                IsHeader = true,
                Title = group.Key,
                Caption = string.Format(Loc.Get("L.Cleanup.GroupSummary"), groupItems.Count, groupItems.Count(i => i.IsExpertOnly)),
            });
            foreach (var item in group)
            {
                var subtitle = item.Description;
                if (!string.IsNullOrWhiteSpace(item.Warning)) subtitle += "  ⚠ " + item.Warning;
                _rows.Add(new CleanupRow
                {
                    Title = item.Name,
                    Subtitle = subtitle,
                    Item = item,
                    IsSelected = item.DefaultChecked && !item.Disabled,
                    CanSelect = !item.Disabled,
                    RowOpacity = item.Disabled ? 0.45 : 1,
                    DisabledText = item.Disabled ? Loc.Get("L.Cleanup.Disabled") : "",
                    StatusText = item.Disabled ? Loc.Get("L.Cleanup.Disabled") : "",
                    BadgeText = item.IsExpertOnly ? Loc.Get("L.Cleanup.ExpertBadge") : "",
                    BadgeVisibility = item.IsExpertOnly ? Visibility.Visible : Visibility.Collapsed,
                });
            }
        }

        UpdateSelectedStatus();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        ScanButton.IsEnabled = false;
        CleanButton.IsEnabled = false;
        Progress.IsIndeterminate = true;

        var targets = _rows.Where(r => !r.IsHeader && r.Item is not null && r.CanSelect).ToList();
        var done = 0;
        try
        {
            foreach (var row in targets)
            {
                token.ThrowIfCancellationRequested();
                StatusText.Text = $"{Loc.Get("L.Cleanup.Scanning")} {done}/{targets.Count}";
                var item = row.Item!;
                var result = await Task.Run(() => _engine.Scan(item, token), token);
                row.Result = result;
                row.SizeText = result.CanExecute ? Format.Size(result.TotalBytes) : "—";
                row.StatusText = result.Status switch
                {
                    ScanStatus.Ready => "",
                    ScanStatus.Empty => Loc.Get("L.Common.Empty"),
                    ScanStatus.NotApplicable => Loc.Get("L.Common.NotApplicable"),
                    ScanStatus.Unsupported => Loc.Get("L.Common.Unsupported") + ": " + string.Join(", ", result.Unsupported),
                    ScanStatus.RequiresAdmin => Loc.Get("L.Cleanup.RequiresAdmin"),
                    _ => "",
                };
                if (result.Status is ScanStatus.Empty or ScanStatus.Unsupported or ScanStatus.NotApplicable or ScanStatus.RequiresAdmin)
                {
                    row.IsSelected = false;
                }
                done++;
            }
            StatusText.Text = string.Format(Loc.Get("L.Cleanup.ScannedCount"), done);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.Get("L.Cleanup.Cancelled");
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            Progress.IsIndeterminate = false;
            ScanButton.IsEnabled = true;
            CleanButton.IsEnabled = true;
            UpdateSelectedStatus();
        }
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var selected = _rows
            .Where(r => !r.IsHeader && r.IsSelected && r.Result is { CanExecute: true })
            .Select(r => r.Result!)
            .ToList();

        if (selected.Count == 0)
        {
            await ShowDialog(Loc.Get("L.Common.Warning"), Loc.Get("L.Cleanup.PickFirst"));
            return;
        }

        var total = selected.Sum(r => r.TotalBytes);
        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Cleanup.ConfirmTitle"),
            Content = new TextBlock
            {
                Text = string.Format(Loc.Get("L.Cleanup.ConfirmBody"), selected.Count, Format.Size(total)),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = Loc.Get("L.Common.Clean"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        CleanButton.IsEnabled = false;
        ScanButton.IsEnabled = false;
        Progress.IsIndeterminate = true;
        StatusText.Text = Loc.Get("L.Cleanup.Cleaning");
        string? finalStatus = null;

        try
        {
            var report = await Task.Run(() => CleanExecutor.ExecuteAsync(selected, null, CancellationToken.None));
            var body = string.Format(Loc.Get("L.Cleanup.DoneBody"), report.DeletedFiles, Format.Size(report.FreedBytes));
            if (report.Errors.Count > 0)
            {
                body += "\n\n" + Loc.Get("L.Cleanup.Errors") + "\n" + string.Join("\n", report.Errors.Take(6));
            }
            finalStatus = string.Format(Loc.Get("L.Cleanup.CleanCompleted"), report.DeletedFiles, Format.Size(report.FreedBytes));
            StatusText.Text = finalStatus;
            await ShowDialog(Loc.Get("L.Cleanup.DoneTitle"), body);
            foreach (var row in _rows.Where(r => !r.IsHeader && r.Result is { CanExecute: true }))
            {
                row.Result = null;
                row.SizeText = "";
                row.StatusText = "";
                row.IsSelected = false;
            }
        }
        catch (Exception ex)
        {
            finalStatus = string.Format(Loc.Get("L.Cleanup.CleanFailed"), ex.Message);
            StatusText.Text = finalStatus;
            await ShowDialog(Loc.Get("L.Common.Error"), ex.Message);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            CleanButton.IsEnabled = true;
            ScanButton.IsEnabled = true;
            if (finalStatus is null) UpdateSelectedStatus();
            else
            {
                StatusText.Text = finalStatus;
                UpdateSelectedStatus(updateStatus: false);
            }
        }
    }

    private void ItemCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox box && box.DataContext is CleanupRow row)
        {
            row.IsSelected = box.IsChecked == true;
            UpdateSelectedStatus();
        }
    }

    private static int CompactOsIndex(string? name) => name switch
    {
        "Xpress8k" => 1,
        "Xpress16k" => 2,
        "LZX" => 3,
        _ => 0,
    };

    private void CleanupOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingOptions) return;
        App.Settings.CleanupDifferMode = Math.Clamp(DifferModeBox.SelectedIndex, 0, 2);
        App.Settings.CompactOsCompression =
            (CompactOsBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Xpress4k";
        App.Settings.Save();
    }

    private void Expert_Toggled(object sender, RoutedEventArgs e)
    {
        App.Settings.ExpertMode = ExpertSwitch.IsOn;
        App.Settings.Save();
        BuildRows();
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        try { AdminHelper.RestartElevated(); Application.Current.Exit(); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void UpdateSelectedStatus(bool updateStatus = true)
    {
        var cleanable = _rows.Where(r => !r.IsHeader).ToList();
        var selected = cleanable.Where(r => r.IsSelected).ToList();
        var bytes = selected.Sum(r => r.Result?.TotalBytes ?? 0);
        if (updateStatus)
            StatusText.Text = string.Format("{0}: {1} ({2})", Loc.Get("L.Common.Total"), Format.Size(bytes), selected.Count);
        SelectionText.Text = string.Format(Loc.Get("L.Common.SelectedCount"), selected.Count, cleanable.Count);
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows.Where(r => !r.IsHeader && r.CanSelect)) row.IsSelected = true;
        UpdateSelectedStatus();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows.Where(r => !r.IsHeader)) row.IsSelected = false;
        UpdateSelectedStatus();
    }

    private async Task ShowDialog(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Loc.Get("L.Common.Confirm"),
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }
}
