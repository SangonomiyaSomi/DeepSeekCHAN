using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Defrag;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DeepSeekCHAN.Views;

public sealed partial class DefragPage : Page
{
    private sealed record MethodChoice(DefragMethodInfo Info, string Label);
    private readonly ObservableCollection<DefragVolumeRow> _volumes = new();
    private CancellationTokenSource? _cts;
    private Microsoft.UI.Xaml.DispatcherTimer? _liveTimer;
    private Microsoft.UI.Dispatching.DispatcherQueue? _queue;
    private bool _busy;
    private bool _loaded;

    public DefragPage()
    {
        InitializeComponent();
        VolumesList.ItemsSource = _volumes;
        Loaded += Page_Loaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        AdminBar.IsOpen = !AdminHelper.IsAdministrator;
        BuildEngines();
        ReloadVolumes();
        StatusText.Text = Loc.Get("L.Defrag.Ready");
    }

    private sealed record EngineChoice(DefragProgram Engine, string Label);

    private void BuildEngines()
    {
        // O&O 引擎依赖随包的命令行/代理文件；缺失时（例如开源仓库不带这些版权文件）不显示该选项。
        var saved = (DefragProgram)Math.Clamp(App.Settings.DefragEngine, 0, 2);
        var choices = new List<EngineChoice>
        {
            new(DefragProgram.Windows, Loc.Get("L.Defrag.EngineWindows")),
        };
        if (OodDefragBridge.IsAvailable)
        {
            choices.Add(new(DefragProgram.OoDefrag, Loc.Get("L.Defrag.EngineOoDefrag")));
        }
        choices.Add(new(DefragProgram.Dsh, Loc.Get("L.Defrag.EngineDsh")));
        EngineBox.ItemsSource = choices;
        var index = choices.FindIndex(choice => choice.Engine == saved);
        EngineBox.SelectedIndex = index < 0 ? 0 : index;
        BuildMethods();
    }

    private DefragProgram SelectedEngine => (EngineBox.SelectedItem as EngineChoice)?.Engine ?? DefragProgram.Windows;

    private void Engine_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EngineBox.SelectedIndex < 0) return;
        App.Settings.DefragEngine = (int)SelectedEngine;
        AppSettingsSave();
        BuildMethods();
    }

    private static void AppSettingsSave()
    {
        try { App.Settings.Save(); } catch { }
    }

    private void BuildMethods()
    {
        var choices = new List<MethodChoice>();
        foreach (var info in DefragService.MethodsFor(SelectedEngine))
            choices.Add(new MethodChoice(info, Loc.Get(info.LabelKey)));
        MethodBox.ItemsSource = choices;
        MethodBox.SelectedIndex = choices.Count > 0 ? 0 : -1;
        MethodBox.IsEnabled = choices.Count > 0 && !_busy;
        UpdateMethodHint();
        UpdateButtons();
    }

    private void ReloadVolumes()
    {
        var selected = SelectedVolume?.Drive;
        _volumes.Clear();
        foreach (var row in DefragService.LoadVolumes()) _volumes.Add(row);
        if (_volumes.Count == 0)
        {
            StatusText.Text = Loc.Get("L.Defrag.NoVolumes");
            SetBusy(false);
            return;
        }
        VolumesList.SelectedItem = _volumes.FirstOrDefault(v => v.Drive == selected) ?? _volumes[0];
        SetBusy(false);
    }

    private DefragVolumeRow? SelectedVolume => VolumesList.SelectedItem as DefragVolumeRow;

    private MethodChoice? SelectedMethod => MethodBox.SelectedItem as MethodChoice;

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        LogBox.Text = "";
        ClusterCanvas.Children.Clear();
        ClusterSummaryText.Text = "";
        ReloadVolumes();
        StatusText.Text = Loc.Get("L.Defrag.Refreshed");
    }

    private void Method_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMethodHint();

    private void UpdateMethodHint()
    {
        if (MethodHint is null) return;
        var method = SelectedMethod;
        if (method is null) { MethodHint.Text = ""; return; }
        MethodHint.Text = Loc.Get(method.Info.HintKey);
    }

    private void VolumesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = SelectedVolume;
        if (row is not null) StatusText.Text = $"{row.Drive} · {row.FileSystem} · {row.FreeText}";
        UpdateButtons();
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedVolume;
        if (row is null || _busy) return;
        _busy = true;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        Progress.IsIndeterminate = true;
        StatusText.Text = Loc.Get("L.Defrag.Analyzing");
        row.Action = Loc.Get("L.Defrag.AnalyzingShort");
        row.Status = Loc.Get("L.Defrag.AnalyzingShort");
        AppendLog(string.Format(Loc.Get("L.Defrag.AnalyzeStarted"), row.Drive));
        try
        {
            var result = await DefragService.AnalyzeAsync(row, new Progress<DefragProgress>(SetProgress), _cts.Token);
            if (result.Map is not null) DrawClusterMap(result.Map);
            if (!string.IsNullOrWhiteSpace(result.Log)) AppendLog(result.Log);
            if (result.Stats is not null)
            {
                row.Action = Loc.Get("L.Defrag.Ready");
                row.Status = Loc.Get("L.Defrag.Analyzed");
                row.CurrentFile = "—";
                row.Remaining = "—";
                AppendLog(string.Format(Loc.Get("L.Defrag.AnalyzedLog"), row.TotalFiles, row.FragmentedFiles, row.Fragmentation));
            }
            StatusText.Text = Loc.Get("L.Defrag.AnalyzeDone");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.Get("L.Defrag.Cancelled");
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            AppendLog(ex.Message);
            row.Action = Loc.Get("L.Defrag.Ready");
            row.Status = Loc.Get("L.Defrag.Failed");
        }
        finally
        {
            _busy = false;
            _cts?.Dispose();
            _cts = null;
            Progress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedVolume;
        var method = SelectedMethod;
        if (row is null || method is null || _busy) return;
        _busy = true;
        _cts = new CancellationTokenSource();
        // 在 UI 线程取一次队列并缓存；后台线程访问 Page.DispatcherQueue 会抛 0x8001010E。
        _queue ??= DispatcherQueue;
        var dispatcher = _queue;
        SetBusy(true);
        PauseButton.IsEnabled = true;
        StopButton.IsEnabled = true;
        PauseButton.Content = Loc.Get("L.Defrag.Pause");
        StartLiveMap(row.Drive);
        row.Action = Loc.Get("L.Defrag.Running");
        row.Status = Loc.Get("L.Defrag.Running");
        Progress.IsIndeterminate = true;
        StatusText.Text = Loc.Get("L.Defrag.Running");
        AppendLog(string.Format(Loc.Get("L.Defrag.Started"), method.Label, row.Drive));
        try
        {
            await DefragService.RunAsync(row, SelectedEngine, method.Info,
                new Progress<DefragProgress>(SetProgress),
                // 引擎在后台线程写日志；用提前捕获的 DispatcherQueue 切回 UI 线程。
                line => dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        AppendLog(line);
                        if (ExtractPath(line) is { } path)
                        {
                            row.CurrentFile = path;
                            StatusText.Text = path;
                        }
                    }
                    catch
                    {
                        // 日志/状态更新失败不影响正在运行的引擎。
                    }
                }), _cts.Token);
            row.Action = Loc.Get("L.Defrag.Ready");
            row.Status = Loc.Get("L.Defrag.Completed");
            StatusText.Text = Loc.Get("L.Defrag.Completed");
            AppendLog(Loc.Get("L.Defrag.Completed"));
            await RefreshStatsQuietAsync(row);
        }
        catch (OperationCanceledException)
        {
            row.Action = Loc.Get("L.Defrag.Ready");
            row.Status = Loc.Get("L.Defrag.Stopped");
            StatusText.Text = Loc.Get("L.Defrag.Stopped");
            AppendLog(Loc.Get("L.Defrag.Stopped"));
        }
        catch (Exception ex)
        {
            row.Action = Loc.Get("L.Defrag.Ready");
            row.Status = Loc.Get("L.Defrag.Failed");
            StatusText.Text = ex.Message;
            AppendLog(ex.Message);
            // 把完整堆栈也写进日志，便于定位是哪个回调跨了线程。
            AppendLog(ex.ToString());
        }
        finally
        {
            _busy = false;
            StopLiveMap();
            _cts?.Dispose();
            _cts = null;
            Progress.IsIndeterminate = false;
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    /// <summary>整理过程中每 1.5 秒按引擎的实时位图重画一次簇图。</summary>
    /// <summary>从 O&amp;O / defrag.exe 的日志里识别当前文件路径（形如 C:\Windows\System32\x.dll）。</summary>
    private static string? ExtractPath(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > 300) return null;
        if (line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) return null;
        if (line.StartsWith("O&O ", StringComparison.OrdinalIgnoreCase)) return null;
        if (!line.Contains(":\\", StringComparison.Ordinal) && !line.Contains(":/", StringComparison.Ordinal)) return null;
        return line.Trim();
    }

    private void StartLiveMap(string drive)
    {
        _liveDrive = drive;
        _liveTimer ??= new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _liveTimer.Tick -= LiveTimer_Tick;
        _liveTimer.Tick += LiveTimer_Tick;
        _liveTimer.Start();
    }

    private void StopLiveMap() => _liveTimer?.Stop();

    private string? _liveDrive;

    private void LiveTimer_Tick(object? sender, object e)
    {
        if (!DefragService.IsRunning) return;
        // 自研引擎有内存位图；Windows / O&O 引擎改为读卷位图（只画已用/空闲/混合）。
        var map = DefragService.TryGetLiveMap() ?? DefragService.TryGetBitmapMap(_liveDrive ?? SelectedVolume?.Drive ?? string.Empty);
        if (map is not null) DrawClusterMap(map);
    }

    private async Task RefreshStatsQuietAsync(DefragVolumeRow row)
    {
        try
        {
            // 只重建簇图；卷容量/可用空间在刷新按钮里处理，避免整理完再跑一次 WMI 分析。
            var map = await DefragService.BuildMapAsync(row.Drive, null, CancellationToken.None);
            if (map is not null) DrawClusterMap(map);
        }
        catch { }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (!DefragService.IsRunning) return;
        if (DefragService.IsPaused)
        {
            if (DefragService.Resume()) PauseButton.Content = Loc.Get("L.Defrag.Pause");
        }
        else
        {
            if (DefragService.Pause()) PauseButton.Content = Loc.Get("L.Defrag.Resume");
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        DefragService.Stop();
        StatusText.Text = Loc.Get("L.Defrag.Stopping");
    }

    private void SetProgress(DefragProgress progress)
    {
        StatusText.Text = progress.Message;
        Progress.IsIndeterminate = progress.Indeterminate;
        if (!progress.Indeterminate) Progress.Value = progress.Percent;
    }

    private void SetBusy(bool busy)
    {
        RefreshButton.IsEnabled = !busy;
        AnalyzeButton.IsEnabled = !busy;
        StartButton.IsEnabled = !busy;
        MethodBox.IsEnabled = !busy;
        EngineBox.IsEnabled = !busy;
        if (!busy)
        {
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;
        }
    }

    private void UpdateButtons()
    {
        if (_busy) return;
        StartButton.IsEnabled = SelectedVolume is not null && SelectedMethod is not null;
        AnalyzeButton.IsEnabled = SelectedVolume is not null;
    }

    private void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        LogBox.Text += line + Environment.NewLine;
        LogBox.SelectionStart = LogBox.Text.Length;
    }

    private static Color KindColor(ClusterKind kind) => kind switch
    {
        ClusterKind.Free => Color.FromArgb(255, 229, 229, 229),
        ClusterKind.Allocated => Color.FromArgb(255, 58, 123, 213),
        ClusterKind.Fragmented => Color.FromArgb(255, 217, 83, 79),
        ClusterKind.Paging => Color.FromArgb(255, 232, 197, 71),
        ClusterKind.Compressed => Color.FromArgb(255, 127, 140, 141),
        ClusterKind.Meta => Color.FromArgb(255, 142, 68, 173),
        ClusterKind.Folder => Color.FromArgb(255, 196, 154, 108),
        ClusterKind.Mft => Color.FromArgb(255, 149, 165, 166),
        _ => Color.FromArgb(255, 200, 200, 200),
    };

    /// <summary>混合块（块内既有占用又有空闲）向白色淡化，提示其不纯净。</summary>
    private static Color BlendWithWhite(Color color, double ratio)
    {
        byte Mix(byte value) => (byte)Math.Clamp(value + (255 - value) * ratio, 0, 255);
        return Color.FromArgb(color.A, Mix(color.R), Mix(color.G), Mix(color.B));
    }

    private void DrawClusterMap(ClusterMapInfo map)
    {
        ClusterCanvas.Children.Clear();
        const double size = 5;
        const double gap = 1;
        ClusterCanvas.Width = map.Columns * (size + gap);
        ClusterCanvas.Height = map.Rows * (size + gap);
        for (var i = 0; i < map.Blocks.Count; i++)
        {
            var block = map.Blocks[i];
            var x = (i % map.Columns) * (size + gap);
            var y = (i / map.Columns) * (size + gap);
            var color = KindColor(block.Kind);
            if (block.Mixed) color = BlendWithWhite(color, 0.35);
            var rect = new Rectangle
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(color),
                RadiusX = 0,
                RadiusY = 0,
                Opacity = 1,
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            ClusterCanvas.Children.Add(rect);
        }
        ClusterSummaryText.Text = map.Detailed
            ? string.Format(Loc.Get("L.Defrag.ClusterSummaryDetailed"),
                map.TotalClusters.ToString("N0"), DefragService.FormatSize(map.ClusterSize),
                map.FragmentedClusters.ToString("N0"), FormatPercent(map.FragmentedClusters, map.AllocatedClusters))
            : string.Format(Loc.Get("L.Defrag.ClusterSummary"),
                map.TotalClusters.ToString("N0"), DefragService.FormatSize(map.ClusterSize));
    }

    private static string FormatPercent(long part, long whole) =>
        whole > 0 ? (part * 100.0 / whole).ToString("0.0") + "%" : "—";
}