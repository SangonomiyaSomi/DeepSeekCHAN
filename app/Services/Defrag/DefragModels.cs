using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeepSeekCHAN.Services.Defrag;

public enum DefragMethod
{
    Space,
    CompleteName,
    CompleteModified,
    CompleteAccess,
    Stealth,
    SolidQuick,
    SolidComplete,
    // Windows defrag.exe 的四种内置方式。
    WinOptimize,
    WinSlab,
    WinFreeSpace,
    WinFull,
}

/// <summary>执行整理的引擎：Windows defrag.exe、O&amp;O Defrag，或本项目的自研引擎。</summary>
public enum DefragProgram
{
    Windows,
    OoDefrag,
    Dsh,
}

public sealed record DefragMethodInfo(DefragMethod Method, string LabelKey, string HintKey);

public sealed class DefragVolumeRow : INotifyPropertyChanged
{
    private string _action = "";
    private string _status = "";
    private string _totalFiles = "—";
    private string _fragmentedFiles = "—";
    private string _fragmentation = "—";
    private string _currentFile = "—";
    private string _remaining = "—";
    private double _fragmentationValue;

    public required string Drive { get; init; }
    public required string Label { get; init; }
    public required string FileSystem { get; init; }
    public required string TotalText { get; init; }
    public required string FreeText { get; init; }
    public long TotalFilesValue { get; set; }
    public long FragmentedFilesValue { get; set; }

    public string Action { get => _action; set => Set(ref _action, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string TotalFiles { get => _totalFiles; set => Set(ref _totalFiles, value); }
    public string FragmentedFiles { get => _fragmentedFiles; set => Set(ref _fragmentedFiles, value); }
    public string Fragmentation { get => _fragmentation; set => Set(ref _fragmentation, value); }
    public string CurrentFile { get => _currentFile; set => Set(ref _currentFile, value); }
    public string Remaining { get => _remaining; set => Set(ref _remaining, value); }
    public double FragmentationValue { get => _fragmentationValue; set => Set(ref _fragmentationValue, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;

        // 字段本身可以直接写；但 PropertyChanged 必须回到 UI 线程，
        // 否则 WinRT 创建 PropertyChangedEventArgs 会抛 0x8001010E（后台线程改 row.Status 就会踩到）。
        if (Services.UiThread.HasAccess)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            return;
        }

        Services.UiThread.Post(() =>
        {
            try
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
            catch
            {
                // 窗口已关闭等情况下忽略。
            }
        });
    }
}

public sealed record DefragStats(
    long TotalFiles,
    long TotalFragmentedFiles,
    double TotalPercentFragmentation,
    long TotalUnmovableFiles,
    long TotalFreeSpaceExtents,
    long LargestFreeSpaceExtent,
    long UsedSpace,
    long FreeSpace);

/// <summary>簇图每个方块的主导语义类别；顺序同时用于平票时的优先级。</summary>
public enum ClusterKind
{
    Free = 0,
    Allocated = 1,
    Fragmented = 2,
    Paging = 3,
    Compressed = 4,
    Meta = 5,
    Folder = 6,
    Mft = 7,
}

public sealed record ClusterBlockInfo(ClusterKind Kind, bool Allocated, bool Mixed);

public sealed record ClusterMapInfo(
    int Columns,
    int Rows,
    long ClusterSize,
    long TotalClusters,
    long AllocatedClusters,
    long FragmentedClusters,
    IReadOnlyList<ClusterBlockInfo> Blocks,
    bool Detailed);

public sealed record DefragAnalysisResult(DefragStats? Stats, ClusterMapInfo? Map, string Log);

public sealed record DefragProgress(string Message, bool Indeterminate = false, double Percent = 0);
