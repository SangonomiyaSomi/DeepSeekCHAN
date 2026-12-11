using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using DeepSeekCHAN.Services.Power;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.Text;

namespace DeepSeekCHAN.Views.Power;

public sealed class PowerTreeItem
{
    public bool IsGroup { get; init; }
    public string Name { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public PowerSettingItem? Setting { get; init; }
    public FontWeight Weight => IsGroup ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    public override string ToString() => Name;
}

public sealed class PowerValueRow : INotifyPropertyChanged
{
    private readonly PowerSettingItem _setting;
    private bool _isActive;

    public PowerValueRow(PowerSettingItem setting, PowerSchemeInfo scheme, bool isMobile)
    {
        _setting = setting;
        Scheme = scheme;
        IsMobile = isMobile;
        IsRanged = setting.IsRanged;
        Min = setting.Min;
        Max = setting.Max;
        Increment = setting.Increment;
        Options = setting.PossibleValues;
        _isActive = scheme.IsActive;
    }

    public PowerSettingItem Setting => _setting;
    public PowerSchemeInfo Scheme { get; }
    public string SchemeName => Scheme.Name;
    public string SchemeGuid => Scheme.Id.ToString();
    public bool IsRanged { get; }
    public bool IsMobile { get; }
    public bool IsOverlay => Scheme.IsOverlay;
    public double Min { get; }
    public double Max { get; }
    public double Increment { get; }
    public ObservableCollection<PowerPossibleValue> Options { get; }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive == value) return; _isActive = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanActivate)); OnPropertyChanged(nameof(ActiveText)); }
    }

    public bool CanActivate => !IsActive;
    public string ActiveText => IsActive ? "●" : "";

    public double AcValue
    {
        get => _setting.GetAc(Scheme.Id);
        set { _setting.SetAc(Scheme.Id, (uint)Math.Max(0, Math.Round(value))); OnPropertyChanged(); NotifyDirty(); }
    }

    public double DcValue
    {
        get => _setting.GetDc(Scheme.Id);
        set { _setting.SetDc(Scheme.Id, (uint)Math.Max(0, Math.Round(value))); OnPropertyChanged(); NotifyDirty(); }
    }

    public PowerPossibleValue? SelectedAcOption
    {
        get => Options.FirstOrDefault(v => v.Index == (int)_setting.GetAc(Scheme.Id));
        set { if (value is null) return; _setting.SetAc(Scheme.Id, (uint)value.Index); OnPropertyChanged(); NotifyDirty(); }
    }

    public PowerPossibleValue? SelectedDcOption
    {
        get => Options.FirstOrDefault(v => v.Index == (int)_setting.GetDc(Scheme.Id));
        set { if (value is null) return; _setting.SetDc(Scheme.Id, (uint)value.Index); OnPropertyChanged(); NotifyDirty(); }
    }

    public event EventHandler? DirtyChanged;
    private void NotifyDirty() => DirtyChanged?.Invoke(this, EventArgs.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PowerValueTemplateSelector : DataTemplateSelector
{
    public DataTemplate? RangeTemplate { get; set; }
    public DataTemplate? EnumTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is PowerValueRow row && row.IsRanged ? RangeTemplate : EnumTemplate;
}