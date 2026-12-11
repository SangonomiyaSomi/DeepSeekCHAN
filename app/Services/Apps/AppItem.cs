using System.ComponentModel;
using System.Runtime.CompilerServices;
using UniGetUI.PackageEngine.Interfaces;

namespace DeepSeekCHAN.Services.Apps;

public sealed class AppItem : INotifyPropertyChanged
{
    private bool _isChecked;

    public required IPackage Package { get; init; }
    public required string Name { get; init; }
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Source { get; init; }
    public required string Manager { get; init; }
    public string InstallLocation { get; init; } = "";
    public string NewVersion { get; init; } = "";
    public bool HasUpdate { get; init; }
    public ArpAppInfo? Arp { get; init; }
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public string Subtitle => string.IsNullOrWhiteSpace(Source) ? Id : Id + " · " + Source;
    public string VersionText => HasUpdate && NewVersion.Length > 0 ? Version + " → " + NewVersion : Version;
    public string LocationText => InstallLocation.Length > 0 ? InstallLocation : "—";
    public string ToolTip => Id + "\n" + Source + " / " + Manager + (Arp is null ? "" : "\n" + Arp.RegistryPath);

    public event PropertyChangedEventHandler? PropertyChanged;
}