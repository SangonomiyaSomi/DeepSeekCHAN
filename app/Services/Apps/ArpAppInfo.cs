using Microsoft.Win32;
using UniGetUI.PackageEngine.Interfaces;

namespace DeepSeekCHAN.Services.Apps;

public sealed record ArpAppInfo(
    RegistryHive Hive,
    RegistryView View,
    string Key,
    string DisplayName,
    string DisplayVersion,
    string Publisher,
    string InstallLocation,
    string UninstallString,
    string QuietUninstallString,
    string DisplayIcon,
    string UrlInfoAbout = "")
{
    public string HiveName => Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
    public string ViewName => View == RegistryView.Registry32 ? "32" : "64";
    public string SubKey => @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Key;
    public string RegistryPath => "Computer\\" + HiveName + @"\" + SubKey;
    public bool IsMachine => Hive == RegistryHive.LocalMachine;

    public RegistryKey? OpenKey(bool writable = false)
    {
        using var baseKey = RegistryKey.OpenBaseKey(Hive, View);
        return baseKey.OpenSubKey(SubKey, writable);
    }

    public bool Exists()
    {
        using var key = OpenKey();
        return key is not null;
    }

    public static ArpAppInfo? FromPackage(IPackage package)
    {
        if (package.InstalledEntry is not ArpInstalledEntry entry) return null;
        var hive = entry.Hive == ArpHive.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var view = entry.View == ArpView.Registry32 ? RegistryView.Registry32 : RegistryView.Registry64;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + entry.Key);
        if (key is null) return null;
        return new ArpAppInfo(
            hive,
            view,
            entry.Key,
            key.GetValue("DisplayName") as string ?? package.Name,
            key.GetValue("DisplayVersion") as string ?? package.VersionString,
            key.GetValue("Publisher") as string ?? "",
            key.GetValue("InstallLocation") as string ?? package.InstallLocation ?? "",
            key.GetValue("UninstallString") as string ?? "",
            key.GetValue("QuietUninstallString") as string ?? "",
            key.GetValue("DisplayIcon") as string ?? "",
            key.GetValue("URLInfoAbout") as string ?? "");
    }

    /// <summary>
    /// WinGet 的已安装目录有时来自自身的合并源，只为常规 ARP 程序填充 InstalledEntry。
    /// 这类条目仍有真实的卸载注册项，按显示名与已安装版本在四组 ARP 视图中做唯一匹配，
    /// 以便后续捕获安装目录和卸载信息；缺少版本或有多个同名项时宁可不绑定，避免清理错应用。
    /// </summary>
    public static ArpAppInfo? FindLocalMatch(string displayName, string displayVersion)
    {
        var wantedName = displayName.Trim();
        if (wantedName.Length == 0) return null;
        var wantedVersion = displayVersion.Trim();
        var matches = new Dictionary<string, ArpAppInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (root is null) continue;
                foreach (var subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(subName);
                        if (key is null) continue;
                        var name = (key.GetValue("DisplayName") as string)?.Trim() ?? "";
                        if (!string.Equals(name, wantedName, StringComparison.OrdinalIgnoreCase)) continue;
                        var version = (key.GetValue("DisplayVersion") as string)?.Trim() ?? "";
                        if (wantedVersion.Length > 0 && !string.Equals(version, wantedVersion, StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.GetValue("SystemComponent") is int systemComponent && systemComponent == 1) continue;
                        var arp = new ArpAppInfo(
                            hive,
                            view,
                            subName,
                            name,
                            version,
                            key.GetValue("Publisher") as string ?? "",
                            key.GetValue("InstallLocation") as string ?? "",
                            key.GetValue("UninstallString") as string ?? "",
                            key.GetValue("QuietUninstallString") as string ?? "",
                            key.GetValue("DisplayIcon") as string ?? "",
                            key.GetValue("URLInfoAbout") as string ?? "");
                        matches.TryAdd(arp.HiveName + "|" + subName, arp);
                    }
                    catch { }
                }
            }
            catch { }
        }
        return matches.Count == 1 ? matches.Values.First() : null;
    }
}
