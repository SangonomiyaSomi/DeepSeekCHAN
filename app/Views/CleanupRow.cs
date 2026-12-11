using System.ComponentModel;
using DeepSeekCHAN.Rules;
using Microsoft.UI.Xaml;

namespace DeepSeekCHAN.Views;

public sealed class CleanupRow : INotifyPropertyChanged
{
    public bool IsHeader { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Caption { get; init; } = "";
    public string BadgeText { get; init; } = "";
    public Visibility BadgeVisibility { get; init; } = Visibility.Collapsed;
    public bool CanSelect { get; init; } = true;
    public double RowOpacity { get; init; } = 1;
    public string DisabledText { get; init; } = "";
    public CleanupItem? Item { get; init; }
    public ScanResult? Result { get; set; }

    private bool _isSelected;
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

    private string _sizeText = "";
    public string SizeText
    {
        get => _sizeText;
        set
        {
            if (_sizeText == value) return;
            _sizeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText == value) return;
            _statusText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}