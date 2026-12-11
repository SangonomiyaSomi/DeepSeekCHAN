using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepSeekCHAN.Services;

namespace DeepSeekCHAN.Views.RegistryTools;

public sealed class RegistryIssueRow : INotifyPropertyChanged
{
    public required RegistryIssue Issue { get; init; }
    public required string CategoryLabel { get; init; }
    public required string RecommendationText { get; init; }
    public string Target => Issue.Target;
    public string DetailText => string.IsNullOrEmpty(Issue.Detail) ? CategoryLabel : CategoryLabel + "  ·  " + Issue.Detail;

    private bool _isChecked = true;
    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked == value) return; _isChecked = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RegistryCategoryRow : INotifyPropertyChanged
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public bool RecommendedOnly { get; init; }

    private bool _isChecked = true;
    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked == value) return; _isChecked = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RegistryHiveRow : INotifyPropertyChanged
{
    public required HiveAnalysis Analysis { get; init; }
    public string Name => Analysis.Name;
    public string RootPath => Analysis.RootPath;
    public string FilePath => Analysis.FilePath;
    public string OriginalText => Format(Analysis.OriginalBytes);
    public string CompactedText => Analysis.CompactedBytes > 0 ? Format(Analysis.CompactedBytes) : "—";
    public string SavedText => Analysis.CompactedBytes > 0 ? Format(Analysis.SavedBytes) : "—";
    public string ErrorText => Analysis.Error ?? "";
    public bool CanOptimize => Analysis.CanOptimize;

    private bool _isChecked = true;
    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked == value) return; _isChecked = value; OnPropertyChanged(); }
    }

    public static string Format(long value)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = value; var index = 0;
        while (size >= 1024 && index < units.Length - 1) { size /= 1024; index++; }
        return index == 0 ? $"{value} B" : size.ToString("0.##") + " " + units[index];
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}