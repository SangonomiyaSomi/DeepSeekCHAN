using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace DeepSeekCHAN.Views.Drivers;

public sealed class DriverColumnLayout : INotifyPropertyChanged
{
    private readonly Dictionary<string, bool> visible = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Inf"] = true,
        ["OemInf"] = false,
        ["DriverClass"] = true,
        ["ExtensionId"] = false,
        ["Provider"] = true,
        ["Version"] = true,
        ["Date"] = true,
        ["InstallDate"] = false,
        ["Size"] = true,
        ["Signer"] = false,
        ["Device"] = true,
        ["BootCritical"] = false,
        ["DeviceId"] = false,
        ["Files"] = false,
    };

    private readonly Dictionary<string, double> widths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Inf"] = 76,
        ["OemInf"] = 80,
        ["DriverClass"] = 90,
        ["ExtensionId"] = 90,
        ["Provider"] = 98,
        ["Version"] = 88,
        ["Date"] = 76,
        ["InstallDate"] = 88,
        ["Size"] = 56,
        ["Signer"] = 150,
        ["Device"] = 260,
        ["BootCritical"] = 70,
        ["DeviceId"] = 180,
        ["Files"] = 180,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public double GetWidth(string column) => this.widths.TryGetValue(column, out var value) ? value : 80;

    public bool IsVisible(string column) => !this.visible.TryGetValue(column, out var value) || value;

    public GridLength InfWidth => new(this.Width("Inf"));
    public GridLength OemInfWidth => new(this.Width("OemInf"));
    public GridLength ClassWidth => new(this.Width("DriverClass"));
    public GridLength ExtensionIdWidth => new(this.Width("ExtensionId"));
    public GridLength ProviderWidth => new(this.Width("Provider"));
    public GridLength VersionWidth => new(this.Width("Version"));
    public GridLength DateWidth => new(this.Width("Date"));
    public GridLength InstallDateWidth => new(this.Width("InstallDate"));
    public GridLength SizeWidth => new(this.Width("Size"));
    public GridLength SignerWidth => new(this.Width("Signer"));
    public GridLength DeviceWidth => new(this.Width("Device"));
    public GridLength BootCriticalWidth => new(this.Width("BootCritical"));
    public GridLength DeviceIdWidth => new(this.Width("DeviceId"));
    public GridLength FilesWidth => new(this.Width("Files"));

    private double Width(string column) => this.IsVisible(column) ? this.GetWidth(column) : 0;

    public Visibility InfVisibility => this.IsVisible("Inf") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OemInfVisibility => this.IsVisible("OemInf") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClassVisibility => this.IsVisible("DriverClass") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExtensionIdVisibility => this.IsVisible("ExtensionId") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProviderVisibility => this.IsVisible("Provider") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VersionVisibility => this.IsVisible("Version") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DateVisibility => this.IsVisible("Date") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InstallDateVisibility => this.IsVisible("InstallDate") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeVisibility => this.IsVisible("Size") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SignerVisibility => this.IsVisible("Signer") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeviceVisibility => this.IsVisible("Device") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BootCriticalVisibility => this.IsVisible("BootCritical") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeviceIdVisibility => this.IsVisible("DeviceId") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FilesVisibility => this.IsVisible("Files") ? Visibility.Visible : Visibility.Collapsed;

    public void SetVisible(string column, bool value)
    {
        if (column.Equals("Inf", StringComparison.OrdinalIgnoreCase)) value = true;
        if (this.visible.TryGetValue(column, out var old) && old == value) return;
        this.visible[column] = value;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ColumnName(column) + "Visibility"));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ColumnName(column) + "Width"));
    }

    public void SetWidth(string column, double value)
    {
        if (this.widths.TryGetValue(column, out var old) && Math.Abs(old - value) < 0.5) return;
        this.widths[column] = Math.Max(0, value);
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ColumnName(column) + "Width"));
    }

    public void ApplyWidths(IReadOnlyDictionary<string, double> values)
    {
        foreach (var (key, value) in values) this.widths[key] = Math.Max(0, value);
        foreach (var name in new[] { "InfWidth", "OemInfWidth", "ClassWidth", "ExtensionIdWidth", "ProviderWidth", "VersionWidth", "DateWidth", "InstallDateWidth", "SizeWidth", "SignerWidth", "DeviceWidth", "BootCriticalWidth", "DeviceIdWidth", "FilesWidth" })
        {
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private static string ColumnName(string column) => column switch
    {
        "DriverClass" => "Class",
        _ => column,
    };
}
