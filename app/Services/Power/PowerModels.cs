using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeepSeekCHAN.Services.Power;

public sealed class PowerSchemeInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public bool IsActive { get; set; }
    public bool IsOverlay { get; init; }
    public string DisplayName => Name;
    public override string ToString() => Name;
}

public sealed class PowerPossibleValue
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public override string ToString() => Name;
}

public sealed class PowerSettingItem : INotifyPropertyChanged
{
    private readonly Dictionary<Guid, uint> _ac = new();
    private readonly Dictionary<Guid, uint> _dc = new();
    private readonly HashSet<Guid> _changed = new();
    private bool _hidden;
    private bool _dirty;

    public Guid Id { get; init; }
    public Guid SubgroupId { get; init; }
    public string SubgroupName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsRanged { get; set; }
    public uint Min { get; set; }
    public uint Max { get; set; }
    public uint Increment { get; set; }
    public string Units { get; set; } = "";
    public ObservableCollection<PowerPossibleValue> PossibleValues { get; } = new();

    public bool Hidden
    {
        get => _hidden;
        set
        {
            if (_hidden == value) return;
            if (!PowerNative.SetHidden(SubgroupId, Id, value))
                throw new InvalidOperationException("Unable to change the visibility of this power setting.");
            _hidden = value;
            OnPropertyChanged();
        }
    }

    public bool Dirty { get => _dirty; private set { _dirty = value; OnPropertyChanged(); } }

    internal void InitializeHidden(bool value) => _hidden = value;

    public uint GetAc(Guid scheme)
    {
        if (!_ac.TryGetValue(scheme, out uint value))
        {
            value = PowerNative.ReadAcIndex(scheme, SubgroupId, Id);
            _ac[scheme] = value;
        }
        return value;
    }

    public uint GetDc(Guid scheme)
    {
        if (!_dc.TryGetValue(scheme, out uint value))
        {
            value = PowerNative.ReadDcIndex(scheme, SubgroupId, Id);
            _dc[scheme] = value;
        }
        return value;
    }

    public void SetAc(Guid scheme, uint value)
    {
        uint old = GetAc(scheme);
        _ac[scheme] = value;
        _changed.Add(scheme);
        if (old != value) Dirty = true;
    }

    public void SetDc(Guid scheme, uint value)
    {
        uint old = GetDc(scheme);
        _dc[scheme] = value;
        _changed.Add(scheme);
        if (old != value) Dirty = true;
    }

    public bool Save()
    {
        bool ok = true;
        foreach (Guid scheme in _changed.ToArray())
        {
            if (_ac.TryGetValue(scheme, out uint ac) && !PowerNative.WriteAcIndex(scheme, SubgroupId, Id, ac))
                ok = false;
            if (PowerNative.IsMobile && _dc.TryGetValue(scheme, out uint dc) && !PowerNative.WriteDcIndex(scheme, SubgroupId, Id, dc))
                ok = false;
        }
        if (ok)
        {
            _changed.Clear();
            Dirty = false;
        }
        return ok;
    }

    public string ValueText(Guid scheme)
    {
        uint value = GetAc(scheme);
        if (IsRanged) return string.IsNullOrWhiteSpace(Units) ? value.ToString() : $"{value} {Units}";
        return PossibleValues.FirstOrDefault(v => v.Index == (int)value)?.Name ?? $"#{value}";
    }

    public string GetRegistryPath() => SubgroupId == PowerNative.NoSubgroupGuid
        ? $"HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\Power\\PowerSettings\\{Id}"
        : $"HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\Power\\PowerSettings\\{SubgroupId}\\{Id}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PowerSnapshot
{
    public Guid ActiveScheme { get; init; }
    public Guid? ActiveOverlay { get; init; }
    public bool IsMobile { get; init; }
    public IReadOnlyList<PowerSchemeInfo> Schemes { get; init; } = Array.Empty<PowerSchemeInfo>();
    public IReadOnlyList<PowerSchemeInfo> Overlays { get; init; } = Array.Empty<PowerSchemeInfo>();
    public IReadOnlyList<PowerSettingItem> Settings { get; init; } = Array.Empty<PowerSettingItem>();
}