using System.ComponentModel;
using System.Runtime.CompilerServices;
using Rapr.Utils;

namespace DeepSeekCHAN.Views.Drivers;

public sealed class DriverRow : INotifyPropertyChanged
{
    private bool isChecked;
    private double rowWidth;

    public DriverRow(DriverStoreEntry entry)
    {
        this.Entry = entry;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DriverStoreEntry Entry { get; }

    public DriverColumnLayout? Layout { get; set; }

    public double RowWidth
    {
        get => this.rowWidth;
        set
        {
            if (Math.Abs(this.rowWidth - value) < 0.5) return;
            this.rowWidth = value;
            this.OnPropertyChanged();
        }
    }

    public bool IsChecked
    {
        get => this.isChecked;
        set
        {
            if (this.isChecked == value)
            {
                return;
            }

            this.isChecked = value;
            this.OnPropertyChanged();
        }
    }

    public bool IsHeader => false;

    public string Inf => string.IsNullOrWhiteSpace(this.Entry.DriverInfName) ? this.Entry.DriverPublishedName ?? string.Empty : this.Entry.DriverInfName;

    public string OemInf => this.Entry.DriverPublishedName ?? string.Empty;

    public string DriverClass => this.Entry.DriverClass ?? string.Empty;

    public string Provider => this.Entry.DriverPkgProvider ?? string.Empty;

    public string VersionText => this.Entry.DriverVersion?.ToString() ?? string.Empty;

    public string DateText => this.Entry.DriverDate == default ? string.Empty : this.Entry.DriverDate.ToString("yyyy-MM-dd");

    public string InstallDateText => this.Entry.InstallDate?.ToString("yyyy-MM-dd") ?? string.Empty;

    public string SizeText => this.Entry.DriverSize > 0 ? DriverStoreEntry.GetBytesReadable(this.Entry.DriverSize) : string.Empty;

    public string DeviceText
    {
        get
        {
            if (!this.Entry.HasDeviceAssociation)
            {
                return string.Empty;
            }

            return string.IsNullOrWhiteSpace(this.Entry.DeviceName) ? this.Entry.DeviceId ?? string.Empty : this.Entry.DeviceName!;
        }
    }

    public string Signer => this.Entry.DriverSignerName ?? string.Empty;

    public string DeviceId => this.Entry.DeviceId ?? string.Empty;

    public string ExtensionId => this.Entry.DriverExtensionId == Guid.Empty ? string.Empty : this.Entry.DriverExtensionId.ToString();

    public string Folder => this.Entry.DriverFolderLocation ?? string.Empty;

    public bool IsBootCritical => this.Entry.BootCritical == true;

    public string BootCriticalText => this.IsBootCritical ? "✓" : string.Empty;

    public string FilesText => this.Entry.DriverFiles is { Count: > 0 }
        ? string.Join("; ", this.Entry.DriverFiles)
        : string.Empty;

    public bool IsOldVersion { get; set; }

    public bool HasNewerDate { get; set; }

    public string ToolTipText => string.Join(Environment.NewLine,
        new[]
        {
            $"INF: {this.Inf}",
            $"OEM INF: {this.OemInf}",
            $"Class: {this.DriverClass}",
            $"Provider: {this.Provider}",
            $"Version: {this.VersionText}",
            $"Date: {this.DateText}",
            $"Size: {this.SizeText}",
            $"Device: {this.DeviceText}",
            $"Signer: {this.Signer}",
            $"Folder: {this.Folder}",
        });

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class DriverGroupHeader
{
    public DriverGroupHeader(string title, int count)
    {
        this.Title = title;
        this.Count = count;
    }

    public bool IsHeader => true;

    public string Title { get; }

    public int Count { get; }

    public string Caption => $"{this.Title} ({this.Count})";
}