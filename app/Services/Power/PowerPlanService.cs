using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace DeepSeekCHAN.Services.Power;

public static class PowerPlanService
{
    private static readonly object Gate = new();

    private static void Log(string message) { }

    public static PowerSnapshot Load()
    {
        lock (Gate)
        {
            Log("start");
            Guid active = PowerNative.GetActiveScheme();
            Log("active=" + active);
            if (active == Guid.Empty) throw new InvalidOperationException("No active power scheme was found.");

            var schemes = PowerNative.EnumerateGuids(PowerDataAccessor.Scheme)
                .Select(g => new PowerSchemeInfo { Id = g, Name = PowerNative.ReadSchemeName(g), Description = PowerNative.ReadSchemeDescription(g), IsActive = g == active })
                .ToArray();

            Log("schemes=" + schemes.Length);
            bool anyOverlay = PowerNative.AnyOverlays;
            Guid? activeOverlay = PowerNative.GetActiveOverlay();
            var overlays = anyOverlay
                ? PowerNative.EnumerateGuids(PowerDataAccessor.OverlayScheme).Select(g => new PowerSchemeInfo { Id = g, Name = PowerNative.ReadSchemeName(g), Description = PowerNative.ReadSchemeDescription(g), IsOverlay = true }).ToArray()
                : Array.Empty<PowerSchemeInfo>();

            Log("overlays=" + overlays.Length);
            var settings = new List<PowerSettingItem>();
            foreach (Guid subgroup in new[] { PowerNative.NoSubgroupGuid }.Concat(PowerNative.EnumerateSubgroups(active)))
            {
                Log("subgroup=" + subgroup);
                string subgroupName = PowerNative.ReadSubgroupName(active, subgroup);
                Log("subgroupname=" + subgroupName);
                foreach (Guid settingGuid in PowerNative.EnumerateSettings(active, subgroup))
                {
                    var item = new PowerSettingItem { Id = settingGuid, SubgroupId = subgroup, SubgroupName = subgroupName };
                    Log("setting=" + settingGuid);
                    if (!Init(item, active)) continue;
                    settings.Add(item);
                }
            }

            Log("done settings=" + settings.Count);
            return new PowerSnapshot
            {
                ActiveScheme = active,
                ActiveOverlay = activeOverlay,
                IsMobile = PowerNative.IsMobile,
                Schemes = schemes,
                Overlays = overlays,
                Settings = settings,
            };
        }
    }

    private static bool Init(PowerSettingItem item, Guid activeScheme)
    {
        try
        {
            Log("  init name " + item.Id);
            item.Name = PowerNative.ReadSettingName(activeScheme, item.SubgroupId, item.Id);
            Log("  init desc " + item.Id);
            item.Description = PowerNative.ReadSettingDescription(activeScheme, item.SubgroupId, item.Id);
            item.InitializeHidden(PowerNative.ReadHidden(item.SubgroupId, item.Id));
            item.IsRanged = PowerNative.ReadRange(item.SubgroupId, item.Id, out uint min, out uint max, out uint inc);
            Log("  init range=" + item.IsRanged);
            if (item.IsRanged)
            {
                item.Min = min; item.Max = max; item.Increment = inc;
                item.Units = PowerNative.ReadUnits(item.SubgroupId, item.Id);
                return true;
            }

            for (int i = 0; i < 256; i++)
            {
                if (!PowerNative.HasPossibleValue(item.SubgroupId, item.Id, i)) break;
                Log("  possible " + i);
                string name = PowerNative.ReadPossibleName(item.SubgroupId, item.Id, i) ?? "";
                string desc = PowerNative.ReadPossibleDescription(item.SubgroupId, item.Id, i);
                if (string.IsNullOrWhiteSpace(name)) name = $"Value #{i}";
                item.PossibleValues.Add(new PowerPossibleValue { Index = i, Name = name, Description = desc });
            }
            return item.PossibleValues.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetActiveScheme(Guid scheme)
    {
        bool ok = PowerNative.SetActiveScheme(scheme);
        if (ok) PowerNative.ReapplyActive();
        return ok;
    }

    public static bool SetActiveOverlay(Guid overlay) => PowerNative.SetActiveOverlay(overlay);

    public static bool Apply(IEnumerable<PowerSettingItem> settings)
    {
        bool ok = true;
        foreach (PowerSettingItem setting in settings)
        {
            if (setting.Dirty && !setting.Save()) ok = false;
        }
        PowerNative.ReapplyActive();
        return ok;
    }

    public static void Export(string path, PowerSnapshot snapshot)
    {
        var root = new XElement("root");
        var schemes = snapshot.Schemes.Concat(snapshot.Overlays).ToArray();
        foreach (var group in snapshot.Settings.GroupBy(s => s.SubgroupId))
        {
            var subgroup = new XElement("subgroup", new XAttribute("guid", group.Key.ToString("D")));
            foreach (PowerSettingItem setting in group)
            {
                try
                {
                    var element = new XElement("setting",
                        new XAttribute("guid", setting.Id.ToString("D")),
                        new XAttribute("name", setting.Name));
                    foreach (PowerSchemeInfo scheme in schemes)
                    {
                        element.Add(new XElement("acindex", new XAttribute("scheme", scheme.Id.ToString("D")), new XAttribute("value", setting.GetAc(scheme.Id))));
                        element.Add(new XElement("dcindex", new XAttribute("scheme", scheme.Id.ToString("D")), new XAttribute("value", setting.GetDc(scheme.Id))));
                    }
                    subgroup.Add(element);
                }
                catch { }
            }
            root.Add(subgroup);
        }
        new XDocument(root).Save(path);
    }

    public static int Import(string path)
    {
        var doc = XDocument.Load(path);
        int changes = 0;
        foreach (XElement subgroup in doc.Root?.Elements("subgroup") ?? Enumerable.Empty<XElement>())
        {
            if (!Guid.TryParse((string?)subgroup.Attribute("guid"), out Guid subgroupId)) continue;
            foreach (XElement setting in subgroup.Elements("setting"))
            {
                if (!Guid.TryParse((string?)setting.Attribute("guid"), out Guid settingId)) continue;
                foreach (XElement ac in setting.Elements("acindex"))
                {
                    if (!Guid.TryParse((string?)ac.Attribute("scheme"), out Guid scheme)) continue;
                    if (uint.TryParse((string?)ac.Attribute("value"), out uint value) && PowerNative.WriteAcIndex(scheme, subgroupId, settingId, value)) changes++;
                }
                foreach (XElement dc in setting.Elements("dcindex"))
                {
                    if (!Guid.TryParse((string?)dc.Attribute("scheme"), out Guid scheme)) continue;
                    if (uint.TryParse((string?)dc.Attribute("value"), out uint value) && PowerNative.WriteDcIndex(scheme, subgroupId, settingId, value)) changes++;
                }
            }
        }
        PowerNative.ReapplyActive();
        return changes;
    }

    public static void SaveScript(string path, PowerSnapshot snapshot)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("@echo off");
        foreach (PowerSettingItem setting in snapshot.Settings.Where(s => s.Dirty))
        {
            writer.WriteLine($"rem {setting.SubgroupName} / {setting.Name}");
            foreach (PowerSchemeInfo scheme in snapshot.Schemes.Concat(snapshot.Overlays))
            {
                if (snapshot.IsMobile) writer.WriteLine($"powercfg /setdcvalueindex {scheme.Id:D} {setting.SubgroupId:D} {setting.Id:D} {setting.GetDc(scheme.Id)}");
                writer.WriteLine($"powercfg /setacvalueindex {scheme.Id:D} {setting.SubgroupId:D} {setting.Id:D} {setting.GetAc(scheme.Id)}");
            }
        }
        writer.WriteLine("powercfg /setactive SCHEME_CURRENT");
        writer.WriteLine("echo Power settings have been applied.");
        writer.WriteLine("pause");
    }

    public static void OpenWindowsPowerSettings()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "powercfg.cpl") { UseShellExecute = true }); }
        catch { }
    }
}