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
}
