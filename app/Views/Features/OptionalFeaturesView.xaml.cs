using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Features;

public sealed record CapabilityRow(string Name, string Title, string TechnicalName, string Description, bool Installed, string StateText, string SizeText, string ToolTip);

public sealed partial class OptionalFeaturesView : UserControl
{
    private readonly ObservableCollection<CapabilityRow> _rows = new();
    private readonly List<CapabilityRow> _all = new();
    private bool _loaded;
    private bool _busy;

    public OptionalFeaturesView()
    {
        InitializeComponent();
        CapabilityList.ItemsSource = _rows;
        CapabilityList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _ = LoadAsync();
        };
    }

    private void UpdateButtons()
    {
        var row = CapabilityList.SelectedItem as CapabilityRow;
        InstallButton.IsEnabled = !_busy && row is { Installed: false };
        RemoveButton.IsEnabled = !_busy && row is { Installed: true };
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = Loc.Get("L.Common.Loading");
        UpdateButtons();
        try
        {
            var capabilities = await DismCapabilityService.EnumerateAsync();
            _all.Clear();
            foreach (var capability in capabilities)
            {
                _all.Add(new CapabilityRow(
                    capability.Name,
                    string.IsNullOrWhiteSpace(capability.DisplayName) ? capability.Name : capability.DisplayName,
                    capability.Name,
                    capability.Description,
                    capability.IsInstalled,
                    capability.IsInstalled
                        ? Loc.Get("L.Features.Installed")
                        : string.Equals(capability.State, "NotPresent", StringComparison.OrdinalIgnoreCase)
                            ? Loc.Get("L.Features.NotInstalled")
                            : capability.State,
                    FormatSize(capability.InstallSize > 0 ? capability.InstallSize : capability.DownloadSize),
                    string.IsNullOrWhiteSpace(capability.Description) ? capability.Name : capability.Description + "\n" + capability.Name));
            }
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

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "-";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit <= 1 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    private void ApplyFilter()
    {
        var query = FilterBox.Text.Trim();
        _rows.Clear();
        var showAll = ShowAllCheck.IsChecked == true;
        foreach (var row in _all.Where(r => showAll || r.Installed)
            .Where(r => string.IsNullOrEmpty(query)
                || r.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.TechnicalName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Description.Contains(query, StringComparison.OrdinalIgnoreCase)))
            _rows.Add(row);
        CountText.Text = string.Format(Loc.Get("L.Features.CountOptional"), _rows.Count);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void Filter_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ShowAll_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private async void Install_Click(object sender, RoutedEventArgs e) => await SetAsync(true);

    private async void Remove_Click(object sender, RoutedEventArgs e) => await SetAsync(false);

    private async Task SetAsync(bool install)
    {
        if (_busy || CapabilityList.SelectedItem is not CapabilityRow row) return;
        var confirm = new ContentDialog
        {
            Title = Loc.Get("L.Features.Title"),
            Content = string.Format(Loc.Get(install ? "L.Features.ConfirmInstall" : "L.Features.ConfirmRemove"), row.Title),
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
            var result = install
                ? await DismCapabilityService.InstallAsync(row.Name)
                : await DismCapabilityService.RemoveAsync(row.Name);
            StatusText.Text = result.ExitCode == 0
                ? Loc.Get(install ? "L.Features.InstallDone" : "L.Features.RemoveDone")
                : result.Error.Trim();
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