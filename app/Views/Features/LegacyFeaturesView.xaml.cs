using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Features;

public sealed class FeatureRow
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public required string TechnicalName { get; init; }
    public required string Description { get; init; }
    public required bool Enabled { get; init; }
    public required string StateText { get; init; }
    public List<FeatureRow> Children { get; } = new();
    public bool IsExpanded { get; set; } = true;
    public Thickness Indent { get; set; }
    public bool HasChildren => Children.Count > 0;
    public Visibility ChevronVisibility => HasChildren ? Visibility.Visible : Visibility.Collapsed;
    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";
    public string ToolTip => string.IsNullOrWhiteSpace(Description) ? TechnicalName : Description + "\n" + TechnicalName;
}

public sealed partial class LegacyFeaturesView : UserControl
{
    private readonly ObservableCollection<FeatureRow> _rows = new();
    private readonly List<FeatureRow> _roots = new();
    private bool _loaded;
    private bool _busy;

    public LegacyFeaturesView()
    {
        InitializeComponent();
        FeatureList.ItemsSource = _rows;
        FeatureList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _ = LoadAsync();
        };
    }

    private void UpdateButtons()
    {
        var row = FeatureList.SelectedItem as FeatureRow;
        EnableButton.IsEnabled = !_busy && row is { Enabled: false };
        DisableButton.IsEnabled = !_busy && row is { Enabled: true };
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = Loc.Get("L.Common.Loading");
        UpdateButtons();
        try
        {
            var features = await DismFeatureService.EnumerateAsync();
            BuildTree(features);
            ApplyFilter();
            StatusText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void BuildTree(List<WindowsFeature> features)
    {
        _roots.Clear();
        var map = new Dictionary<string, FeatureRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var feature in features)
        {
            map[feature.Name] = new FeatureRow
            {
                Name = feature.Name,
                Title = feature.DisplayName,
                TechnicalName = feature.Name,
                Description = feature.Description,
                Enabled = feature.IsEnabled,
                StateText = feature.IsEnabled
                    ? Loc.Get("L.Features.Enabled")
                    : feature.IsPending
                        ? Loc.Get("L.Features.Pending")
                        : Loc.Get("L.Features.Disabled"),
            };
        }

        var attached = new HashSet<FeatureRow>();
        foreach (var feature in features)
        {
            var row = map[feature.Name];
            var parentName = feature.Parents.FirstOrDefault(parent => !string.Equals(parent, feature.Name, StringComparison.OrdinalIgnoreCase) && map.ContainsKey(parent));
            if (parentName is null)
            {
                _roots.Add(row);
            }
            else
            {
                map[parentName].Children.Add(row);
                attached.Add(row);
            }
        }

        // Keep any orphaned nodes visible even if DISM reports a parent outside the feature set.
        foreach (var row in map.Values)
        {
            if (!_roots.Contains(row) && !attached.Contains(row))
                _roots.Add(row);
        }

        SortRecursive(_roots);
    }

    private static void SortRecursive(List<FeatureRow> rows)
    {
        rows.Sort((left, right) => string.Compare(left.Title, right.Title, StringComparison.CurrentCultureIgnoreCase));
        foreach (var row in rows) SortRecursive(row.Children);
    }

    private void ApplyFilter()
    {
        var query = FilterBox.Text.Trim();
        _rows.Clear();
        if (query.Length == 0)
        {
            foreach (var root in _roots) AddVisible(root, 0);
        }
        else
        {
            foreach (var root in _roots)
            {
                if (Include(root, query)) AddFiltered(root, 0, query);
            }
        }

        CountText.Text = string.Format(Loc.Get("L.Features.Count"), _rows.Count);
    }

    private void AddVisible(FeatureRow row, int depth)
    {
        row.Indent = new Thickness(depth * 20, 0, 0, 0);
        _rows.Add(row);
        if (!row.IsExpanded) return;
        foreach (var child in row.Children) AddVisible(child, depth + 1);
    }

    private void AddFiltered(FeatureRow row, int depth, string query)
    {
        row.Indent = new Thickness(depth * 20, 0, 0, 0);
        row.IsExpanded = true;
        _rows.Add(row);
        foreach (var child in row.Children)
        {
            if (Include(child, query)) AddFiltered(child, depth + 1, query);
        }
    }

    private static bool Include(FeatureRow row, string query)
    {
        if (row.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.TechnicalName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            return true;
        return row.Children.Any(child => Include(child, query));
    }

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not FeatureRow row) return;
        row.IsExpanded = !row.IsExpanded;
        ApplyFilter();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void Filter_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void Enable_Click(object sender, RoutedEventArgs e) => await SetAsync(true);

    private async void Disable_Click(object sender, RoutedEventArgs e) => await SetAsync(false);

    private async Task SetAsync(bool enabled)
    {
        if (_busy || FeatureList.SelectedItem is not FeatureRow row) return;
        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Features.Title"),
            Content = string.Format(Loc.Get(enabled ? "L.Features.ConfirmEnable" : "L.Features.ConfirmDisable"), row.Title),
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true;
        UpdateButtons();
        StatusText.Text = Loc.Get("L.Common.Working");
        try
        {
            var result = await DismFeatureService.SetEnabledAsync(row.Name, enabled);
            StatusText.Text = result.ExitCode == 0 ? Loc.Get("L.Features.RestartNeeded") : result.Error.Trim();
            _busy = false;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }
}
