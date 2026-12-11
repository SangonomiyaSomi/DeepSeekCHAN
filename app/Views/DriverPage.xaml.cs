using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Drivers;
using DeepSeekCHAN.Views.Drivers;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Rapr.Utils;
using Windows.ApplicationModel.DataTransfer;

namespace DeepSeekCHAN.Views;

public sealed partial class DriverPage : Page
{
    private readonly ObservableCollection<object> visibleItems = new();
    private readonly List<DriverRow> allRows = new();
    private readonly DriverStoreService service = new();
    private readonly DriverColumnLayout columnLayout = new();

    public DriverColumnLayout ColumnLayout => this.columnLayout;
    private readonly Dictionary<string, HashSet<string>> columnFilters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Inf"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["OemInf"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["DriverClass"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["ExtensionId"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Provider"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Version"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Date"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["InstallDate"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Size"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Signer"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Device"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["BootCritical"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["DeviceId"] = new(StringComparer.CurrentCultureIgnoreCase),
        ["Files"] = new(StringComparer.CurrentCultureIgnoreCase),
    };
    private DriverStoreSettings settings = new();
    private DriverStoreSnapshot? snapshot;
    private DispatcherQueueTimer? searchTimer;
    private CancellationTokenSource? operation;
    private bool busy;
    private bool initialized;
    private bool updatingFilters;
    private string searchText = string.Empty;
    private string sortColumn = "Inf";
    private string groupColumn = "DriverClass";
    private bool sortAscending = true;

    public DriverPage()
    {
        this.InitializeComponent();
        this.DriverList.ItemsSource = this.visibleItems;
        this.searchTimer = this.DispatcherQueue.CreateTimer();
        this.searchTimer.Interval = TimeSpan.FromMilliseconds(300);
        this.searchTimer.IsRepeating = false;
        this.searchTimer.Tick += (_, _) => this.ApplyFilter();
        this.Loaded += this.DriverPage_Loaded;
        this.Unloaded += this.DriverPage_Unloaded;

        this.GroupFilter.ItemsSource = new[]
        {
            new FilterChoice("DriverClass", Loc.Get("L.Drivers.Filter.GroupByClass")),
            new FilterChoice("Provider", Loc.Get("L.Drivers.Filter.GroupByProvider")),
            new FilterChoice("Device", Loc.Get("L.Drivers.Filter.GroupByDevice")),
            new FilterChoice("Inf", Loc.Get("L.Drivers.Columns.Inf")),
            new FilterChoice("OemInf", Loc.Get("L.Drivers.Columns.OemInf")),
            new FilterChoice("ExtensionId", Loc.Get("L.Drivers.Columns.ExtensionId")),
            new FilterChoice("Version", Loc.Get("L.Drivers.Columns.Version")),
            new FilterChoice("Date", Loc.Get("L.Drivers.Columns.Date")),
            new FilterChoice("InstallDate", Loc.Get("L.Drivers.Columns.InstallDate")),
            new FilterChoice("Size", Loc.Get("L.Drivers.Columns.Size")),
            new FilterChoice("Signer", Loc.Get("L.Drivers.Columns.Signer")),
            new FilterChoice("BootCritical", Loc.Get("L.Drivers.Columns.BootCritical")),
            new FilterChoice("DeviceId", Loc.Get("L.Drivers.Columns.DeviceId")),
            new FilterChoice("Files", Loc.Get("L.Drivers.Columns.Files")),
            new FilterChoice("none", Loc.Get("L.Drivers.Filter.NoGroup")),
        };
        this.GroupFilter.SelectedIndex = 0;
        this.DeviceFilter.ItemsSource = new[]
        {
            new FilterChoice("all", Loc.Get("L.Drivers.Filter.AllDevices")),
            new FilterChoice("has", Loc.Get("L.Drivers.Filter.HasDevice")),
            new FilterChoice("no", Loc.Get("L.Drivers.Filter.NoDevice")),
        };
        this.DeviceFilter.SelectedIndex = 0;
        this.ClassFilter.ItemsSource = new[] { new FilterChoice("all", Loc.Get("L.Drivers.Filter.AllClasses")) };
        this.ClassFilter.SelectedIndex = 0;
        this.UpdateHeaderIndicators();
        this.ApplyColumnLayout();
        this.DriverList.ContainerContentChanging += this.DriverList_ContainerContentChanging;
        this.DriverList.SizeChanged += this.DriverList_SizeChanged;
    }

    private sealed record FilterChoice(string Value, string Display);

    private async void DriverPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (this.initialized)
        {
            return;
        }

        this.initialized = true;
        this.settings = DriverStoreSettings.Load();
        this.AdminBar.IsOpen = !AdminHelper.IsAdministrator;
        this.AdminBar.Message = Loc.Get("L.Drivers.AdminRequired");
        this.NativeOption.IsChecked = this.settings.BackendValue == DriverBackend.Native;
        this.DismOption.IsChecked = this.settings.BackendValue == DriverBackend.Dism;
        this.PnpOption.IsChecked = this.settings.BackendValue == DriverBackend.PnpUtil;
        this.NativeOption.IsEnabled = DriverStoreService.NativeAvailable;
        this.DismOption.IsEnabled = DriverStoreService.DismAvailable;
        this.PnpOption.IsEnabled = DriverStoreService.PnpUtilAvailable;
        this.BootCriticalOption.IsChecked = this.settings.IncludeBootCritical;
        this.WarnUnusedOption.IsChecked = this.settings.WarnBeforeUnused;
        this.DetailsOption.IsChecked = this.settings.ShowDetails;
        this.ApplyDetailsVisibility();
        this.ConfigureStore(this.settings.BackendValue, this.settings.OfflinePath, false);
        await this.RefreshAsync();
    }

    private void DriverPage_Unloaded(object sender, RoutedEventArgs e)
    {
        this.operation?.Cancel();
        this.settings.DetailsWidth = this.DetailsColumn.ActualWidth;
        this.settings.ShowDetails = this.DetailsColumn.ActualWidth > 0;
        this.settings.Save();
    }

    private void ConfigureStore(DriverBackend backend, string? offlinePath, bool showError = true)
    {
        try
        {
            this.service.Configure(backend, offlinePath);
            this.settings.Backend = backend.ToString();
            this.settings.OfflinePath = offlinePath ?? string.Empty;
        }
        catch (Exception ex)
        {
            DriverStoreService.Log("Configure failed: " + ex);
            if (showError)
            {
                this.ShowError(ex.Message);
            }

            this.service.Configure(DriverBackend.Native, null);
            this.settings.Backend = DriverBackend.Native.ToString();
        }

        this.NativeOption.IsChecked = this.service.Backend == DriverBackend.Native;
        this.DismOption.IsChecked = this.service.Backend == DriverBackend.Dism;
        this.PnpOption.IsChecked = this.service.Backend == DriverBackend.PnpUtil;
        this.PnpOption.IsEnabled = DriverStoreService.PnpUtilAvailable && !this.service.Offline;
        this.GhostDevicesItem.IsEnabled = !this.service.Offline;
        this.InstallCheck.IsEnabled = this.service.SupportsAddInstall;
        this.SelectOldButton.IsEnabled = this.service.SupportsDeviceName;
        this.SelectUnusedButton.IsEnabled = this.service.SupportsDeviceName;
        this.ExportSelectedButton.Visibility = this.service.SupportsExportDriver ? Visibility.Visible : Visibility.Collapsed;
        this.ExportAllButton.Visibility = this.service.SupportsExportAll ? Visibility.Visible : Visibility.Collapsed;
        this.settings.Save();
    }

    private async Task RefreshAsync()
    {
        if (this.busy)
        {
            return;
        }

        this.operation?.Cancel();
        using var cts = new CancellationTokenSource();
        this.operation = cts;
        this.SetBusy(true, Loc.Get("L.Drivers.Status.Scanning"));
        try
        {
            var result = await this.service.EnumerateAsync(cts.Token);
            this.snapshot = result;
            this.allRows.Clear();
            foreach (var entry in result.Entries)
            {
                var row = new DriverRow(entry) { Layout = this.columnLayout };
                row.PropertyChanged += this.Row_PropertyChanged;
                row.RowWidth = Math.Max(0, this.DriverList.ActualWidth - 2);
                this.allRows.Add(row);
            }

            this.BuildClassFilter();
            this.ApplyFilter();
            this.AutoFitColumns();
            this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, this.AutoFitColumns);
            this.ClearDetails();
            this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.Found"), this.allRows.Count), StatusKind.Normal);
            this.UpdateActions();
        }
        catch (OperationCanceledException)
        {
            this.ShowStatus(Loc.Get("L.Common.Cancelled"), StatusKind.Warning);
        }
        catch (Exception ex)
        {
            DriverStoreService.Log("Enumerate failed: " + ex);
            this.ShowError(ex.Message);
        }
        finally
        {
            if (this.operation == cts)
            {
                this.operation = null;
            }

            this.SetBusy(false, null);
        }
    }

    private void ApplyFilter()
    {
        var selected = this.DriverList.SelectedItems.Cast<object>().OfType<DriverRow>().ToArray();
        this.visibleItems.Clear();
        var matching = this.allRows.Where(this.Matches).ToList();
        var sorted = this.SortRows(matching).ToList();
        var groupMode = this.groupColumn;

        if (groupMode == "none")
        {
            foreach (var row in sorted) this.visibleItems.Add(row);
        }
        else
        {
            var groups = sorted
                .GroupBy(row => this.GroupKey(row, groupMode))
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (!this.sortAscending && this.sortColumn == groupMode) groups.Reverse();
            foreach (var group in groups)
            {
                this.visibleItems.Add(new DriverGroupHeader(group.Key, group.Count()));
                foreach (var row in group) this.visibleItems.Add(row);
            }
        }

        this.CountText.Text = string.Format(Loc.Get("L.Drivers.Status.Count"), matching.Count, this.allRows.Count);
        this.StatusCountText.Text = string.Format(Loc.Get("L.Drivers.Status.CheckedCount"), this.allRows.Count(row => row.IsChecked));
        if (selected.Length == 1 && this.visibleItems.Contains(selected[0]))
        {
            this.DriverList.SelectedItems.Add(selected[0]);
        }

        this.UpdateActions();
    }

    private void BuildClassFilter()
    {
        var current = (this.ClassFilter.SelectedItem as FilterChoice)?.Value ?? "all";
        var items = new List<FilterChoice> { new("all", Loc.Get("L.Drivers.Filter.AllClasses")) };
        items.AddRange(this.allRows
            .Select(row => row.DriverClass)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase)
            .Select(value => new FilterChoice(value, value)));
        this.updatingFilters = true;
        this.ClassFilter.ItemsSource = items;
        this.ClassFilter.SelectedItem = items.FirstOrDefault(item => item.Value == current) ?? items[0];
        this.updatingFilters = false;
    }

    private string GroupKey(DriverRow row, string mode)
    {
        var value = mode switch
        {
            "Provider" => row.Provider,
            "Device" => string.IsNullOrWhiteSpace(row.DeviceText) ? Loc.Get("L.Drivers.Filter.NoDevice") : row.DeviceText,
            "Inf" => row.Inf,
            "OemInf" => row.OemInf,
            "ExtensionId" => row.ExtensionId,
            "Version" => row.VersionText,
            "Date" => string.IsNullOrWhiteSpace(row.DateText) ? "—" : row.DateText,
            "InstallDate" => row.InstallDateText,
            "Size" => string.IsNullOrWhiteSpace(row.SizeText) ? "—" : row.SizeText,
            "Signer" => row.Signer,
            "BootCritical" => row.BootCriticalText,
            "DeviceId" => row.DeviceId,
            "Files" => row.FilesText,
            _ => row.DriverClass,
        };
        return string.IsNullOrWhiteSpace(value) ? "—" : value;
    }

    private IEnumerable<DriverRow> SortRows(IEnumerable<DriverRow> rows)
    {
        var list = rows.ToList();
        list.Sort(this.CompareRows);
        if (!this.sortAscending) list.Reverse();
        return list;
    }

    private int CompareRows(DriverRow left, DriverRow right)
    {
        int result = this.sortColumn switch
        {
            "DriverClass" => CompareText(left.DriverClass, right.DriverClass),
            "OemInf" => CompareText(left.OemInf, right.OemInf),
            "ExtensionId" => CompareText(left.ExtensionId, right.ExtensionId),
            "Provider" => CompareText(left.Provider, right.Provider),
            "Version" => CompareVersion(left.Entry.DriverVersion, right.Entry.DriverVersion),
            "Date" => left.Entry.DriverDate.CompareTo(right.Entry.DriverDate),
            "InstallDate" => CompareText(left.InstallDateText, right.InstallDateText),
            "Size" => left.Entry.DriverSize.CompareTo(right.Entry.DriverSize),
            "Signer" => CompareText(left.Signer, right.Signer),
            "Device" => CompareText(left.DeviceText, right.DeviceText),
            "BootCritical" => left.IsBootCritical.CompareTo(right.IsBootCritical),
            "DeviceId" => CompareText(left.DeviceId, right.DeviceId),
            "Files" => CompareText(left.FilesText, right.FilesText),
            _ => CompareText(left.Inf, right.Inf),
        };
        return result != 0 ? result : CompareText(left.Inf, right.Inf);
    }

    private static int CompareText(string? left, string? right)
        => string.Compare(left ?? string.Empty, right ?? string.Empty, StringComparison.CurrentCultureIgnoreCase);

    private static int CompareVersion(Version? left, Version? right)
    {
        if (left is null) return right is null ? 0 : -1;
        if (right is null) return 1;
        return left.CompareTo(right);
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string column }) return;
        if (this.sortColumn == column)
        {
            this.sortAscending = !this.sortAscending;
        }
        else
        {
            this.sortColumn = column;
            this.sortAscending = true;
        }
        this.groupColumn = column;
        this.updatingFilters = true;
        this.SyncGroupFilter(column);
        this.updatingFilters = false;
        this.UpdateHeaderIndicators();
        this.ApplyFilter();
    }

    private void SyncGroupFilter(string column)
    {
        var items = (this.GroupFilter.ItemsSource as IEnumerable<FilterChoice>)?.ToArray() ?? Array.Empty<FilterChoice>();
        var match = items.FirstOrDefault(item => item.Value == column);
        if (match is not null) this.GroupFilter.SelectedItem = match;
    }

    private void UpdateHeaderIndicators()
    {
        void Set(Button button, string key)
        {
            button.Content = Loc.Get(key) + (this.sortColumn == (string)button.Tag
                ? (this.sortAscending ? " ▲" : " ▼")
                : string.Empty);
        }
        Set(this.HeaderInf, "L.Drivers.Columns.Inf");
        Set(this.HeaderOemInf, "L.Drivers.Columns.OemInf");
        Set(this.HeaderClass, "L.Drivers.Columns.Class");
        Set(this.HeaderExtensionId, "L.Drivers.Columns.ExtensionId");
        Set(this.HeaderProvider, "L.Drivers.Columns.Provider");
        Set(this.HeaderVersion, "L.Drivers.Columns.Version");
        Set(this.HeaderDate, "L.Drivers.Columns.Date");
        Set(this.HeaderInstallDate, "L.Drivers.Columns.InstallDate");
        Set(this.HeaderSize, "L.Drivers.Columns.Size");
        Set(this.HeaderSigner, "L.Drivers.Columns.Signer");
        Set(this.HeaderDevice, "L.Drivers.Columns.Device");
        Set(this.HeaderBootCritical, "L.Drivers.Columns.BootCritical");
        Set(this.HeaderDeviceId, "L.Drivers.Columns.DeviceId");
        Set(this.HeaderFiles, "L.Drivers.Columns.Files");
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (this.updatingFilters || !this.initialized) return;
        if (ReferenceEquals(sender, this.GroupFilter))
        {
            this.groupColumn = (this.GroupFilter.SelectedItem as FilterChoice)?.Value ?? "DriverClass";
        }
        this.ApplyFilter();
    }

    private void Column_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem { Tag: string column } item) return;
        this.columnLayout.SetVisible(column, item.IsChecked);
        this.ApplyColumnLayout();
        this.ApplyFilter();
        this.AutoFitColumns();
    }

    private void AutoFit_Click(object sender, RoutedEventArgs e) => this.AutoFitColumns();

    private void Header_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is Button { Tag: string column } button)
        {
            e.Handled = true;
            this.ShowColumnFilter(column, button);
        }
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string column } button)
        {
            this.ShowColumnFilter(column, button);
        }
    }

    private void ShowColumnFilter(string column, FrameworkElement anchor)
    {
        var set = this.columnFilters[column];
        var values = this.allRows
            .Select(row => this.GetColumnValue(row, column))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var flyout = new MenuFlyout();
        var clear = new MenuFlyoutItem { Text = Loc.Get("L.Drivers.Filter.ClearColumn") };
        clear.Click += (_, _) => { set.Clear(); this.ApplyFilter(); };
        flyout.Items.Add(clear);
        flyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var value in values)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = string.IsNullOrWhiteSpace(value) ? Loc.Get("L.Drivers.Filter.Empty") : value,
                IsChecked = set.Contains(value),
            };
            item.Click += (_, _) =>
            {
                if (item.IsChecked) set.Add(value); else set.Remove(value);
                this.ApplyFilter();
            };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(anchor);
    }

    private void ApplyColumnLayout()
    {
        this.HeaderInfCell.Visibility = this.columnLayout.InfVisibility;
        this.HeaderOemInfCell.Visibility = this.columnLayout.OemInfVisibility;
        this.HeaderClassCell.Visibility = this.columnLayout.ClassVisibility;
        this.HeaderExtensionIdCell.Visibility = this.columnLayout.ExtensionIdVisibility;
        this.HeaderProviderCell.Visibility = this.columnLayout.ProviderVisibility;
        this.HeaderVersionCell.Visibility = this.columnLayout.VersionVisibility;
        this.HeaderDateCell.Visibility = this.columnLayout.DateVisibility;
        this.HeaderInstallDateCell.Visibility = this.columnLayout.InstallDateVisibility;
        this.HeaderSizeCell.Visibility = this.columnLayout.SizeVisibility;
        this.HeaderSignerCell.Visibility = this.columnLayout.SignerVisibility;
        this.HeaderDeviceCell.Visibility = this.columnLayout.DeviceVisibility;
        this.HeaderBootCriticalCell.Visibility = this.columnLayout.BootCriticalVisibility;
        this.HeaderDeviceIdCell.Visibility = this.columnLayout.DeviceIdVisibility;
        this.HeaderFilesCell.Visibility = this.columnLayout.FilesVisibility;
        this.ColumnOemInfOption.IsChecked = this.columnLayout.IsVisible("OemInf");
        this.ColumnClassOption.IsChecked = this.columnLayout.IsVisible("DriverClass");
        this.ColumnExtensionIdOption.IsChecked = this.columnLayout.IsVisible("ExtensionId");
        this.ColumnProviderOption.IsChecked = this.columnLayout.IsVisible("Provider");
        this.ColumnVersionOption.IsChecked = this.columnLayout.IsVisible("Version");
        this.ColumnDateOption.IsChecked = this.columnLayout.IsVisible("Date");
        this.ColumnInstallDateOption.IsChecked = this.columnLayout.IsVisible("InstallDate");
        this.ColumnSizeOption.IsChecked = this.columnLayout.IsVisible("Size");
        this.ColumnSignerOption.IsChecked = this.columnLayout.IsVisible("Signer");
        this.ColumnDeviceOption.IsChecked = this.columnLayout.IsVisible("Device");
        this.ColumnBootCriticalOption.IsChecked = this.columnLayout.IsVisible("BootCritical");
        this.ColumnDeviceIdOption.IsChecked = this.columnLayout.IsVisible("DeviceId");
        this.ColumnFilesOption.IsChecked = this.columnLayout.IsVisible("Files");
    }

    private void DriverList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem item)
        {
            item.Width = Math.Max(0, sender.ActualWidth - 2);
        }
    }

    private void DriverList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(0, this.DriverList.ActualWidth - 2);
        foreach (var row in this.allRows)
        {
            row.RowWidth = width;
        }

        if (this.allRows.Count > 0)
        {
            this.AutoFitColumns();
        }
    }

    private void AutoFitColumns()
    {
        var available = Math.Max(480, this.DriverList.ActualWidth - 24);
        var visible = new[] { "Inf", "OemInf", "DriverClass", "ExtensionId", "Provider", "Version", "Date", "InstallDate", "Size", "Signer", "Device", "BootCritical", "DeviceId", "Files" }
            .Where(this.columnLayout.IsVisible).ToArray();
        var widths = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var column in visible.Where(column => column != "Device"))
        {
            var content = this.allRows.Count == 0
                ? 0
                : this.allRows.Max(row => MeasureText(this.GetColumnValue(row, column), 14, false));
            var header = MeasureText(Loc.Get("L.Drivers.Columns." + HeaderKey(column)), 12, true) + 8;
            widths[column] = Math.Clamp(Math.Max(content + 10, header), 54, 360);
        }

        if (visible.Contains("Device"))
        {
            var used = widths.Values.Sum();
            widths["Device"] = Math.Max(120, available - used);

            if (used + 120 > available)
            {
                widths["Device"] = 120;
                var excess = used + 120 - available;
                foreach (var column in new[] { "Signer", "Provider", "DriverClass", "OemInf", "ExtensionId", "Version", "Inf", "Date", "InstallDate", "Size", "BootCritical", "DeviceId", "Files" })
                {
                    if (excess <= 0) break;
                    if (!widths.TryGetValue(column, out var value)) continue;
                    var take = Math.Min(excess, Math.Max(0, value - 54));
                    widths[column] = value - take;
                    excess -= take;
                }
            }
        }

        this.columnLayout.ApplyWidths(widths);
        this.ApplyColumnLayout();
    }

    private static double MeasureText(string text, double fontSize, bool semibold)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            TextWrapping = TextWrapping.NoWrap,
            FontWeight = semibold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        block.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return block.DesiredSize.Width;
    }

    private static string HeaderKey(string column) => column switch
    {
        "DriverClass" => "Class",
        _ => column,
    };

    private string GetColumnValue(DriverRow row, string column) => column switch
    {
        "Inf" => row.Inf,
        "OemInf" => row.OemInf,
        "DriverClass" => row.DriverClass,
        "ExtensionId" => row.ExtensionId,
        "Provider" => row.Provider,
        "Version" => row.VersionText,
        "Date" => row.DateText,
        "InstallDate" => row.InstallDateText,
        "Size" => row.SizeText,
        "Signer" => row.Signer,
        "Device" => row.DeviceText,
        "BootCritical" => row.BootCriticalText,
        "DeviceId" => row.DeviceId,
        "Files" => row.FilesText,
        _ => string.Empty,
    };

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        this.SearchBox.Text = string.Empty;
        this.searchText = string.Empty;
        this.updatingFilters = true;
        this.ClassFilter.SelectedIndex = 0;
        this.DeviceFilter.SelectedIndex = 0;
        this.GroupFilter.SelectedIndex = 0;
        this.updatingFilters = false;
        foreach (var set in this.columnFilters.Values) set.Clear();
        this.groupColumn = "DriverClass";
        this.ApplyFilter();
    }

    private bool Matches(DriverRow row)
    {
        var classValue = (this.ClassFilter.SelectedItem as FilterChoice)?.Value ?? "all";
        if (classValue != "all" && !string.Equals(row.DriverClass, classValue, StringComparison.CurrentCultureIgnoreCase))
        {
            return false;
        }

        var deviceValue = (this.DeviceFilter.SelectedItem as FilterChoice)?.Value ?? "all";
        if (deviceValue == "has" && !row.Entry.HasDeviceAssociation) return false;
        if (deviceValue == "no" && row.Entry.HasDeviceAssociation) return false;

        foreach (var pair in this.columnFilters)
        {
            if (pair.Value.Count > 0 && !pair.Value.Contains(this.GetColumnValue(row, pair.Key))) return false;
        }

        if (string.IsNullOrWhiteSpace(this.searchText)) return true;

        var query = this.searchText;
        bool Contains(string? value) => value?.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
        return Contains(row.Inf) || Contains(row.OemInf) || Contains(row.DriverClass) || Contains(row.Provider)
            || Contains(row.VersionText) || Contains(row.DateText) || Contains(row.InstallDateText)
            || Contains(row.DeviceText) || Contains(row.Signer) || Contains(row.DeviceId)
            || Contains(row.ExtensionId) || Contains(row.Folder);
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DriverRow.IsChecked))
        {
            this.UpdateActions();
        }
    }

    private void UpdateActions()
    {
        var checkedRows = this.CheckedRows();
        var hasChecked = checkedRows.Count > 0;
        var hasSelection = this.SelectedRows().Count > 0;
        var canExport = hasChecked || hasSelection;
        this.DeleteButton.IsEnabled = !this.busy && hasChecked && this.service.SupportsAddInstall;
        this.ForceCheck.IsEnabled = !this.busy && hasChecked && this.service.SupportsForceDeletion;
        this.ExportSelectedButton.IsEnabled = !this.busy && canExport && this.service.SupportsExportDriver;
        this.ExportSelectedListItem.IsEnabled = !this.busy && canExport;
        this.ExportAllListItem.IsEnabled = !this.busy && this.allRows.Count > 0;
        this.ExportAllButton.IsEnabled = !this.busy && this.allRows.Count > 0 && this.service.SupportsExportAll;
        this.SelectOldButton.IsEnabled = !this.busy && this.service.SupportsDeviceName && this.allRows.Count > 0;
        this.SelectUnusedButton.IsEnabled = this.SelectOldButton.IsEnabled;
        this.StatusCountText.Text = string.Format(Loc.Get("L.Drivers.Status.CheckedCount"), checkedRows.Count);
    }

    private void SetBusy(bool value, string? status)
    {
        this.busy = value;
        this.BusyRing.IsActive = value;
        this.RefreshButton.IsEnabled = !value;
        this.AddButton.IsEnabled = !value && this.service.SupportsAddInstall;
        this.InstallCheck.IsEnabled = !value && this.service.SupportsAddInstall;
        this.SearchBox.IsEnabled = !value;
        this.ClassFilter.IsEnabled = !value;
        this.DeviceFilter.IsEnabled = !value;
        this.GroupFilter.IsEnabled = !value;
        this.ClearFilterButton.IsEnabled = !value;
        this.NativeOption.IsEnabled = !value && DriverStoreService.NativeAvailable;
        this.DismOption.IsEnabled = !value && DriverStoreService.DismAvailable;
        this.PnpOption.IsEnabled = !value && DriverStoreService.PnpUtilAvailable && !this.service.Offline;
        this.GhostDevicesItem.IsEnabled = !value && !this.service.Offline;
        this.UpdateActions();
        if (status is not null)
        {
            this.ShowStatus(status, StatusKind.Normal);
        }
    }

    private List<DriverRow> CheckedRows() => this.allRows.Where(row => row.IsChecked).ToList();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        this.searchText = this.SearchBox.Text.Trim();
        this.searchTimer?.Stop();
        this.searchTimer?.Start();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = this.RefreshAsync();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy || !this.service.SupportsAddInstall)
        {
            return;
        }

        var folder = await PickerHelper.PickFolderAsync(App.Shell!);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        await this.RunOperationAsync(async token =>
        {
            var result = await this.service.AddAsync(folder, this.InstallCheck.IsChecked == true, token);
            if (result.Success)
            {
                this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.Added"), result.Added), StatusKind.Success);
            }
            else
            {
                this.ShowError(string.Format(Loc.Get("L.Drivers.Status.AddFailed"), result.Message));
            }
        }, Loc.Get("L.Drivers.Status.Adding"));
    }

    private async void Delete_Click(object sender, RoutedEventArgs e) => await this.DeleteRowsAsync(this.CheckedRows());

    private async void ContextDelete_Click(object sender, RoutedEventArgs e)
    {
        await this.DeleteRowsAsync(this.SelectedRows());
    }

    private async Task DeleteRowsAsync(IReadOnlyList<DriverRow> rows)
    {
        if (this.busy || rows.Count == 0)
        {
            return;
        }

        var force = this.ForceCheck.IsChecked == true;
        var message = string.Format(Loc.Get(force ? "L.Drivers.Confirm.ForceDelete" : "L.Drivers.Confirm.Delete"), rows.Count);
        if (!await this.ConfirmAsync(Loc.Get("L.Drivers.Confirm.Title"), message))
        {
            return;
        }

        await this.RunOperationAsync(async token =>
        {
            var result = await this.service.DeleteAsync(rows.Select(row => row.Entry).ToList(), force, token);
            if (result.Success)
            {
                this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.Deleted"), rows.Count), StatusKind.Success);
            }
            else
            {
                this.ShowError(string.Format(Loc.Get("L.Drivers.Status.DeleteFailed"), result.Failed, result.Message));
            }
        }, Loc.Get("L.Drivers.Status.Deleting"));

        this.ForceCheck.IsChecked = false;
    }

    private async void ExportSelected_Click(object sender, RoutedEventArgs e)
    {
        var rows = this.SelectedRows();
        if (rows.Count == 0)
        {
            rows = this.CheckedRows();
        }

        await this.ExportRowsAsync(rows);
    }

    private async void ExportAll_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy || !this.service.SupportsExportAll)
        {
            return;
        }

        var folder = await PickerHelper.PickFolderAsync(App.Shell!);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        await this.RunOperationAsync(async token =>
        {
            var result = await this.service.ExportAllAsync(folder, token);
            if (result.Success)
            {
                this.ShowStatus(Loc.Get("L.Drivers.Status.ExportedAll"), StatusKind.Success);
            }
            else
            {
                this.ShowError(string.Format(Loc.Get("L.Drivers.Status.ExportFailed"), result.Message));
            }
        }, Loc.Get("L.Drivers.Status.Exporting"));
    }

    private async Task ExportRowsAsync(IReadOnlyList<DriverRow> rows)
    {
        if (this.busy || rows.Count == 0 || !this.service.SupportsExportDriver)
        {
            return;
        }

        var folder = await PickerHelper.PickFolderAsync(App.Shell!);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        await this.RunOperationAsync(async token =>
        {
            var result = await this.service.ExportAsync(rows.Select(row => row.Entry).ToList(), folder, token);
            if (result.Success)
            {
                this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.Exported"), rows.Count), StatusKind.Success);
            }
            else
            {
                this.ShowError(string.Format(Loc.Get("L.Drivers.Status.ExportFailed"), result.Message));
            }
        }, Loc.Get("L.Drivers.Status.Exporting"));
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action, string status)
    {
        if (this.busy)
        {
            return;
        }

        using var cts = new CancellationTokenSource();
        this.operation = cts;
        this.SetBusy(true, status);
        try
        {
            await action(cts.Token);
            await this.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            this.ShowStatus(Loc.Get("L.Common.Cancelled"), StatusKind.Warning);
        }
        catch (Exception ex)
        {
            DriverStoreService.Log("Operation failed: " + ex);
            this.ShowError(ex.Message);
        }
        finally
        {
            if (this.operation == cts)
            {
                this.operation = null;
            }

            this.SetBusy(false, null);
        }
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        var rows = this.SelectedRows();
        var check = !rows.All(row => row.IsChecked);
        foreach (var row in rows)
        {
            row.IsChecked = check;
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var rows = this.visibleItems.OfType<DriverRow>().ToList();
        var check = !rows.Any(row => row.IsChecked);
        foreach (var row in rows)
        {
            row.IsChecked = check;
        }
    }

    private void Invert_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in this.visibleItems.OfType<DriverRow>())
        {
            row.IsChecked = !row.IsChecked;
        }
    }

    private void SelectOld_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy || !this.service.SupportsDeviceName)
        {
            return;
        }

        this.SearchBox.Text = string.Empty;
        this.searchText = string.Empty;
        var candidates = this.allRows.Where(row => this.settings.IncludeBootCritical || row.Entry.BootCritical != true).ToList();
        var selected = new HashSet<DriverStoreEntry>();
        foreach (var versions in DriverInsights.GroupVersions(candidates.Select(row => row.Entry)))
        {
            foreach (var version in versions.Skip(1).Where(group => group.All(entry => !entry.HasDeviceAssociation)))
            {
                foreach (var entry in version)
                {
                    selected.Add(entry);
                }
            }
        }

        this.ApplyFilter();
        foreach (var row in this.allRows)
        {
            row.IsChecked = selected.Contains(row.Entry);
        }

        if (selected.Count == 0)
        {
            this.ShowStatus(Loc.Get("L.Drivers.Status.NoOld"), StatusKind.Warning);
        }
        else
        {
            this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.SelectedOld"), selected.Count), StatusKind.Warning);
        }
    }

    private async void SelectUnused_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy || !this.service.SupportsDeviceName)
        {
            return;
        }

        if (this.settings.WarnBeforeUnused && !await this.ConfirmAsync(Loc.Get("L.Drivers.Confirm.Title"), Loc.Get("L.Drivers.Confirm.Unused")))
        {
            return;
        }

        this.SearchBox.Text = string.Empty;
        this.searchText = string.Empty;
        this.ApplyFilter();
        var rows = this.allRows
            .Where(row => !row.Entry.HasDeviceAssociation && (this.settings.IncludeBootCritical || row.Entry.BootCritical != true))
            .ToList();
        foreach (var row in this.allRows)
        {
            row.IsChecked = rows.Contains(row);
        }

        if (rows.Count == 0)
        {
            this.ShowStatus(Loc.Get("L.Drivers.Status.NoUnused"), StatusKind.Warning);
        }
        else
        {
            this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.SelectedUnused"), rows.Count), StatusKind.Warning);
        }
    }

    private async void ChooseStore_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy)
        {
            return;
        }

        var online = new RadioButton { Content = Loc.Get("L.Drivers.Store.Online"), IsChecked = !this.service.Offline, GroupName = "DriverStore" };
        var offline = new RadioButton { Content = Loc.Get("L.Drivers.Store.Offline"), IsChecked = this.service.Offline, GroupName = "DriverStore" };
        var pathBox = new TextBox { PlaceholderText = Loc.Get("L.Drivers.Store.PathHint"), Text = this.settings.OfflinePath, IsEnabled = this.service.Offline };
        var browse = new Button { Content = Loc.Get("L.Common.Browse"), HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(online);
        panel.Children.Add(offline);
        panel.Children.Add(pathBox);
        panel.Children.Add(browse);
        offline.Checked += (_, _) => pathBox.IsEnabled = true;
        online.Checked += (_, _) => pathBox.IsEnabled = false;
        browse.Click += async (_, _) =>
        {
            var folder = await PickerHelper.PickFolderAsync(App.Shell!);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                pathBox.Text = folder;
            }
        };

        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Drivers.Store.Title"),
            Content = panel,
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var isOffline = offline.IsChecked == true;
        var path = isOffline ? pathBox.Text.Trim() : null;
        if (isOffline && (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || !Directory.Exists(Path.Combine(path, "Windows"))))
        {
            this.ShowError(Loc.Get("L.Drivers.Store.Invalid"));
            return;
        }

        if (isOffline && this.service.Backend == DriverBackend.PnpUtil)
        {
            this.ConfigureStore(DriverBackend.Native, path, false);
        }
        else
        {
            this.ConfigureStore(this.service.Backend, path, false);
        }

        await this.RefreshAsync();
    }

    private async void GhostDevices_Click(object sender, RoutedEventArgs e)
    {
        if (this.busy || this.service.Offline)
        {
            return;
        }

        this.SetBusy(true, Loc.Get("L.Drivers.Status.ScanningGhosts"));
        IReadOnlyList<GhostDevice> devices;
        try
        {
            devices = await DriverStoreService.GetGhostDevicesAsync();
        }
        catch (Exception ex)
        {
            this.ShowError(ex.Message);
            return;
        }
        finally
        {
            this.SetBusy(false, null);
        }

        if (devices.Count == 0)
        {
            await this.ShowDialogAsync(Loc.Get("L.Drivers.Ghost.Title"), Loc.Get("L.Drivers.Ghost.None"));
            return;
        }

        var checks = new List<(GhostDevice Device, CheckBox Box)>();
        var panel = new StackPanel { Spacing = 4 };
        foreach (var device in devices)
        {
            var box = new CheckBox
            {
                Content = $"{device.Name ?? device.InstanceId} — {device.ClassName}",
                IsChecked = device.SelectedByDefault,
                Tag = device,
            };
            checks.Add((device, box));
            panel.Children.Add(box);
        }

        var scroll = new ScrollViewer { Content = panel, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var dialog = new ContentDialog
        {
            Title = Loc.Get("L.Drivers.Ghost.Title"),
            Content = scroll,
            PrimaryButtonText = Loc.Get("L.Drivers.Ghost.Remove"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var selected = checks.Where(pair => pair.Box.IsChecked == true).Select(pair => pair.Device).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        this.SetBusy(true, Loc.Get("L.Drivers.Status.RemovingGhosts"));
        try
        {
            var failed = await DriverStoreService.RemoveGhostDevicesAsync(selected);
            this.ShowStatus(string.Format(Loc.Get("L.Drivers.Status.GhostsRemoved"), selected.Count - failed, failed), failed == 0 ? StatusKind.Success : StatusKind.Warning);
        }
        catch (Exception ex)
        {
            this.ShowError(ex.Message);
        }
        finally
        {
            this.SetBusy(false, null);
        }

        await this.RefreshAsync();
    }

    private async void ExportSelectedList_Click(object sender, RoutedEventArgs e) => await this.ExportListAsync(this.CheckedRows());

    private async void ExportAllList_Click(object sender, RoutedEventArgs e) => await this.ExportListAsync(this.allRows);

    private async Task ExportListAsync(IReadOnlyList<DriverRow> rows)
    {
        var path = await PickerHelper.PickSaveFileAsync(App.Shell!, "drivers.csv", ".csv", "CSV");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var builder = new StringBuilder();
        builder.AppendLine("OEM INF,INF,Package Provider,Driver Class,Driver Date,Driver Version,Driver Signer,Driver Size,Driver Folder,Device Id,Device Name,Device Present,Install Date,Boot Critical,Extension Id");
        foreach (var row in rows)
        {
            var e = row.Entry;
            builder.AppendLine(string.Join(",",
                Csv(e.DriverPublishedName), Csv(e.DriverInfName), Csv(e.DriverPkgProvider), Csv(e.DriverClass),
                Csv(e.DriverDate.ToString("d")), Csv(e.DriverVersion?.ToString()), Csv(e.DriverSignerName),
                Csv(e.DriverSize.ToString()), Csv(e.DriverFolderLocation), Csv(e.DeviceId), Csv(e.DeviceName),
                Csv(e.DevicePresent?.ToString()), Csv(e.InstallDate?.ToString("d")), Csv(e.BootCritical?.ToString()),
                Csv(e.DriverExtensionId == Guid.Empty ? string.Empty : e.DriverExtensionId.ToString())));
        }

        try
        {
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(true));
            this.ShowStatus(Loc.Get("L.Drivers.Status.ListExported"), StatusKind.Success);
        }
        catch (Exception ex)
        {
            this.ShowError(ex.Message);
        }
    }

    private static string Csv(string? value)
    {
        value ??= string.Empty;
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0]) && !char.IsDigit(value[0]))
        {
            value = "'" + value;
        }

        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private void ViewLogs_Click(object sender, RoutedEventArgs e)
    {
        var path = DriverStoreService.LogPath;
        try
        {
            Process.Start(new ProcessStartInfo(File.Exists(path) ? path : "notepad.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            this.ShowError(ex.Message);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => App.Shell?.Close();

    private void Backend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem item || item.Tag is not string tag || this.busy)
        {
            return;
        }

        if (!Enum.TryParse<DriverBackend>(tag, out var backend))
        {
            return;
        }

        if (backend == DriverBackend.Dism && !DriverStoreService.DismAvailable)
        {
            this.ShowError(Loc.Get("L.Drivers.Status.DismUnavailable"));
            return;
        }

        if (backend == DriverBackend.PnpUtil && !DriverStoreService.PnpUtilAvailable)
        {
            this.ShowError(Loc.Get("L.Drivers.Status.PnpUnavailable"));
            return;
        }

        if (backend == DriverBackend.PnpUtil && this.service.Offline)
        {
            this.ShowError(Loc.Get("L.Drivers.Status.PnpOffline"));
            return;
        }

        var offline = this.service.Offline ? this.settings.OfflinePath : null;
        this.ConfigureStore(backend, offline, false);
        _ = this.RefreshAsync();
    }

    private void BootCritical_Click(object sender, RoutedEventArgs e)
    {
        this.settings.IncludeBootCritical = this.BootCriticalOption.IsChecked;
        this.settings.Save();
    }

    private void WarnUnused_Click(object sender, RoutedEventArgs e)
    {
        this.settings.WarnBeforeUnused = this.WarnUnusedOption.IsChecked;
        this.settings.Save();
    }

    private void ShowDetails_Click(object sender, RoutedEventArgs e)
    {
        this.settings.ShowDetails = this.DetailsOption.IsChecked;
        this.ApplyDetailsVisibility();
        this.settings.Save();
    }

    private void ApplyDetailsVisibility()
    {
        this.DetailsColumn.Width = this.settings.ShowDetails ? new GridLength(Math.Clamp(this.settings.DetailsWidth, 260, 520)) : new GridLength(0);
    }

    private void Splitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var width = Math.Clamp(this.DetailsColumn.ActualWidth - e.HorizontalChange, 260, 520);
        this.DetailsColumn.Width = new GridLength(width);
        this.settings.DetailsWidth = width;
        this.settings.Save();
    }

    private void DriverList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var rows = this.SelectedRows();
        if (rows.Count == 1)
        {
            this.ShowDetails(rows[0]);
        }
        else
        {
            this.ClearDetails();
        }

        this.UpdateActions();
    }

    private void DriverList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement element && element.DataContext is DriverRow row)
        {
            if (!this.DriverList.SelectedItems.Contains(row))
            {
                this.DriverList.SelectedItems.Clear();
                this.DriverList.SelectedItems.Add(row);
            }
        }
    }

    private List<DriverRow> SelectedRows() => this.DriverList.SelectedItems.OfType<DriverRow>().ToList();

    private void ShowDetails(DriverRow row)
    {
        this.DetailEmpty.Visibility = Visibility.Collapsed;
        this.DetailScroll.Visibility = Visibility.Visible;
        this.DetailTags.Children.Clear();
        this.DetailFields.Children.Clear();

        var entry = row.Entry;
        this.DetailTitle.Text = row.Inf;
        this.DetailSubtitle.Text = string.Join(" · ", new[] { row.Provider, row.VersionText, row.DateText }.Where(value => !string.IsNullOrWhiteSpace(value)));

        var insights = new DriverInsights(this.allRows.Select(r => r.Entry), this.snapshot?.DevicesKnown == true);
        if (insights.IsOldVersion(entry))
        {
            this.AddTag(Loc.Get("L.Drivers.Details.OldVersion"), "#FFF1C4");
        }

        if (insights.HasNoDevice(entry))
        {
            this.AddTag(Loc.Get("L.Drivers.Details.NoDevice"), "#E6E6E6");
        }

        if (entry.BootCritical == true)
        {
            this.AddTag(Loc.Get("L.Drivers.Details.BootCritical"), "#FBDEDE");
        }

        if (DriverInsights.IsExtension(entry))
        {
            this.AddTag(Loc.Get("L.Drivers.Details.Extension"), "#DBEAFA");
        }

        var notes = new List<string>();
        var newer = insights.GetNewerVersion(entry);
        if (newer is not null)
        {
            notes.Add(string.Format(Loc.Get("L.Drivers.Details.NewerVersion"), newer.DriverVersion, newer.DriverDate.ToShortDateString()));
        }

        if (entry.HasDeviceAssociation)
        {
            notes.Add(entry.DevicePresent == false ? Loc.Get("L.Drivers.Details.NotPresent") : Loc.Get("L.Drivers.Details.InUse"));
        }
        else if (this.snapshot?.DevicesKnown == true)
        {
            notes.Add(Loc.Get("L.Drivers.Details.NoDeviceNote"));
        }

        this.DetailNotes.Text = string.Join(Environment.NewLine, notes);
        this.DetailNotes.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        this.AddField(Loc.Get("L.Drivers.Details.OemInf"), row.OemInf);
        this.AddField(Loc.Get("L.Drivers.Details.Class"), row.DriverClass);
        this.AddField(Loc.Get("L.Drivers.Details.Size"), row.SizeText);
        this.AddField(Loc.Get("L.Drivers.Details.InstallDate"), row.InstallDateText);
        this.AddField(Loc.Get("L.Drivers.Details.SignedBy"), row.Signer);
        this.AddField(Loc.Get("L.Drivers.Details.DeviceId"), row.DeviceId);
        this.AddField(Loc.Get("L.Drivers.Details.ExtensionId"), row.ExtensionId);
        this.DetailFolderPanel.Visibility = string.IsNullOrWhiteSpace(row.Folder) ? Visibility.Collapsed : Visibility.Visible;
        this.DetailFolderLink.Content = row.Folder;
    }

    private void DetailFolder_Click(object sender, RoutedEventArgs e)
    {
        var row = this.SelectedRows().FirstOrDefault();
        if (row is not null && !string.IsNullOrWhiteSpace(row.Folder))
        {
            Process.Start("explorer.exe", "\"" + row.Folder + "\"");
        }
    }

    private void DeviceProperties_Click(object sender, RoutedEventArgs e)
    {
        var row = this.SelectedRows().FirstOrDefault();
        if (row is not null && !string.IsNullOrWhiteSpace(row.DeviceId))
        {
            Process.Start("rundll32.exe", $"devmgr.dll,DeviceProperties_RunDLL /MachineName \"\" /DeviceID \"{row.DeviceId}\"");
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var row = this.SelectedRows().FirstOrDefault();
        if (row is null || string.IsNullOrWhiteSpace(row.Folder)) return;
        if (string.IsNullOrWhiteSpace(row.Inf))
        {
            Process.Start("explorer.exe", "\"" + row.Folder + "\"");
        }
        else
        {
            Process.Start("explorer.exe", "/select,\"" + System.IO.Path.Combine(row.Folder, row.Inf) + "\"");
        }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var row = this.SelectedRows().FirstOrDefault();
        if (row is null || string.IsNullOrWhiteSpace(row.Folder)) return;
        var package = new DataPackage();
        package.SetText(row.Folder);
        Clipboard.SetContent(package);
        this.ShowStatus(Loc.Get("L.Drivers.Status.Copied"), StatusKind.Success);
    }

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        await this.ShowDialogAsync(Loc.Get("L.Drivers.Menu.About"), "DeepSeekCHAN · Driver Store Explorer (GPL-2.0)");
    }

    private void ClearDetails()
    {
        this.DetailEmpty.Visibility = Visibility.Visible;
        this.DetailScroll.Visibility = Visibility.Collapsed;
        this.DetailTags.Children.Clear();
        this.DetailFields.Children.Clear();
        this.DetailFolderPanel.Visibility = Visibility.Collapsed;
    }

    private void AddTag(string text, string color)
    {
        var value = color.TrimStart('#');
        var brush = new SolidColorBrush(Windows.UI.Color.FromArgb(
            255,
            Convert.ToByte(value[..2], 16),
            Convert.ToByte(value.Substring(2, 2), 16),
            Convert.ToByte(value.Substring(4, 2), 16)));
        var border = new Border
        {
            Background = brush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = new SolidColorBrush(Colors.Black),
            },
        };
        this.DetailTags.Children.Add(border);
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = Loc.Get("L.Common.Confirm"),
            CloseButtonText = Loc.Get("L.Common.Cancel"),
            XamlRoot = this.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowDialogAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = Loc.Get("L.Common.Close"),
            XamlRoot = this.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private void AddField(string label, string? value)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        var valueBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(valueBlock);
        this.DetailFields.Children.Add(grid);
    }

    private void ShowStatus(string message, StatusKind kind)
    {
        this.StatusText.Text = message;
        this.StatusText.Foreground = new SolidColorBrush(kind switch
        {
            StatusKind.Error => Colors.Red,
            StatusKind.Warning => Colors.Orange,
            StatusKind.Success => Colors.Green,
            _ => Colors.White,
        });
    }

    private void ShowError(string message) => this.ShowStatus(message, StatusKind.Error);
}

public enum StatusKind
{
    Normal,
    Success,
    Warning,
    Error,
}