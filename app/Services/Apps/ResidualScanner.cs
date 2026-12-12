using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Apps;

public enum ResidueKind { Folder, File, Registry, RegistryValue }

public sealed class ResidueItem
{
    public required ResidueKind Kind { get; init; }
    public required string DisplayPath { get; init; }
    public string FolderPath { get; init; } = "";
    public string FilePath { get; init; } = "";
    public RegistryHive Hive { get; init; }
    public RegistryView View { get; init; }
    public string SubKey { get; init; } = "";
    public string ValueName { get; init; } = "";
    public bool IsSelected { get; set; } = true;

    public string KindText => Kind == ResidueKind.Registry && SubKey.Contains("NotifyIconSettings", StringComparison.OrdinalIgnoreCase)
        ? Services.Loc.Get("L.Apps.ResidueKindTray")
        : Kind switch
    {
        ResidueKind.Folder => Services.Loc.Get("L.Apps.ResidueKindFolder"),
        ResidueKind.File => Services.Loc.Get("L.Apps.ResidueKindFile"),
        ResidueKind.Registry => Services.Loc.Get("L.Apps.ResidueKindRegistry"),
        _ => Services.Loc.Get("L.Apps.ResidueKindValue"),
    };

    /// <summary>对话框里显示成「[类型] 路径」。</summary>
    public string Label => "[" + KindText + "] " + DisplayPath;
}

public sealed class ResidueSnapshot
{
    public required string AppName { get; init; }
    public required IReadOnlyList<string> Folders { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public required IReadOnlyList<(RegistryHive Hive, RegistryView View, string SubKey)> RegistryKeys { get; init; }
    public required IReadOnlyList<(RegistryHive Hive, RegistryView View, string SubKey, string ValueName)> RegistryValues { get; init; }
}

/// <summary>
/// 卸载前抓取“可能的残留”，卸载后复检并删除。
/// 覆盖：安装目录、所有用户 AppData、注册表（卸载项/App Paths/服务/ProgID 与扩展名/资源管理器右键菜单/通知/兼容性助手）。
/// </summary>
public static class ResidualScanner
{
    private static readonly string[] RegistryRoots = [@"SOFTWARE", @"SOFTWARE\WOW6432Node"];

    private static readonly string[] ContextMenuScopes =
    [
        "*", "Directory", @"Directory\Background", "Folder", "Drive", "AllFilesystemObjects",
        @"Directory\shellex\ContextMenuHandlers", @"*\shellex\ContextMenuHandlers",
        @"Folder\shellex\ContextMenuHandlers", @"Drive\shellex\ContextMenuHandlers",
    ];

    /// <summary>抓取所需的输入，便于测试与复用（不依赖 AppItem/UniGetUI）。</summary>
    internal sealed record ResidueTarget(
        string Name,
        string Publisher,
        string InstallLocation,
        IReadOnlyList<string> ExeNames,
        RegistryHive Hive,
        RegistryView View,
        string ArpSubKey);

    public static ResidueSnapshot Capture(AppItem item) => CaptureCore(new ResidueTarget(
        item.Name,
        item.Arp?.Publisher ?? "",
        item.InstallLocation,
        BuildExeNames(item),
        item.Arp?.Hive ?? RegistryHive.LocalMachine,
        item.Arp?.View ?? RegistryView.Registry64,
        item.Arp?.SubKey ?? ""));

    /// <summary>测试入口：按名称/安装目录/可执行文件直接跑一次发现流程。</summary>
    public static IReadOnlyList<ResidueItem> ProbeForTest(string name, string publisher, string installLocation, string? displayIcon)
    {
        var exeNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(displayIcon))
        {
            var file = Path.GetFileName(displayIcon.Trim().Trim('"'));
            if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exeNames.Add(file);
        }
        var target = new ResidueTarget(name, publisher, installLocation, exeNames,
            RegistryHive.LocalMachine, RegistryView.Registry64, "");
        return Scan(CaptureCore(target));
    }

    private static ResidueSnapshot CaptureCore(ResidueTarget item)
    {
        var names = (Name: Clean(item.Name), Publisher: Clean(item.Publisher));
        if (names.Publisher.Length < 3 || names.Publisher.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            names.Publisher = "";
        var exeNames = item.ExeNames;
        var install = NormalizePath(item.InstallLocation);

        var folders = new List<string>();
        foreach (var path in BuildFolderCandidates(names, install))
        {
            try
            {
                if (Directory.Exists(path) && !folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                    folders.Add(path);
            }
            catch { }
        }

        var keys = new List<(RegistryHive, RegistryView, string)>();
        var values = new List<(RegistryHive, RegistryView, string, string)>();
        var files = new List<string>();

        void AddKey(RegistryHive hive, RegistryView view, string subKey)
        {
            if (!string.IsNullOrWhiteSpace(subKey)) keys.Add((hive, view, subKey));
        }

        void AddValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
        {
            if (!string.IsNullOrWhiteSpace(subKey) && !string.IsNullOrWhiteSpace(valueName))
                values.Add((hive, view, subKey, valueName));
        }

        // 1) ARP 卸载项本身 + 厂商/产品目录形式的常见键。
        if (!string.IsNullOrWhiteSpace(item.ArpSubKey))
        {
            AddKey(item.Hive, item.View, item.ArpSubKey);
            foreach (var root in RegistryRoots)
            {
                AddKey(item.Hive, item.View, root + "\\" + names.Name);
                if (names.Publisher.Length > 0)
                    AddKey(item.Hive, item.View, root + "\\" + names.Publisher + "\\" + names.Name);
            }
        }
        var publisherWord = FirstWord(names.Publisher);
        foreach (var root in RegistryRoots)
        {
            AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, root + "\\" + names.Name);
            if (names.Publisher.Length > 0)
                AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, root + "\\" + names.Publisher + "\\" + names.Name);
            if (publisherWord.Length >= 2)
                AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, root + "\\" + publisherWord);
        }

        // 2) App Paths。
        DiscoverAppPaths(install, exeNames, names, AddKey);

        // 3) 服务。
        DiscoverServices(install, exeNames, names, AddKey);

        // 4) 扩展名关联（HKCU/HKLM Classes 里的 ProgID 及其命令行）+ 打开方式。
        DiscoverProgIds(install, exeNames, names, AddKey);

        // 5) 资源管理器右键菜单（命令行与 shell 扩展 CLSID）。
        DiscoverContextMenus(install, exeNames, names, AddKey);

        // 6) 通知设置。
        DiscoverNotifications(names, exeNames, AddKey);

        // 7) 兼容性助手记录的是“值”不是子键。
        DiscoverCompatAssistant(install, exeNames, names, AddValue);

        // 8) 托盘/任务栏图标列表（设置 → 个性化 → 任务栏）。
        DiscoverNotifyIcons(install, exeNames, names, AddKey);

        // 9) 固定到任务栏、开始菜单的快捷方式。
        foreach (var shortcut in DiscoverShortcuts(install, exeNames, names)) files.Add(shortcut);

        var existingKeys = keys
            .Distinct()
            .Where(key => RegistryExists(key.Item1, key.Item2, key.Item3))
            .ToList();
        var existingValues = values
            .Distinct()
            .Where(value => RegistryValueExists(value.Item1, value.Item2, value.Item3, value.Item4))
            .ToList();

        return new ResidueSnapshot
        {
            AppName = item.Name,
            Folders = folders,
            Files = files.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToList(),
            RegistryKeys = existingKeys,
            RegistryValues = existingValues,
        };
    }

    public static IReadOnlyList<ResidueItem> Scan(ResidueSnapshot snapshot)
    {
        var items = new List<ResidueItem>();
        foreach (var folder in snapshot.Folders)
        {
            if (!Directory.Exists(folder)) continue;
            items.Add(new ResidueItem
            {
                Kind = ResidueKind.Folder,
                FolderPath = folder,
                DisplayPath = folder,
            });
        }
        foreach (var file in snapshot.Files)
        {
            if (!File.Exists(file)) continue;
            items.Add(new ResidueItem
            {
                Kind = ResidueKind.File,
                FilePath = file,
                DisplayPath = file,
            });
        }
        foreach (var key in snapshot.RegistryKeys)
        {
            if (!RegistryExists(key.Hive, key.View, key.SubKey)) continue;
            items.Add(new ResidueItem
            {
                Kind = ResidueKind.Registry,
                Hive = key.Hive,
                View = key.View,
                SubKey = key.SubKey,
                DisplayPath = RegistryDisplayPath(key.Hive, key.View, key.SubKey),
            });
        }
        foreach (var value in snapshot.RegistryValues)
        {
            if (!RegistryValueExists(value.Hive, value.View, value.SubKey, value.ValueName)) continue;
            items.Add(new ResidueItem
            {
                Kind = ResidueKind.RegistryValue,
                Hive = value.Hive,
                View = value.View,
                SubKey = value.SubKey,
                ValueName = value.ValueName,
                DisplayPath = RegistryDisplayPath(value.Hive, value.View, value.SubKey) + " :: " + value.ValueName,
            });
        }
        return items;
    }

    public static void Delete(ResidueItem item)
    {
        if (item.Kind == ResidueKind.Folder)
        {
            if (!IsSafeFolder(item.FolderPath)) throw new InvalidOperationException("拒绝删除不安全的文件夹：" + item.FolderPath);
            Directory.Delete(item.FolderPath, recursive: true);
            return;
        }

        if (item.Kind == ResidueKind.File)
        {
            File.Delete(item.FilePath);
            return;
        }

        if (item.Kind == ResidueKind.RegistryValue)
        {
            using var baseKey = RegistryKey.OpenBaseKey(item.Hive, item.View);
            using var key = baseKey.OpenSubKey(item.SubKey, writable: true);
            key?.DeleteValue(item.ValueName, throwOnMissingValue: false);
            return;
        }

        // 服务要先停掉再删键，否则系统可能马上重建或以运行状态拒绝。
        var serviceName = ServiceNameOf(item.SubKey);
        if (serviceName is not null) TryStopService(serviceName);

        using var hiveKey = RegistryKey.OpenBaseKey(item.Hive, item.View);
        hiveKey.DeleteSubKeyTree(item.SubKey, throwOnMissingSubKey: false);
    }

    private static string? ServiceNameOf(string subKey)
    {
        const string marker = @"\ControlSet";
        var lower = subKey.ToLowerInvariant();
        if (!lower.StartsWith(@"system\currentcontrolset\services\", StringComparison.Ordinal)) return null;
        var rest = subKey[(@"SYSTEM\CurrentControlSet\Services\".Length)..];
        var slash = rest.IndexOf('\\');
        var name = slash < 0 ? rest : rest[..slash];
        return string.IsNullOrWhiteSpace(name) || name.Equals("Parameters", StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    private static void TryStopService(string name)
    {
        try
        {
            var start = new ProcessStartInfo("sc.exe", "stop \"" + name + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            process?.WaitForExit(5000);
        }
        catch
        {
            // 停不掉就继续删键，失败会体现在残留列表里。
        }
    }

    private static (string Name, string Publisher) BuildNames(AppItem item)
    {
        var name = Clean(item.Name);
        var publisher = Clean(item.Arp?.Publisher ?? "");
        if (publisher.Length < 3 || publisher.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            publisher = "";
        return (name, publisher);
    }

    /// <summary>从 DisplayIcon / UninstallString 里提取可执行文件名，作为注册表匹配的补充依据。</summary>
    private static IReadOnlyList<string> BuildExeNames(AppItem item)
    {
        var result = new List<string>();
        foreach (var raw in new[] { item.Arp?.DisplayIcon, item.Arp?.UninstallString, item.Arp?.QuietUninstallString })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var text = raw.Trim();
            if (text.StartsWith('"'))
            {
                var end = text.IndexOf('"', 1);
                text = end > 1 ? text[1..end] : text.Trim('"');
            }
            else
            {
                var cut = text.IndexOf(' ');
                if (cut > 0) text = text[..cut];
            }
            try
            {
                var file = Path.GetFileName(text);
                if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !result.Contains(file, StringComparer.OrdinalIgnoreCase))
                    result.Add(file);
            }
            catch { }
        }
        return result;
    }

    private static string NormalizePath(string installLocation)
    {
        if (string.IsNullOrWhiteSpace(installLocation)) return "";
        try { return Path.GetFullPath(installLocation.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar); }
        catch { return ""; }
    }

    private static bool ReferencesApp(string value, string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (install.Length > 0 && value.Contains(install, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var exe in exeNames)
        {
            if (value.Contains(exe, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (names.Name.Length >= 4)
        {
            // 只把“目录段完全相同”算命中，避免 Foo 命中 FooBar。
            if (value.Contains("\\" + names.Name + "\\", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith("\\" + names.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void DiscoverAppPaths(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var root = baseKey.OpenSubKey(path);
                    if (root is null) continue;
                    foreach (var name in root.GetSubKeyNames())
                    {
                        using var key = root.OpenSubKey(name);
                        if (key is null) continue;
                        var target = key.GetValue(string.Empty) as string;
                        var pathValue = key.GetValue("Path") as string;
                        if (ReferencesApp(name, install, exeNames, names)
                            || ReferencesApp(target ?? "", install, exeNames, names)
                            || ReferencesApp(pathValue ?? "", install, exeNames, names))
                        {
                            addKey(hive, view, path + "\\" + name);
                        }
                    }
                }
                catch { }
            }
        }
    }

    private static void DiscoverServices(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        if (install.Length == 0 && exeNames.Count == 0 && names.Name.Length < 4) return;
        const string services = @"SYSTEM\CurrentControlSet\Services";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var root = baseKey.OpenSubKey(services);
            if (root is null) return;
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key is null) continue;
                var image = key.GetValue("ImagePath") as string;
                if (ReferencesApp(image ?? "", install, exeNames, names)
                    || ReferencesApp(name + ".exe", install, exeNames, names))
                {
                    addKey(RegistryHive.LocalMachine, RegistryView.Registry64, services + "\\" + name);
                }
            }
        }
        catch { }
    }

    private static void DiscoverProgIds(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        if (install.Length == 0 && exeNames.Count == 0) return;
        var progIds = new List<(RegistryHive Hive, RegistryView View, string Key, string ProgId)>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            const string classes = @"SOFTWARE\Classes";
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var root = baseKey.OpenSubKey(classes);
                if (root is null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    if (sub.StartsWith('.')) continue;
                    using var commandKey = root.OpenSubKey(sub + @"\shell\open\command");
                    var command = commandKey?.GetValue(string.Empty) as string;
                    if (command is not null && ReferencesApp(command, install, exeNames, names))
                        progIds.Add((hive, RegistryView.Registry64, classes + "\\" + sub, sub));
                }
            }
            catch { }
        }

        foreach (var progId in progIds)
        {
            addKey(progId.Hive, progId.View, progId.Key);
            // 扩展名 -> ProgID 的映射：默认值等于该 ProgID。
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(progId.Hive, progId.View);
                using var classes = baseKey.OpenSubKey(@"SOFTWARE\Classes");
                if (classes is not null)
                {
                    foreach (var ext in classes.GetSubKeyNames())
                    {
                        if (!ext.StartsWith('.')) continue;
                        using var extKey = classes.OpenSubKey(ext);
                        if (extKey?.GetValue(string.Empty) as string == progId.ProgId)
                            addKey(progId.Hive, progId.View, @"SOFTWARE\Classes\" + ext);
                    }
                }

                // HKCU\...\Explorer\FileExts\.ext\OpenWithProgids 里也可能引用。
                using var fileExts = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FileExts");
                if (fileExts is not null)
                {
                    foreach (var ext in fileExts.GetSubKeyNames())
                    {
                        using var openWith = fileExts.OpenSubKey(ext + @"\OpenWithProgids");
                        if (openWith is null) continue;
                        if (openWith.GetValue(progId.ProgId) is not null)
                            addKey(progId.Hive, progId.View, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FileExts\" + ext + @"\OpenWithProgids");
                    }
                }
            }
            catch { }
        }
    }

    private static void DiscoverContextMenus(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        if (install.Length == 0 && exeNames.Count == 0) return;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            const string classes = @"SOFTWARE\Classes";
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var root = baseKey.OpenSubKey(classes);
                if (root is null) continue;

                foreach (var scope in ContextMenuScopes)
                {
                    using var scopeKey = root.OpenSubKey(scope);
                    if (scopeKey is null) continue;

                    // 静态菜单项：...\shell\<verb>\command 默认值是可执行文件路径。
                    if (scopeKey.OpenSubKey("shell") is { } shell)
                    {
                        using (shell)
                        {
                            foreach (var verb in shell.GetSubKeyNames())
                            {
                                using var commandKey = shell.OpenSubKey(verb + @"\command");
                                var command = commandKey?.GetValue(string.Empty) as string;
                                if (command is not null && ReferencesApp(command, install, exeNames, names))
                                    addKey(hive, RegistryView.Registry64, classes + "\\" + scope + "\\shell\\" + verb);
                            }
                        }
                    }

                    // Shell 扩展：handler 默认值 = CLSID，再到 HKCR\CLSID 查 InprocServer32。
                    if (scopeKey.OpenSubKey("shellex\\ContextMenuHandlers") is { } handlers)
                    {
                        using (handlers)
                        {
                            foreach (var handler in handlers.GetSubKeyNames())
                            {
                                using var handlerKey = handlers.OpenSubKey(handler);
                                var clsid = handlerKey?.GetValue(string.Empty) as string;
                                if (string.IsNullOrWhiteSpace(clsid)) continue;
                                if (!ClsidUsesApp(clsid, install, exeNames, names)) continue;
                                addKey(hive, RegistryView.Registry64, classes + "\\" + scope + "\\shellex\\ContextMenuHandlers\\" + handler);
                                if (NormalizeClsid(clsid) is { } normalized)
                                {
                                    addKey(RegistryHive.ClassesRoot, RegistryView.Registry64, "CLSID\\" + normalized);
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }
    }

    private static string? NormalizeClsid(string clsid)
    {
        var text = clsid.Trim();
        if (!text.StartsWith('{')) text = "{" + text + "}";
        return text.Length == 38 ? text : null;
    }

    private static bool ClsidUsesApp(string clsid, string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names)
    {
        var normalized = NormalizeClsid(clsid);
        if (normalized is null) return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey("CLSID\\" + normalized + @"\InprocServer32");
            var server = key?.GetValue(string.Empty) as string;
            return ReferencesApp(server ?? "", install, exeNames, names);
        }
        catch { return false; }
    }

    private static void DiscoverNotifications((string Name, string Publisher) names, IReadOnlyList<string> exeNames,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        const string settings = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var root = baseKey.OpenSubKey(settings);
            if (root is null) return;
            foreach (var aumid in root.GetSubKeyNames())
            {
                var matched = ReferencesApp(aumid, "", exeNames, names);
                if (!matched && names.Name.Length >= 4)
                {
                    // 空发行商会让 Contains("") 命中一切，必须判空。
                    matched = aumid.Contains(names.Name, StringComparison.OrdinalIgnoreCase)
                              || (names.Publisher.Length >= 3 && aumid.Contains(names.Publisher, StringComparison.OrdinalIgnoreCase));
                }
                if (matched) addKey(RegistryHive.CurrentUser, RegistryView.Registry64, settings + "\\" + aumid);
            }
        }
        catch { }
    }

    private static void DiscoverCompatAssistant(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string, string> addValue)
    {
        if (install.Length == 0 && exeNames.Count == 0 && names.Name.Length < 4) return;
        const string store = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(store);
                    if (key is null) continue;
                    foreach (var valueName in key.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(valueName)) continue;
                        if (ReferencesApp(valueName, install, exeNames, names))
                            addValue(hive, view, store, valueName);
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>Windows 11 的托盘图标列表：HKCU\Control Panel\NotifyIconSettings\&lt;hash&gt;，值 ExecutablePath 指向程序。</summary>
    private static void DiscoverNotifyIcons(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names,
        Action<RegistryHive, RegistryView, string> addKey)
    {
        const string path = @"Control Panel\NotifyIconSettings";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var root = baseKey.OpenSubKey(path);
            if (root is null) return;
            foreach (var sub in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(sub);
                if (key is null) continue;
                var exe = ExpandKnownFolders(key.GetValue("ExecutablePath") as string);
                if (exe is null) continue;
                if (ReferencesApp(exe, install, exeNames, names))
                    addKey(RegistryHive.CurrentUser, RegistryView.Registry64, path + "\\" + sub);
            }
        }
        catch { }
    }

    /// <summary>任务栏/开始菜单里指向该程序的快捷方式。</summary>
    private static IEnumerable<string> DiscoverShortcuts(string install, IReadOnlyList<string> exeNames, (string Name, string Publisher) names)
    {
        var roots = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (appData.Length > 0)
        {
            roots.Add(Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"));
            roots.Add(Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs"));
        }
        if (programData.Length > 0)
            roots.Add(Path.Combine(programData, "Microsoft", "Windows", "Start Menu", "Programs"));

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            string[] files;
            try { files = Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }
            foreach (var file in files)
            {
                var target = ResolveShortcut(file);
                if (target is not null && ReferencesApp(target, install, exeNames, names))
                {
                    yield return file;
                    continue;
                }
                // 目标读不到时，退一步只认「文件名恰好是程序名」的快捷方式。
                var stem = Path.GetFileNameWithoutExtension(file);
                if (target is null && names.Name.Length >= 4 && stem.Equals(names.Name, StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }
        }
    }

    // ---- 解析 .lnk 目标（IShellLink + IPersistFile，最小 vtable：GetPath / Load 都是各自接口的第一个方法） ----
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int maxPath, IntPtr data, uint flags);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
    }

    private static string? ResolveShortcut(string path)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (type is null) return null;
            var link = (IShellLinkW)Activator.CreateInstance(type)!;
            ((IPersistFile)link).Load(path, 0);
            var buffer = new System.Text.StringBuilder(1024);
            link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            var text = buffer.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> BuildFolderCandidates((string Name, string Publisher) names, string installLocation)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(installLocation)) candidates.Add(installLocation);

        foreach (var root in AppDataRoots(includeAllUsers: true).Concat(SharedRoots()))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (names.Publisher.Length > 0)
                candidates.Add(Path.Combine(root, names.Publisher, names.Name));
            candidates.Add(Path.Combine(root, names.Name));
            // 厂商目录常常只取首词（O&O Software GmbH → O&O）。
            var word = FirstWord(names.Publisher);
            if (word.Length >= 2 && !word.Equals(names.Publisher, StringComparison.OrdinalIgnoreCase))
                candidates.Add(Path.Combine(root, word));
        }

        return candidates.Where(path => IsSafeFolder(path));
    }

    private static IEnumerable<string> SharedRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    }

    /// <summary>所有用户的 AppData（Local/Roaming/LocalLow/Programs），公共目录由 SharedRoots 负责。</summary>
    private static IEnumerable<string> AppDataRoots(bool includeAllUsers)
    {
        var current = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(current))
        {
            yield return Path.Combine(current, "AppData", "Local");
            yield return Path.Combine(current, "AppData", "Roaming");
            yield return Path.Combine(current, "AppData", "LocalLow");
            yield return Path.Combine(current, "AppData", "Local", "Programs");
        }
        if (!includeAllUsers) yield break;

        var systemDrive = Path.GetPathRoot(current) ?? "C:\\";
        var users = Path.Combine(systemDrive, "Users");
        string[] profiles;
        try { profiles = Directory.GetDirectories(users); }
        catch { yield break; }
        foreach (var profile in profiles)
        {
            var name = Path.GetFileName(profile);
            if (name.Equals("Public", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Default User", StringComparison.OrdinalIgnoreCase)
                || name.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return Path.Combine(profile, "AppData", "Local");
            yield return Path.Combine(profile, "AppData", "Roaming");
            yield return Path.Combine(profile, "AppData", "LocalLow");
            yield return Path.Combine(profile, "AppData", "Local", "Programs");
        }
    }

    private static bool IsSafeFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar); } catch { return false; }
        if (full.Length < 8) return false;

        var roots = SharedRoots().Concat(AppDataRoots(includeAllUsers: true))
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar))
            .ToArray();
        return roots.Any(root => full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                 && full.Length > root.Length + 1);
    }

    private static string RegistryDisplayPath(RegistryHive hive, RegistryView view, string subKey)
    {
        var name = hive switch
        {
            RegistryHive.LocalMachine => "HKLM",
            RegistryHive.CurrentUser => "HKCU",
            RegistryHive.ClassesRoot => "HKCR",
            _ => hive.ToString(),
        };
        var bits = view == RegistryView.Registry32 ? "32" : "64";
        return "Computer\\" + name + "\\" + subKey + " (" + bits + " 位)";
    }

    private static bool RegistryExists(RegistryHive hive, RegistryView view, string subKey)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            return key is not null;
        }
        catch { return false; }
    }

    private static bool RegistryValueExists(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            if (key is null) return false;
            return key.GetValue(valueName) is not null;
        }
        catch { return false; }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>托盘图标里的路径常写成 {已知文件夹 GUID}\子目录\xxx.exe，先还原成绝对路径。</summary>
    private static string? ExpandKnownFolders(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var text = path.Trim();
        if (text.StartsWith('{') && text.IndexOf('}') is var end && end > 0)
        {
            var guid = text[1..end];
            var rest = text[(end + 1)..].TrimStart('\\');
            var folder = guid.ToUpperInvariant() switch
            {
                "1AC14E77-02E7-4E5D-B744-2EB1AE5198B7" => Environment.GetFolderPath(Environment.SpecialFolder.System),
                "6D809377-6AF0-444B-8957-A3773F02200E" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "F1B32785-6FBA-4FCF-9D55-7B8E7F157091" => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "3EB685DB-65F9-4CF6-A03A-E3EF65729F3D" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "5E6C858F-0E22-4760-9AFE-EA3317B67173" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "B4BFCC3A-DB2C-424C-B029-7FE99A87C641" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                _ => null,
            };
            if (folder is null) return text;
            return Path.Combine(folder, rest);
        }
        return text;
    }

    private static string FirstWord(string value)
    {
        var text = value.Trim();
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    private static string Clean(string value)
    {
        var text = value.Trim();
        var cut = text.IndexOf(" (", StringComparison.Ordinal);
        if (cut > 0) text = text[..cut];
        foreach (var suffix in new[] { " x64", " x86", " (x64)", " (x86)", " 64-bit", " 32-bit" })
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) text = text[..^suffix.Length];
        foreach (var c in Path.GetInvalidFileNameChars()) text = text.Replace(c, '_');
        return text.Trim().TrimEnd('.');
    }
}
