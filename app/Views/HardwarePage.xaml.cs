using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Hardware;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class HardwarePage : Page
{
    private bool _loaded;
    private DispatcherTimer? _sensorTimer;
    private List<GpuInfoProvider.GpuChoice> _gpuChoices = [];
    private ComboBox? _sensorGpu1;
    private ComboBox? _sensorGpu2;
    private ComboBox? _advGpu1;
    private ComboBox? _advGpu2;
    private ComboBox? _advCategory;
    private StackPanel? _sensorHost;
    private StackPanel? _advHost;
    private bool _gpuUiBuilt;
    private readonly Dictionary<string, TextBlock> _sensorValues = new();
    private bool _sensorBusy;

    public HardwarePage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _ = ReloadAsync();
            UpdateDiskTimer();
            if (App.Settings.HardwareTab >= 0 && App.Settings.HardwareTab < Sections.TabItems.Count)
            {
                Sections.SelectedIndex = App.Settings.HardwareTab;
            }
            if (App.Settings.HardwareGpuTab >= 0 && App.Settings.HardwareGpuTab < GpuSections.TabItems.Count)
            {
                GpuSections.SelectedIndex = App.Settings.HardwareGpuTab;
            }
            UpdateSensorTimer();


        };
        Unloaded += (_, _) => StopSensorTimer();
        GpuSections.SelectionChanged += (_, _) =>
        {
            UpdateSensorTimer();
            App.Settings.HardwareGpuTab = GpuSections.SelectedIndex;
            App.Settings.Save();
        };
        Sections.SelectionChanged += (_, _) =>
        {
            UpdateSensorTimer();
            App.Settings.HardwareTab = Sections.SelectedIndex;
            App.Settings.Save();
        };
    }

    private async Task ReloadAsync()
    {
        StatusText.Text = Loc.Get("L.Hardware.Reading");
        try
        {
            var cpu = await Task.Run(CpuInfoProvider.Read);
            DiskInfoProvider.UseFahrenheit = App.Settings.DiskTempType == 1;
            var disks = await Task.Run(DiskInfoProvider.ReadDisks);
            var gpu = await Task.Run(GpuInfoProvider.Read);

            RenderCpuSections(CpuPanel);
            RenderDisks(disks);
            Render(GpuPanel, gpu, "L.Hardware.TabGpu");
            BuildGpuSelectors();
            await RefreshSensorsAsync();
            RenderAdvancedSelection();
            StatusText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            UpdateSensorTimer();
        }
    }

    /// <summary>Sensors 页每秒刷新一次；只在 GPU 页的 Sensors 子页可见时运行。</summary>
    private void UpdateSensorTimer()
    {
        var visible = Sections.SelectedItem == GpuTab &&
                      GpuSections.SelectedIndex == 1 &&
                      _loaded;
        if (!visible)
        {
            StopSensorTimer();
            return;
        }
        if (_sensorTimer is not null) return;
        _sensorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sensorTimer.Tick += async (_, _) => await RefreshSensorsAsync();
        _sensorTimer.Start();
    }

    private void StopSensorTimer()
    {
        if (_sensorTimer is null) return;
        _sensorTimer.Stop();
        _sensorTimer = null;
    }

    private async Task RefreshSensorsAsync()
    {
        if (_sensorBusy) return;
        _sensorBusy = true;
        try
        {
            var selected = SelectedIndices();
            var rows = new List<HardwareItem>();
            foreach (var index in selected)
            {
                var one = index;
                rows.AddRange(await Task.Run(() => GpuInfoProvider.SensorsFor(one)));
            }
            RenderSensors(rows);
        }
        catch
        {
        }
        finally
        {
            _sensorBusy = false;
        }
    }

    private Microsoft.UI.Xaml.DispatcherTimer? _diskTimer;

    /// <summary>按「高级设置」的间隔自动刷新磁盘页；0 表示关闭。</summary>
    private void UpdateDiskTimer()
    {
        _diskTimer?.Stop();
        _diskTimer = null;
        var seconds = App.Settings.DiskRefreshSeconds;
        if (seconds <= 0) return;
        _diskTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _diskTimer.Tick += async (_, _) =>
        {
            try
            {
                await ReloadDiskAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = ex.Message;
            }
        };
        _diskTimer.Start();
    }

    private async void DiskRefresh_Click(object sender, RoutedEventArgs e) => await ReloadDiskAsync();

    private bool _diskBusy;

    private async Task ReloadDiskAsync()
    {
        // 自动刷新间隔很短时，上一轮还没跑完就不要再叠加一轮（否则会对同一块盘并发发 SMART 命令）。
        if (_diskBusy) return;
        _diskBusy = true;
        DiskRefreshButton.IsEnabled = false;
        try
        {
            DiskInfoProvider.UseFahrenheit = App.Settings.DiskTempType == 1;
            var disks = await Task.Run(DiskInfoProvider.ReadDisks);
            RenderDisks(disks);
        }
        catch
        {
        }
        finally
        {
            DiskRefreshButton.IsEnabled = true;
            _diskBusy = false;
        }
    }

    /// <summary>磁盘页：每块盘一张卡片，横向并列；卡片内是硬件信息 + SMART 属性表。</summary>
    private void RenderDisks(List<DiskInfoProvider.DiskDevice> disks)
    {
        DiskPanel.Children.Clear();

        IEnumerable<DiskInfoProvider.DiskDevice> ordered = App.Settings.DiskSortMode switch
        {
            1 => disks.OrderByDescending(disk => disk.CapacityBytes),
            2 => disks.OrderBy(disk => disk.Model, StringComparer.CurrentCultureIgnoreCase),
            _ => disks.OrderBy(disk => disk.Index),
        };
        if (App.Settings.DiskHideNonSmart) ordered = ordered.Where(disk => disk.HasSmart);
        var limit = Math.Clamp(App.Settings.DiskMaxDrives, 1, 9);

        foreach (var disk in ordered.Take(limit))
        {
            DiskPanel.Children.Add(DiskCard(disk));
        }
    }

    /// <summary>一块盘的卡片：标题（型号）+ 硬件信息行 + SMART 表；隐藏 SMART 信息时只留信息卡。</summary>
    private Border DiskCard(DiskInfoProvider.DiskDevice disk)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardBorder"],
            VerticalAlignment = VerticalAlignment.Top,
            MinWidth = 360,
        };
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(disk.Model) ? disk.Path : disk.Model,
            Style = (Style)Application.Current.Resources["SectionTitleText"],
            Margin = new Thickness(0, 0, 0, 4),
        });

        foreach (var item in disk.Items)
        {
            if (item.LabelKey.EndsWith(".Device", StringComparison.Ordinal)) continue;
            var value = item.Value;
            if (App.Settings.DiskHideSerial && item.LabelKey.EndsWith(".Serial", StringComparison.Ordinal)) value = "—";
            stack.Children.Add(Row(item.LabelKey, value, 130));
        }

        if (!App.Settings.DiskHideSmart && disk.Smart.Count > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = Loc.Get("L.Hardware.Disk.SmartTitle"),
                Style = (Style)Application.Current.Resources["SectionTitleText"],
                Margin = new Thickness(0, 10, 0, 4),
            });
            stack.Children.Add(SmartGrid(disk.Smart));
        }

        card.Child = stack;
        return card;
    }

    /// <summary>SMART 属性表：ID / 属性 / 当前 / 最差 / 阈值 / 原始值（与 CrystalDiskInfo 同义）。</summary>
    private static Grid SmartGrid(List<DiskInfoProvider.SmartRow> rows)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 3 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // 列宽自适应内容，属性名不再被截断；整表随横向滚动条自然撑开。
        for (var column = 0; column < 6; column++)
        {
            var definition = new ColumnDefinition { Width = GridLength.Auto };
            definition.MinWidth = column switch { 0 => 34, 1 => 240, 2 => 92, 3 => 56, 4 => 56, _ => 96 };
            grid.ColumnDefinitions.Add(definition);
        }

        string[] headers =
        [
            Loc.Get("L.Hardware.Disk.ColId"),
            Loc.Get("L.Hardware.Disk.ColName"),
            Loc.Get("L.Hardware.Disk.ColValue"),
            Loc.Get("L.Hardware.Disk.ColWorst"),
            Loc.Get("L.Hardware.Disk.ColThreshold"),
            Loc.Get("L.Hardware.Disk.ColRaw"),
        ];
        for (var column = 0; column < headers.Length; column++)
        {
            // 表头与单元格用同一字号与行高，避免“阈值”之类短标题出现高度差；只用前景色区分层次。
            var text = new TextBlock
            {
                Text = headers[column],
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                LineHeight = 20,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x9A, 0xFF, 0xFF, 0xFF)),
            };
            Grid.SetRow(text, 0);
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }

        var rowIndex = 1;
        foreach (var row in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] cells =
            [
                row.Id.ToString("X2"),
                row.Name,
                row.Current,
                row.Worst,
                row.Threshold,
                App.Settings.DiskRawHex && long.TryParse(row.Raw, out var number) ? "0x" + number.ToString("X") : row.Raw,
            ];
            for (var column = 0; column < cells.Length; column++)
            {
                var text = new TextBlock
                {
                    Text = cells[column],
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    LineHeight = 20,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                };
                ToolTipService.SetToolTip(text, cells[column]);
                if (row.Warning && column == 1 && !(App.Settings.DiskSpecialIgnoreC4 && row.Id == 0xC4))
                {
                    text.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                }
                Grid.SetRow(text, rowIndex);
                Grid.SetColumn(text, column);
                grid.Children.Add(text);
            }
            rowIndex++;
        }

        if (rows.Count == 0)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var text = new TextBlock { Text = Loc.Get("L.Hardware.Disk.SmartUnavailable"), Style = (Style)Application.Current.Resources["QuietText"] };
            Grid.SetRow(text, 1);
            Grid.SetColumnSpan(text, 6);
            grid.Children.Add(text);
        }
        return grid;
    }

    private void DiskAdvanced_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();

        var aamApm = new MenuFlyoutSubItem { Text = Loc.Get("L.Hardware.Disk.MenuAamApm") };
        AddAamApmChoice(aamApm, Loc.Get("L.Hardware.Disk.Aam"), () => App.Settings.DiskAam, async value =>
        {
            App.Settings.DiskAam = value;
            App.Settings.Save();
            await Task.Run(() => DiskInfoProvider.SetAam((byte)value));
            StatusText.Text = Loc.Get("L.Hardware.Disk.SpecialUnsupported");
        });
        AddAamApmChoice(aamApm, Loc.Get("L.Hardware.Disk.Apm"), () => App.Settings.DiskApm, async value =>
        {
            App.Settings.DiskApm = value;
            App.Settings.Save();
            await Task.Run(() => DiskInfoProvider.SetApm((byte)value));
        });
        flyout.Items.Add(aamApm);

        AddToggle(flyout, "L.Hardware.Disk.MenuAutoAamApm", () => App.Settings.DiskAutoAamApm, value => App.Settings.DiskAutoAamApm = value);

        var health = new MenuFlyoutSubItem { Text = Loc.Get("L.Hardware.Disk.MenuHealthTemp") };
        AddNumberChoices(health, 40, 80, 5, () => App.Settings.DiskHealthTemp, value => App.Settings.DiskHealthTemp = value);
        flyout.Items.Add(health);

        var alert = new MenuFlyoutSubItem { Text = Loc.Get("L.Hardware.Disk.MenuAlertTemp") };
        AddNumberChoices(alert, 40, 80, 5, () => App.Settings.DiskAlertTemp, value => App.Settings.DiskAlertTemp = value);
        flyout.Items.Add(alert);

        AddValueChoice(flyout, "L.Hardware.Disk.MenuTempType",
            [Loc.Get("L.Hardware.Disk.MenuTempCelsius"), Loc.Get("L.Hardware.Disk.MenuTempFahrenheit")],
            () => App.Settings.DiskTempType, value => App.Settings.DiskTempType = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuAutoDetect", () => App.Settings.DiskAutoDetect, value => App.Settings.DiskAutoDetect = value);
        AddValueChoice(flyout, "L.Hardware.Disk.MenuRaw",
            [Loc.Get("L.Hardware.Disk.MenuRawDec"), Loc.Get("L.Hardware.Disk.MenuRawHex")],
            () => App.Settings.DiskRawHex ? 1 : 0, value => App.Settings.DiskRawHex = value == 1);
        AddValueChoice(flyout, "L.Hardware.Disk.MenuSort",
            [Loc.Get("L.Hardware.Disk.MenuSortLetter"), Loc.Get("L.Hardware.Disk.MenuSortSize"), Loc.Get("L.Hardware.Disk.MenuSortName")],
            () => App.Settings.DiskSortMode, value => App.Settings.DiskSortMode = value);
        AddValueChoice(flyout, "L.Hardware.Disk.MenuMaxDrives",
            ["1", "2", "3", "4", "5", "6", "7", "8", "9"],
            () => Math.Clamp(App.Settings.DiskMaxDrives - 1, 0, 8), value => App.Settings.DiskMaxDrives = value + 1);
        AddToggle(flyout, "L.Hardware.Disk.MenuAdvancedSearch", () => App.Settings.DiskAdvancedSearch, value => App.Settings.DiskAdvancedSearch = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuAtaPassthrough", () => App.Settings.DiskAtaPassThrough, value => App.Settings.DiskAtaPassThrough = value);
        flyout.Items.Add(UsbBridgeSubMenu());
        flyout.Items.Add(CsmiSubMenu());
        AddToggle(flyout, "L.Hardware.Disk.MenuAmdRc2", () => App.Settings.DiskAmdRc2, value => App.Settings.DiskAmdRc2 = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuMegaRaid", () => App.Settings.DiskMegaRaid, value => App.Settings.DiskMegaRaid = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuIntelVroc", () => App.Settings.DiskIntelVroc, value => App.Settings.DiskIntelVroc = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuHideSmart", () => App.Settings.DiskHideSmart, value => App.Settings.DiskHideSmart = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuHideNonSmart", () => App.Settings.DiskHideNonSmart, value => App.Settings.DiskHideNonSmart = value);
        AddToggle(flyout, "L.Hardware.Disk.MenuHideRaid", () => App.Settings.DiskHideRaid, value => App.Settings.DiskHideRaid = value);

        flyout.ShowAt(DiskAdvancedButton);
    }


    /// <summary>USB/IEEE1394 三级菜单：逐个桥接芯片开关注册（对应 CDI 的 SCSI_ATA_TRANSLATION 列表）。</summary>
    private MenuFlyoutSubItem UsbBridgeSubMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = Loc.Get("L.Hardware.Disk.MenuUsb") };
        string[] bridges =
        [
            "SAT", "I-O DATA", "Sunplus", "Logitec", "Prolific", "JMicron", "Cypress",
            "ASMedia ASM1352R", "Realtek RTL9220DP", "JMicron JMS56X", "JMicron JMB39X",
            "JMicron JMS586 (20B)", "JMicron JMS586 (40B)", "JMicron JMS59X", "USB Memory (SAT)",
            "SCSI_NVME_TRANSLATION (JMicron)", "SCSI_NVME_TRANSLATION (ASMedia/Phison)",
            "SCSI_NVME_TRANSLATION (Realtek)",
        ];
        foreach (var bridge in bridges)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = bridge,
                IsChecked = App.Settings.DiskUsbBridges.Count == 0 || App.Settings.DiskUsbBridges.Contains(bridge),
            };
            item.Click += (_, _) =>
            {
                var list = App.Settings.DiskUsbBridges;
                if (list.Count == 0) list.AddRange(bridges);
                if (item.IsChecked) { if (!list.Contains(bridge)) list.Add(bridge); }
                else list.RemoveAll(name => name == bridge);
                App.Settings.Save();
                _ = ReloadDiskAsync();
            };
            sub.Items.Add(item);
        }

        sub.Items.Add(new MenuFlyoutSeparator());
        var enableAll = new MenuFlyoutItem { Text = Loc.Get("L.Hardware.Disk.MenuEnableAll") };
        enableAll.Click += (_, _) =>
        {
            App.Settings.DiskUsbBridges = [];
            App.Settings.Save();
            _ = ReloadDiskAsync();
        };
        sub.Items.Add(enableAll);
        var disableAll = new MenuFlyoutItem { Text = Loc.Get("L.Hardware.Disk.MenuDisableAll") };
        disableAll.Click += (_, _) =>
        {
            App.Settings.DiskUsbBridges = ["(none)"];
            App.Settings.Save();
            _ = ReloadDiskAsync();
        };
        sub.Items.Add(disableAll);
        return sub;
    }

    /// <summary>Intel/AMD RAID (CSMI) 三级菜单：自动检测 / 仅 RAID 卷 / 所有硬盘 / 禁用。</summary>
    private MenuFlyoutSubItem CsmiSubMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = Loc.Get("L.Hardware.Disk.MenuCsmi") };
        string[] keys =
        [
            "L.Hardware.Disk.CsmiAuto",
            "L.Hardware.Disk.CsmiRaidOnly",
            "L.Hardware.Disk.CsmiAll",
            "L.Hardware.Disk.CsmiDisable",
        ];
        for (var index = 0; index < keys.Length; index++)
        {
            var value = index;
            var item = new ToggleMenuFlyoutItem
            {
                Text = Loc.Get(keys[index]),
                IsChecked = App.Settings.DiskCsmiMode == value,
            };
            item.Click += (_, _) =>
            {
                App.Settings.DiskCsmiMode = value;
                App.Settings.Save();
                _ = ReloadDiskAsync();
            };
            sub.Items.Add(item);
        }
        return sub;
    }

    private void DiskSpecial_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        AddToggle(flyout, "L.Hardware.Disk.SpecialSamsung", () => App.Settings.DiskSpecialSamsung, value => App.Settings.DiskSpecialSamsung = value);
        AddToggle(flyout, "L.Hardware.Disk.SpecialIe8", () => App.Settings.DiskSpecialIe8, value => App.Settings.DiskSpecialIe8 = value);
        AddToggle(flyout, "L.Hardware.Disk.SpecialIgnoreC4", () => App.Settings.DiskSpecialIgnoreC4, value => App.Settings.DiskSpecialIgnoreC4 = value);
        flyout.ShowAt(DiskSpecialButton);
    }

    private void AddToggle(MenuFlyout flyout, string key, Func<bool> read, Action<bool> write)
    {
        var item = new ToggleMenuFlyoutItem { Text = Loc.Get(key), IsChecked = read() };
        item.Click += (_, _) =>
        {
            write(item.IsChecked);
            App.Settings.Save();
            _ = ReloadDiskAsync();
        };
        flyout.Items.Add(item);
    }

    private void AddValueChoice(MenuFlyout flyout, string key, string[] labels, Func<int> read, Action<int> write)
    {
        var sub = new MenuFlyoutSubItem { Text = Loc.Get(key) };
        FillChoices(sub, labels, read, write);
        flyout.Items.Add(sub);
    }

    private void AddNumberChoices(MenuFlyoutSubItem sub, int from, int to, int step, Func<int> read, Action<int> write)
    {
        var values = new List<string>();
        for (var value = from; value <= to; value += step) values.Add(value.ToString());
        FillChoices(sub, [.. values], read, write);
    }

    private void FillChoices(MenuFlyoutSubItem sub, string[] labels, Func<int> read, Action<int> write)
    {
        var current = read();
        var items = new List<ToggleMenuFlyoutItem>();
        for (var index = 0; index < labels.Length; index++)
        {
            var captured = index;
            var item = new ToggleMenuFlyoutItem { Text = labels[index], IsChecked = index == current };
            item.Click += (_, _) =>
            {
                foreach (var other in items) other.IsChecked = other == item;
                write(captured);
                App.Settings.Save();
                _ = ReloadDiskAsync();
            };
            items.Add(item);
            sub.Items.Add(item);
        }
    }

    private void AddAamApmChoice(MenuFlyoutSubItem sub, string label, Func<int> read, Func<int, Task> apply)
    {
        var values = new[] { 0, 128, 254 };
        var current = Array.IndexOf(values, read());
        var items = new List<ToggleMenuFlyoutItem>();
        for (var index = 0; index < values.Length; index++)
        {
            var captured = index;
            var item = new ToggleMenuFlyoutItem
            {
                Text = label + "：" + (values[index] == 0 ? Loc.Get("L.Hardware.Disk.Off") : values[index].ToString()),
                IsChecked = index == current,
            };
            item.Click += async (_, _) =>
            {
                foreach (var other in items) other.IsChecked = other == item;
                await apply(values[captured]);
            };
            items.Add(item);
            sub.Items.Add(item);
        }
    }


    private static StackPanel Labeled(string label, FrameworkElement control)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["QuietText"] });
        panel.Children.Add(control);
        return panel;
    }

    /// <summary>
    /// 高级页的普通行；扩展列表单独渲染成「名称 / 版本」表格，标题里带数量。
    /// </summary>
    private static void RenderAdvancedRows(StackPanel stack, List<HardwareItem> items)
    {
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!item.LabelKey.StartsWith("H:", StringComparison.Ordinal))
            {
                stack.Children.Add(Row(item.LabelKey, item.Value, 150));
                continue;
            }

            if (item.LabelKey == "H:L.Hardware.Adv.VkSectionMemory")
            {
                var rows = new List<string[]>();
                while (index + 1 + rows.Count < items.Count && items[index + 1 + rows.Count].LabelKey == "L.Hardware.Adv.VkHeapRow")
                {
                    rows.Add(items[index + 1 + rows.Count].Value.Split('\t'));
                }

                AddTable(stack, Loc.Get(item.LabelKey[2..]),
                    [Loc.Get("L.Hardware.Adv.VkHeap"), Loc.Get("L.Hardware.Adv.VkHeapSize"), Loc.Get("L.Hardware.Adv.VkHeapFlags")],
                    rows, [false, false, true]);
                index += rows.Count;
                continue;
            }

            if (item.LabelKey == "H:L.Hardware.Adv.VkSectionQueues")
            {
                var rows = new List<string[]>();
                while (index + 1 + rows.Count < items.Count && items[index + 1 + rows.Count].LabelKey == "L.Hardware.Adv.VkQueueRow")
                {
                    rows.Add(items[index + 1 + rows.Count].Value.Split('\t'));
                }

                AddTable(stack, Loc.Get(item.LabelKey[2..]),
                    [Loc.Get("L.Hardware.Adv.VkQueueFamily"), Loc.Get("L.Hardware.Adv.VkQueueCaps"),
                     Loc.Get("L.Hardware.Adv.VkQueueCountLabel"), Loc.Get("L.Hardware.Adv.VkQueueTimestamp"),
                     Loc.Get("L.Hardware.Adv.VkQueueGranularity")],
                    rows, [false, true, false, false, false]);
                index += rows.Count;
                continue;
            }

            if (item.LabelKey is "H:L.Hardware.Adv.VkSectionInstanceExtensions" or "H:L.Hardware.Adv.VkSectionDeviceExtensions")
            {
                var count = 0;
                while (index + 1 + count < items.Count && items[index + 1 + count].LabelKey == "L.Hardware.Adv.VkExtensionRow")
                {
                    count++;
                }

                stack.Children.Add(new TextBlock
                {
                    Text = Loc.Get(item.LabelKey[2..]) + " (" + count + ")",
                    Style = (Style)Application.Current.Resources["SectionTitleText"],
                    Margin = new Thickness(0, 10, 0, 2),
                });

                var table = new Grid { ColumnSpacing = 24, Margin = new Thickness(0, 2, 0, 0) };
                table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (var row = 0; row <= count; row++)
                {
                    table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                }

                AddExtensionCell(table, Loc.Get("L.Hardware.Adv.VkExtension"), 0, 0, true);
                AddExtensionCell(table, Loc.Get("L.Hardware.Adv.VkVersion"), 0, 1, true, true);
                for (var row = 0; row < count; row++)
                {
                    var parts = items[index + 1 + row].Value.Split('\t');
                    AddExtensionCell(table, parts[0], row + 1, 0, false);
                    AddExtensionCell(table, parts.Length > 1 ? parts[1] : string.Empty, row + 1, 1, false, true);
                }

                stack.Children.Add(table);
                index += count;
                continue;
            }

            stack.Children.Add(new TextBlock
            {
                Text = Loc.Get(item.LabelKey[2..]),
                Style = (Style)Application.Current.Resources["SectionTitleText"],
                Margin = new Thickness(0, 10, 0, 2),
            });
        }
    }

    /// <summary>通用小表格：标题 + 表头 + 若干行；stretch 为真的列占用剩余宽度。</summary>
    private static void AddTable(StackPanel stack, string title, string[] headers, List<string[]> rows, bool[] stretch)
    {
        stack.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["SectionTitleText"],
            Margin = new Thickness(0, 10, 0, 2),
        });

        var table = new Grid { ColumnSpacing = 24, Margin = new Thickness(0, 2, 0, 0) };
        for (var column = 0; column < headers.Length; column++)
        {
            table.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = stretch[column] ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });
        }

        for (var row = 0; row <= rows.Count; row++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var column = 0; column < headers.Length; column++)
        {
            AddExtensionCell(table, headers[column], 0, column, true);
        }

        for (var row = 0; row < rows.Count; row++)
        {
            for (var column = 0; column < headers.Length; column++)
            {
                AddExtensionCell(table, column < rows[row].Length ? rows[row][column] : string.Empty, row + 1, column, false);
            }
        }

        stack.Children.Add(table);
    }

    private static void AddExtensionCell(Grid table, string text, int row, int column, bool header, bool rightAlign = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 1, 0, 1),
        };
        if (header)
        {
            cell.Style = (Style)Application.Current.Resources["QuietText"];
        }
        if (rightAlign)
        {
            cell.HorizontalAlignment = HorizontalAlignment.Right;
        }
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, column);
        table.Children.Add(cell);
    }

    /// <summary>处理器 / 主板 单独一行；内存与 SPD 插槽并排放，避免大片空白。</summary>
    private static void RenderCpuSections(StackPanel panel)
    {
        panel.Children.Clear();
        var rows = CpuDetailProvider.Read();
        var sections = rows.Select(row => row.Section).Distinct().ToList();

        foreach (var section in sections.Where(name => name is "Cpu" or "Board"))
        {
            panel.Children.Add(CpuSectionCard(rows, section, double.NaN));
        }

        var memory = sections.FirstOrDefault(name => name == "Memory");
        var spd = sections.Where(name => name.StartsWith("Spd", StringComparison.Ordinal)).ToList();
        if (memory is not null || spd.Count > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            if (memory is not null) row.Children.Add(CpuSectionCard(rows, memory, 430));
            foreach (var section in spd) row.Children.Add(CpuSectionCard(rows, section, 300));
            panel.Children.Add(row);
        }
    }

    /// <summary>SPD 段标题带插槽号，其余用固定键。</summary>
    private static string CpuSectionTitle(string section)
    {
        if (section.StartsWith("Spd", StringComparison.Ordinal) && int.TryParse(section[3..], out var slot))
        {
            return string.Format(Loc.Get("L.Hardware.CpuDetail.SpdSlotTitle"), slot);
        }
        return Loc.Get("L.Hardware.CpuDetail.Sec" + section);
    }

    private static Border CpuSectionCard(List<CpuDetailProvider.Row> rows, string section, double minWidth)
    {
        var card = new Border { Style = (Style)Application.Current.Resources["CardBorder"] };
        if (!double.IsNaN(minWidth)) card.MinWidth = minWidth;
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = CpuSectionTitle(section),
            Style = (Style)Application.Current.Resources["SectionTitleText"],
            Margin = new Thickness(0, 0, 0, 4),
        });
        foreach (var item in rows.Where(row => row.Section == section)) stack.Children.Add(Row(item.LabelKey, item.Value, 150));
        card.Child = stack;
        return card;
    }

    private static void Render(StackPanel panel, List<HardwareItem> items, string fallbackTitleKey)
    {
        panel.Children.Clear();
        foreach (var group in items.GroupBy(item => item.Group))
        {
            var card = new Border { Style = (Style)Application.Current.Resources["CardBorder"] };
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(new TextBlock
            {
                Text = CardTitle(group.Key, group.ToList(), fallbackTitleKey),
                Style = (Style)Application.Current.Resources["SectionTitleText"],
                Margin = new Thickness(0, 0, 0, 4),
            });

            foreach (var item in group)
            {
                if (item.LabelKey.EndsWith(".Device", StringComparison.Ordinal)) continue;
                stack.Children.Add(Row(item.LabelKey, item.Value));
            }

            card.Child = stack;
            panel.Children.Add(card);
        }
    }


    // ===== GPU 传感器页 / 高级页：最多同时选两块显卡 =====

    private void BuildGpuSelectors()
    {
        var savedCategory = App.Settings.HardwareAdvCategory;
        _gpuChoices = GpuInfoProvider.EnumerateChoices();
        var names = new List<string> { Loc.Get("L.Hardware.Gpu.NoneOption") };
        names.AddRange(_gpuChoices.Select(choice => choice.Name));

        if (!_gpuUiBuilt)
        {
            _gpuUiBuilt = true;

            GpuSensorPanel.Children.Clear();
            var sensorHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            sensorHeader.Children.Add(HeaderLabel("L.Hardware.Gpu.SelectGpu"));
            _sensorGpu1 = MakeGpuBox(false, () => _ = RefreshSensorsAsync());
            _sensorGpu2 = MakeGpuBox(true, () => _ = RefreshSensorsAsync());
            sensorHeader.Children.Add(_sensorGpu1);
            sensorHeader.Children.Add(_sensorGpu2);
            _sensorHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            GpuSensorPanel.Children.Add(sensorHeader);
            GpuSensorPanel.Children.Add(WrapHorizontal(_sensorHost));

            GpuAdvancedPanel.Children.Clear();
            var advHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            advHeader.Children.Add(HeaderLabel("L.Hardware.Gpu.SelectGpu"));
            _advGpu1 = MakeGpuBox(false, RenderAdvancedSelection);
            _advGpu2 = MakeGpuBox(true, RenderAdvancedSelection);
            advHeader.Children.Add(_advGpu1);
            advHeader.Children.Add(_advGpu2);
            advHeader.Children.Add(HeaderLabel("L.Hardware.Adv.Category"));
            _advCategory = new ComboBox { MinWidth = 240, VerticalAlignment = VerticalAlignment.Center };
            _advCategory.SelectionChanged += (_, _) => RenderAdvancedSelection();
            advHeader.Children.Add(_advCategory);
            _advHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            GpuAdvancedPanel.Children.Add(advHeader);
            GpuAdvancedPanel.Children.Add(WrapHorizontal(_advHost));
        }

        FillGpuBox(_sensorGpu1, names, false);
        FillGpuBox(_sensorGpu2, names, true);
        FillGpuBox(_advGpu1, names, false);
        FillGpuBox(_advGpu2, names, true);

        if (_advCategory is not null)
        {
            _advCategory.Items.Clear();
            foreach (var category in GpuInfoProvider.CategoriesFor())
            {
                _advCategory.Items.Add(new ComboBoxItem { Content = Loc.Get("L.Hardware." + category), Tag = category });
            }
            if (_advCategory.SelectedIndex < 0)
            {
                var savedIndex = 0;
                for (var index = 0; index < _advCategory.Items.Count; index++)
                {
                    if ((_advCategory.Items[index] as ComboBoxItem)?.Tag as string == savedCategory)
                    {
                        savedIndex = index;
                        break;
                    }
                }
                _advCategory.SelectedIndex = savedIndex;
            }
        }
    }

    private TextBlock HeaderLabel(string key) => new()
    {
        Text = Loc.Get(key),
        Style = (Style)Application.Current.Resources["QuietText"],
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 4, 0),
    };

    private ComboBox MakeGpuBox(bool allowNone, Action changed)
    {
        var box = new ComboBox { MinWidth = 240, VerticalAlignment = VerticalAlignment.Center, Tag = allowNone };
        box.SelectionChanged += (_, _) => changed();
        return box;
    }

    private void FillGpuBox(ComboBox? box, List<string> names, bool allowNone)
    {
        if (box is null) return;
        var previous = box.SelectedIndex;
        box.Items.Clear();
        if (allowNone) box.Items.Add(new ComboBoxItem { Content = Loc.Get("L.Hardware.Gpu.NoneOption"), Tag = -1 });
        foreach (var choice in _gpuChoices)
        {
            box.Items.Add(new ComboBoxItem { Content = choice.Name, Tag = choice.Index });
        }
        if (box.Items.Count == 0) return;
        // 第二块卡：默认“无”，但如果机器确实有两块及以上显卡，默认并排显示第二块。
        var fallback = allowNone && _gpuChoices.Count >= 2 ? 2 : 0;
        box.SelectedIndex = previous >= 0 && previous < box.Items.Count ? previous : fallback;
    }

    private int BoxIndex(ComboBox? box)
    {
        if (box?.SelectedItem is ComboBoxItem item && item.Tag is int index) return index;
        return -1;
    }

    private List<int> SelectedIndices()
    {
        var list = new List<int>();
        foreach (var index in new[] { BoxIndex(_sensorGpu1), BoxIndex(_sensorGpu2) })
        {
            if (index >= 0 && !list.Contains(index)) list.Add(index);
        }
        return list;
    }

    private static ScrollViewer WrapHorizontal(UIElement content) => new()
    {
        Content = content,
        HorizontalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    /// <summary>DXVA 表格：列与 GPU-Z 一致，行按解码配置排列。</summary>
    private static Grid DxvaTable(List<HardwareItem> items)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        for (var column = 0; column < 8; column++)
        {
            var definition = new ColumnDefinition { Width = GridLength.Auto };
            if (column == 0) definition.MinWidth = 260;
            if (column == 1) definition.MinWidth = 300;
            grid.ColumnDefinitions.Add(definition);
        }

        string[] headers =
        [
            Loc.Get("L.Hardware.Adv.DxvaDecoder"),
            Loc.Get("L.Hardware.Adv.DxvaUuid"),
            Loc.Get("L.Hardware.Adv.DxvaSupported"),
            "480p", "720p", "1080p", "4K", "8K",
        ];
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var column = 0; column < headers.Length; column++)
        {
            var text = new TextBlock
            {
                Text = headers[column],
                Style = (Style)Application.Current.Resources["QuietText"],
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                LineHeight = 20,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Margin = new Thickness(0, 0, 16, 4),
                Padding = new Thickness(0),
            };
            Grid.SetRow(text, 0);
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }

        var rowIndex = 1;
        foreach (var item in items.Where(item => item.LabelKey == "L.Hardware.Adv.DecoderRow"))
        {
            var cells = item.Value.Split('\t');
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < cells.Length && column < 8; column++)
            {
                // 第 2 列起是布尔值：1/0 渲染成本地化的「是/否」，「否」标红（与 CDI 的处理一致）。
                var isBoolean = column >= 2;
                var isFalse = isBoolean && cells[column] == "0";
                var text = new TextBlock
                {
                    Text = isBoolean ? Loc.Get(isFalse ? "L.Common.No" : "L.Common.Yes") : cells[column],
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    LineHeight = 20,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    Margin = new Thickness(0, 0, 16, 2),
                };
                // 注意：Foreground 赋 null 会变成“无画刷”直接渲染成透明，所以只在“否”时显式设置。
                if (isFalse)
                {
                    text.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 236, 72, 72));
                }
                Grid.SetRow(text, rowIndex);
                Grid.SetColumn(text, column);
                grid.Children.Add(text);
            }
            rowIndex++;
        }
        return grid;
    }

    private void RenderAdvancedSelection()
    {
        if (_advHost is null) return;
        _advHost.Children.Clear();
        // 选项切换期间 SelectedItem 会短暂为 null，此时不能回写设置，否则会把已保存的分类冲掉。
        if ((_advCategory?.SelectedItem as ComboBoxItem)?.Tag is not string category)
        {
            return;
        }
        App.Settings.HardwareAdvCategory = category;
        var indices = new List<int>();
        foreach (var index in new[] { BoxIndex(_advGpu1), BoxIndex(_advGpu2) })
        {
            if (index >= 0 && !indices.Contains(index)) indices.Add(index);
        }

        foreach (var index in indices)
        {
            // Intel 显卡暂不支持高级信息：直接给提示卡，不显示一堆“—”。
            if (GpuInfoProvider.IsIntel(index))
            {
                var intelHint = new Border { Style = (Style)Application.Current.Resources["CardBorder"], MinWidth = 320 };
                var intelStack = new StackPanel { Spacing = 6 };
                intelStack.Children.Add(new TextBlock
                {
                    Text = GpuInfoProvider.EnumerateChoices().FirstOrDefault(choice => choice.Index == index)?.Name ?? "—",
                    Style = (Style)Application.Current.Resources["SectionTitleText"],
                    Margin = new Thickness(0, 0, 0, 4),
                });
                intelStack.Children.Add(Row("L.Hardware.Adv.Unverified", Loc.Get("L.Hardware.Adv.IntelUnsupported"), 150));
                intelHint.Child = intelStack;
                _advHost.Children.Add(intelHint);
                continue;
            }

            // CUDA / DLSS 只适用于 NVIDIA；AMD 卡选中这两项时给出明确提示而不是空白卡片。
            if (category is "AdvCuda" or "AdvDlss" && !GpuInfoProvider.IsNvidia(index))
            {
                var hint = new Border { Style = (Style)Application.Current.Resources["CardBorder"], MinWidth = 320 };
                var hintStack = new StackPanel { Spacing = 6 };
                hintStack.Children.Add(new TextBlock
                {
                    Text = GpuInfoProvider.EnumerateChoices().FirstOrDefault(choice => choice.Index == index)?.Name ?? "—",
                    Style = (Style)Application.Current.Resources["SectionTitleText"],
                    Margin = new Thickness(0, 0, 0, 4),
                });
                hintStack.Children.Add(Row("L.Hardware.Adv.Unverified", Loc.Get("L.Hardware.Adv.NotNvidia"), 150));
                hint.Child = hintStack;
                _advHost.Children.Add(hint);
                continue;
            }
            var items = GpuInfoProvider.AdvancedFor(index, category);
            var card = new Border { Style = (Style)Application.Current.Resources["CardBorder"], MinWidth = 520 };
            var stack = new StackPanel { Spacing = 6 };
            var title = GpuInfoProvider.EnumerateChoices().FirstOrDefault(choice => choice.Index == index)?.Name
                        ?? Loc.Get("L.Hardware." + category);
            stack.Children.Add(new TextBlock
            {
                Text = title,
                Style = (Style)Application.Current.Resources["SectionTitleText"],
                Margin = new Thickness(0, 0, 0, 4),
            });
            if (category == "AdvDxva" && items.Any(item => item.LabelKey == "L.Hardware.Adv.DecoderRow"))
            {
                // DXVA 用表格：解码器 / UUID / 受支持 / 五种分辨率。
                foreach (var item in items.Where(item => item.LabelKey == "L.Hardware.Adv.DxvaState"))
                {
                    stack.Children.Add(Row(item.LabelKey, item.Value, 150));
                }
                stack.Children.Add(DxvaTable(items));
            }
            else
            {
                RenderAdvancedRows(stack, items);
            }
            card.Child = stack;
            _advHost.Children.Add(card);
        }

        if (indices.Count == 0)
        {
            _advHost.Children.Add(MessageCard(Loc.Get("L.Hardware.Gpu.NoneOption")));
        }
    }

    /// <summary>
    /// Sensors 页：结构只在标签集合变化时重建，数值原地更新，避免每秒闪烁与滚动位置丢失。
    /// </summary>
    private void RenderSensors(List<HardwareItem> items)
    {
        var host = _sensorHost;
        if (host is null)
        {
            return;
        }

        if (items.Count == 0)
        {
            host.Children.Clear();
            _sensorValues.Clear();
            host.Children.Add(MessageCard(Loc.Get("L.Hardware.Gpu.NoSensor")));
            return;
        }

        var signature = string.Join("|", items.Select(item => item.Group + "/" + item.LabelKey));
        if (host.Tag as string != signature)
        {
            host.Children.Clear();
            _sensorValues.Clear();
            foreach (var group in items.GroupBy(item => item.Group))
            {
                var card = new Border { Style = (Style)Application.Current.Resources["CardBorder"] };
                var stack = new StackPanel { Spacing = 6 };
                stack.Children.Add(new TextBlock
                {
                    Text = CardTitle(group.Key, group.ToList(), "L.Hardware.Gpu.TabSensors"),
                    Style = (Style)Application.Current.Resources["SectionTitleText"],
                    Margin = new Thickness(0, 0, 0, 4),
                });
                foreach (var item in group)
                {
                    var (row, value) = RowWithValue(item.LabelKey);
                    stack.Children.Add(row);
                    _sensorValues[item.Group + "/" + item.LabelKey] = value;
                }
                card.Child = stack;
                host.Children.Add(card);
            }
            host.Tag = signature;
        }

        foreach (var item in items)
        {
            if (_sensorValues.TryGetValue(item.Group + "/" + item.LabelKey, out var value))
            {
                value.Text = item.Value;
            }
        }
    }

    private static Border MessageCard(string text)
    {
        var card = new Border { Style = (Style)Application.Current.Resources["CardBorder"] };
        card.Child = new TextBlock { Text = text, Style = (Style)Application.Current.Resources["QuietText"] };
        return card;
    }

    private static Grid Row(string labelKey, string value, double labelWidth = 190)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = new TextBlock
        {
            Text = Loc.Get(labelKey),
            Style = (Style)Application.Current.Resources["QuietText"],
            // 条目名长短不一，允许换行，避免被截断。
            TextWrapping = TextWrapping.Wrap,
        };
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1);
        row.Children.Add(label);
        row.Children.Add(text);
        return row;
    }

    private static (Grid Row, TextBlock Value) RowWithValue(string labelKey)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = new TextBlock
        {
            Text = Loc.Get(labelKey),
            Style = (Style)Application.Current.Resources["QuietText"],
            TextWrapping = TextWrapping.Wrap,
        };
        var text = new TextBlock { Text = "—", TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1);
        row.Children.Add(label);
        row.Children.Add(text);
        return (row, text);
    }

    private static string CardTitle(string group, List<HardwareItem> items, string fallbackTitleKey)
    {
        // 高级页的分节卡片用分节名作标题（常规 / VBIOS / 图形 API / PMLog 原始表）。
        if (group.StartsWith("Adv", StringComparison.Ordinal)) return Loc.Get("L.Hardware.Gpu." + group);
        var title = items.FirstOrDefault(item =>
            item.LabelKey.EndsWith(".Name", StringComparison.Ordinal) ||
            item.LabelKey.EndsWith(".Model", StringComparison.Ordinal) ||
            item.LabelKey.EndsWith(".Adapter", StringComparison.Ordinal))?.Value;
        if (string.IsNullOrWhiteSpace(title) || title == "—")
        {
            title = items.FirstOrDefault(item => item.LabelKey.EndsWith(".Device", StringComparison.Ordinal))?.Value;
        }
        if (string.IsNullOrWhiteSpace(title) || title == "—") title = Loc.Get(fallbackTitleKey);
        return title;
    }
}