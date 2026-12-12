using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services;

public static class RegistryScanner
{
    public static readonly RegistryCategoryInfo[] Categories =
    [
        new("Activex", "L.Registry.Cat.ActiveX", "L.Registry.CatDesc.ActiveX", true),
        new("SoftwareSection", "L.Registry.Cat.SoftwareSection", "L.Registry.CatDesc.SoftwareSection"),
        new("ApplicationPaths", "L.Registry.Cat.ApplicationPaths", "L.Registry.CatDesc.ApplicationPaths"),
        new("FileTypes", "L.Registry.Cat.FileTypes", "L.Registry.CatDesc.FileTypes"),
        new("HelpFiles", "L.Registry.Cat.HelpFiles", "L.Registry.CatDesc.HelpFiles"),
        new("Firewall", "L.Registry.Cat.Firewall", "L.Registry.CatDesc.Firewall"),
        new("Fonts", "L.Registry.Cat.Fonts", "L.Registry.CatDesc.Fonts"),
        new("SharedDLL", "L.Registry.Cat.SharedDll", "L.Registry.CatDesc.SharedDll"),
        new("MRULists", "L.Registry.Cat.MruList", "L.Registry.CatDesc.MruList"),
        new("UninstallSection", "L.Registry.Cat.UninstallSection", "L.Registry.CatDesc.UninstallSection"),
        new("StartMenu", "L.Registry.Cat.StartMenu", "L.Registry.CatDesc.StartMenu"),
        new("StartupProgram", "L.Registry.Cat.StartupProgram", "L.Registry.CatDesc.StartupProgram"),
        new("SoundandAppEvents", "L.Registry.Cat.SoundEvents", "L.Registry.CatDesc.SoundEvents"),
        new("IEUrlHistory", "L.Registry.Cat.IeHistory", "L.Registry.CatDesc.IeHistory"),
        new("IFEO", "L.Registry.Cat.Ifeo", "L.Registry.CatDesc.Ifeo"),
        new("EmptyKey", "L.Registry.Cat.EmptyKey", "L.Registry.CatDesc.EmptyKey"),
        new("App", "L.Registry.Cat.App", "L.Registry.CatDesc.App"),
        new("Services", "L.Registry.Cat.Services", "L.Registry.CatDesc.Services"),
        new("MUICache", "L.Registry.Cat.MuiCache", "L.Registry.CatDesc.MuiCache"),
        new("CompatAssistant", "L.Registry.Cat.CompatAssistant", "L.Registry.CatDesc.CompatAssistant"),
        new("CompatLayers", "L.Registry.Cat.CompatLayers", "L.Registry.CatDesc.CompatLayers"),
        new("OpenWith", "L.Registry.Cat.OpenWith", "L.Registry.CatDesc.OpenWith"),
        new("ContextMenu", "L.Registry.Cat.ContextMenu", "L.Registry.CatDesc.ContextMenu"),
        new("ServiceDll", "L.Registry.Cat.ServiceDll", "L.Registry.CatDesc.ServiceDll"),
        new("InstallerFolders", "L.Registry.Cat.InstallerFolders", "L.Registry.CatDesc.InstallerFolders"),
        new("TrayIcons", "L.Registry.Cat.TrayIcons", "L.Registry.CatDesc.TrayIcons"),
    ];

    public static async Task<List<RegistryIssue>> ScanAsync(
        IReadOnlyCollection<string> selected, RegistrySettings settings,
        IProgress<RegistryScanProgress>? progress = null, CancellationToken cancellationToken = default)
        => await Task.Run(() => Scan(selected, settings, progress, cancellationToken), cancellationToken);

    private sealed class ScanContext
    {
        public RegistrySettings Settings { get; }
        public CancellationToken Token { get; }
        public List<RegistryIssue> Issues { get; } = new();
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Regex> _exclusions;

        public ScanContext(RegistrySettings settings, CancellationToken token)
        {
            Settings = settings; Token = token;
            _exclusions = settings.Exclusions
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => new Regex("^" + Regex.Escape(x.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .ToList();
        }

        public void AddValue(string category, RegHiveKind hive, string hiveLabel, string keyPath, string valueName,
            string detail, bool recommended = true, bool removable = false)
            => Add(new RegistryIssue(category, hive, hiveLabel, keyPath, valueName, detail, recommended, removable));

        public void AddKey(string category, RegHiveKind hive, string hiveLabel, string keyPath,
            string detail, bool recommended = true, bool removable = false)
            => Add(new RegistryIssue(category, hive, hiveLabel, keyPath, null, detail, recommended, removable));

        private void Add(RegistryIssue issue)
        {
            if (Issues.Count >= 20000) return;
            Token.ThrowIfCancellationRequested();
            var path = issue.FullPath;
            if (_exclusions.Any(r => r.IsMatch(path) || r.IsMatch(issue.KeyPath) ||
                                     (issue.ValueName is { Length: > 0 } name && r.IsMatch(name)))) return;
            var key = issue.HiveLabel + "|" + issue.KeyPath + "|" + (issue.ValueName ?? "\u0000");
            if (!_seen.Add(key)) return;
            Issues.Add(issue);
        }
    }

    private static List<RegistryIssue> Scan(IReadOnlyCollection<string> selected, RegistrySettings settings,
        IProgress<RegistryScanProgress>? progress, CancellationToken token)
    {
        var context = new ScanContext(settings, token);
        var chosen = Categories.Where(c => selected.Contains(c.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
        for (var i = 0; i < chosen.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var category = chosen[i];
            progress?.Report(new RegistryScanProgress(i, chosen.Length, category.Key, context.Issues.Count, ""));
            try
            {
                switch (category.Key)
                {
                    case "Activex": ScanActiveX(context); break;
                    case "SoftwareSection": ScanSoftwareSection(context); break;
                    case "ApplicationPaths": ScanApplicationPaths(context); break;
                    case "FileTypes": ScanFileTypes(context); break;
                    case "HelpFiles": ScanHelpFiles(context); break;
                    case "Firewall": ScanFirewall(context); break;
                    case "Fonts": ScanFonts(context); break;
                    case "SharedDLL": ScanSharedDll(context); break;
                    case "MRULists": ScanMru(context); break;
                    case "UninstallSection": ScanUninstall(context); break;
                    case "StartMenu": ScanStartMenu(context); break;
                    case "StartupProgram": ScanStartup(context); break;
                    case "SoundandAppEvents": ScanSoundEvents(context); break;
                    case "IEUrlHistory": ScanIeHistory(context); break;
                    case "IFEO": ScanIfeo(context); break;
                    case "EmptyKey": ScanEmptyKeys(context); break;
                    case "App": ScanAppSettings(context); break;
                    case "Services": ScanServices(context); break;
                    case "MUICache": ScanMuiCache(context); break;
                    case "CompatAssistant": ScanCompatAssistant(context); break;
                    case "CompatLayers": ScanCompatLayers(context); break;
                    case "OpenWith": ScanOpenWith(context); break;
                    case "ContextMenu": ScanContextMenu(context); break;
                    case "ServiceDll": ScanServiceDll(context); break;
                    case "InstallerFolders": ScanInstallerFolders(context); break;
                case "TrayIcons": ScanTrayIcons(context); break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        progress?.Report(new RegistryScanProgress(chosen.Length, chosen.Length, "", context.Issues.Count, ""));
        return context.Issues.OrderBy(i => CategoryOrder(i.CategoryKey))
            .ThenBy(i => i.HiveLabel).ThenBy(i => i.KeyPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int CategoryOrder(string key) => Array.FindIndex(Categories, c => c.Key == key);

    private sealed record UserRoot(RegHiveKind Hive, string BasePath, string Label);

    private static IEnumerable<UserRoot> Users(ScanContext c)
    {
        if (c.Settings.UserScope.Equals("CurrentUser", StringComparison.OrdinalIgnoreCase))
        {
            yield return new UserRoot(RegHiveKind.CurrentUser, "", "HKEY_CURRENT_USER");
            yield break;
        }
        using var users = Open(RegHiveKind.Users, "");
        if (users is null) yield break;
        foreach (var sid in users.GetSubKeyNames())
        {
            if (!(sid.StartsWith("S-1-5-21", StringComparison.OrdinalIgnoreCase) || sid.Equals(".DEFAULT", StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return new UserRoot(RegHiveKind.Users, sid, "HKEY_USERS");
        }
    }

    private static IEnumerable<(RegHiveKind Hive, string Label, string Path)> LmRoots(string relative)
    {
        yield return (RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", relative);
        yield return (RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", "SOFTWARE\\WOW6432Node\\" + relative);
    }

    private static IEnumerable<(RegHiveKind Hive, string Label, string Path)> ClassesRoots(ScanContext c)
    {
        yield return (RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", "SOFTWARE\\Classes");
        yield return (RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", "SOFTWARE\\WOW6432Node\\Classes");
        foreach (var user in Users(c))
            yield return (user.Hive, user.Label, Join(user.BasePath, "Software\\Classes"));
    }

    private static IEnumerable<(RegHiveKind Hive, string Label, string Path)> UninstallRoots(ScanContext c)
    {
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\Uninstall")) yield return root;
        foreach (var user in Users(c))
            yield return (user.Hive, user.Label, Join(user.BasePath, "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall"));
    }

    private static IEnumerable<(RegHiveKind Hive, string Label, string Path)> AppPathRoots(ScanContext c)
    {
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\App Paths")) yield return root;
        foreach (var user in Users(c))
            yield return (user.Hive, user.Label, Join(user.BasePath, "Software\\Microsoft\\Windows\\CurrentVersion\\App Paths"));
    }

    private static IEnumerable<(RegHiveKind Hive, string Label, string Path)> RunRoots(ScanContext c)
    {
        foreach (var relative in new[]
        {
            "Microsoft\\Windows\\CurrentVersion\\Run", "Microsoft\\Windows\\CurrentVersion\\RunOnce",
            "Microsoft\\Windows\\CurrentVersion\\RunOnceEx", "Microsoft\\Windows\\CurrentVersion\\RunServices",
            "Microsoft\\Windows\\CurrentVersion\\RunServicesOnce",
            "Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer\\Run"
        })
        {
            foreach (var root in LmRoots(relative)) yield return root;
            foreach (var user in Users(c))
                yield return (user.Hive, user.Label, Join(user.BasePath, "Software\\" + relative));
        }
    }

    private static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : a.TrimEnd('\\') + "\\" + b.TrimStart('\\');

    private static RegistryKey? Open(RegHiveKind hive, string path, bool writable = false)
    {
        try
        {
            var root = hive switch
            {
                RegHiveKind.CurrentUser => RegistryHive.CurrentUser,
                RegHiveKind.Users => RegistryHive.Users,
                _ => RegistryHive.LocalMachine,
            };
            using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);
            return baseKey.OpenSubKey(path, writable);
        }
        catch { return null; }
    }

    private static string? Value(RegistryKey key, string? name)
    {
        try { return key.GetValue(name ?? "", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string; }
        catch { return null; }
    }

    private static int? Dword(RegistryKey key, string name)
    {
        try { return key.GetValue(name) is int value ? value : null; } catch { return null; }
    }

    private static bool ClassExists(ScanContext c, string progId)
    {
        foreach (var root in ClassesRoots(c))
        {
            using var key = Open(root.Hive, Join(root.Path, progId));
            if (key is not null) return true;
        }
        return false;
    }

    private static bool AppIdExists(ScanContext c, string appId)
    {
        foreach (var root in ClassesRoots(c))
        {
            using var key = Open(root.Hive, Join(root.Path, "AppID\\" + appId));
            if (key is not null) return true;
        }
        return false;
    }

    private static string? ExtractPath(string? raw, bool command)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (s.Length == 0 || s[0] == '@') return null;
        if (s.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("ms-", StringComparison.OrdinalIgnoreCase)) return null;
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            s = end > 0 ? s[1..end] : s.Trim('"');
        }
        else if (command)
        {
            var dot = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (dot > 0) s = s[..(dot + 4)];
            else
            {
                var comma = s.IndexOf(',');
                if (comma > 0) s = s[..comma];
            }
        }
        else
        {
            var comma = s.IndexOf(',');
            if (comma > 0) s = s[..comma];
        }
        s = s.Trim().TrimEnd('.');
        if (s.Length == 0) return null;
        if (s.StartsWith("\\??\\", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        else if (s.StartsWith("\\\\?\\", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (s.StartsWith("\\SystemRoot\\", StringComparison.OrdinalIgnoreCase)) s = Path.Combine(windows, s["\\SystemRoot\\".Length..]);
        else if (s.StartsWith("SystemRoot\\", StringComparison.OrdinalIgnoreCase)) s = Path.Combine(windows, s["SystemRoot\\".Length..]);
        else if (s.Length > 1 && s[0] == '\\' && s[1] != '\\') s = Path.Combine(windows, s[1..]);
        if (s.Contains('%') || !Path.IsPathRooted(s) || s.StartsWith("\\\\")) return null;
        return s;
    }

    private static bool IsRemovable(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            return new DriveInfo(root).DriveType is DriveType.Removable or DriveType.CDRom or DriveType.Network;
        }
        catch { return false; }
    }

    private static bool MissingPath(string? raw, bool command, out bool removable)
    {
        removable = false;
        var path = ExtractPath(raw, command);
        if (path is null) return false;
        if (File.Exists(path) || Directory.Exists(path)) return false;
        removable = IsRemovable(path);
        return true;
    }

    private static bool MissingPath(string? raw, bool command = false)
    {
        var removable = false;
        return MissingPath(raw, command, out removable);
    }

    private static void ScanFileTypes(ScanContext c)
    {
        foreach (var root in ClassesRoots(c))
        {
            c.Token.ThrowIfCancellationRequested();
            using var classes = Open(root.Hive, root.Path);
            if (classes is null) continue;
            foreach (var ext in classes.GetSubKeyNames())
            {
                if (!ext.StartsWith('.') || ext.Length < 2) continue;
                using var extKey = Open(root.Hive, Join(root.Path, ext));
                if (extKey is null) continue;
                var progId = Value(extKey, null);
                if (!string.IsNullOrWhiteSpace(progId) && !ClassExists(c, progId))
                    c.AddValue("FileTypes", root.Hive, root.Label, Join(root.Path, ext), "",
                        "ProgID 不存在: " + progId);

                using var openWith = Open(root.Hive, Join(root.Path, ext + "\\OpenWithProgids"));
                if (openWith is not null)
                {
                    foreach (var name in openWith.GetValueNames())
                    {
                        if (name.Length > 0 && !ClassExists(c, name))
                            c.AddValue("FileTypes", root.Hive, root.Label, Join(root.Path, ext + "\\OpenWithProgids"), name,
                                "ProgID 不存在: " + name);
                    }
                }

                using var icon = Open(root.Hive, Join(root.Path, ext + "\\DefaultIcon"));
                var iconPath = icon is null ? null : Value(icon, null);
                if (MissingPath(iconPath, false, out var removable))
                    c.AddValue("FileTypes", root.Hive, root.Label, Join(root.Path, ext + "\\DefaultIcon"), "",
                        "图标路径不存在: " + iconPath, !removable, removable);
            }

            using var mime = Open(root.Hive, Join(root.Path, "MIME\\Database\\Content Type"));
            if (mime is not null)
            {
                foreach (var type in mime.GetSubKeyNames())
                {
                    using var typeKey = Open(root.Hive, Join(root.Path, "MIME\\Database\\Content Type\\" + type));
                    var extension = typeKey is null ? null : Value(typeKey, "Extension");
                    if (string.IsNullOrWhiteSpace(extension) || !extension.StartsWith('.')) continue;
                    if (ClassExists(c, extension)) continue;
                    c.AddValue("FileTypes", root.Hive, root.Label, Join(root.Path, "MIME\\Database\\Content Type\\" + type),
                        "Extension", "MIME 扩展名关联不存在: " + extension);
                }
            }
        }
    }

    private static void ScanApplicationPaths(ScanContext c)
    {
        foreach (var root in AppPathRoots(c))
        {
            using var appPaths = Open(root.Hive, root.Path);
            if (appPaths is null) continue;
            foreach (var name in appPaths.GetSubKeyNames())
            {
                using var key = Open(root.Hive, Join(root.Path, name));
                if (key is null) continue;
                var target = Value(key, null);
                if (MissingPath(target, false, out var removable))
                    c.AddValue("ApplicationPaths", root.Hive, root.Label, Join(root.Path, name), "",
                        "目标不存在: " + target, !removable, removable);
                var path = Value(key, "Path");
                if (MissingPath(path, false, out removable))
                    c.AddValue("ApplicationPaths", root.Hive, root.Label, Join(root.Path, name), "Path",
                        "目录不存在: " + path, !removable, removable);
            }
        }
    }

    private static void ScanUninstall(ScanContext c)
    {
        foreach (var root in UninstallRoots(c))
        {
            using var uninstall = Open(root.Hive, root.Path);
            if (uninstall is null) continue;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                using var key = Open(root.Hive, Join(root.Path, name));
                if (key is null) continue;
                var display = Value(key, "DisplayName");
                if (string.IsNullOrWhiteSpace(display)) continue;
                if (Dword(key, "SystemComponent") == 1) continue;
                if (!string.IsNullOrWhiteSpace(Value(key, "ParentKeyName"))) continue;
                var uninstallString = Value(key, "UninstallString") ?? Value(key, "QuietUninstallString");
                var location = Value(key, "InstallLocation");
                var icon = Value(key, "DisplayIcon");
                var uninstallMissing = MissingPath(uninstallString, true);
                var locationMissing = MissingPath(location, false);
                var iconMissing = MissingPath(icon, false);
                if (uninstallMissing && locationMissing && iconMissing)
                    c.AddKey("UninstallSection", root.Hive, root.Label, Join(root.Path, name),
                        "卸载目标不存在: " + display);
            }
        }
    }

    private static void ScanStartup(ScanContext c)
    {
        foreach (var root in RunRoots(c))
        {
            using var key = Open(root.Hive, root.Path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                var command = Value(key, name);
                if (!MissingPath(command, true, out var removable)) continue;
                c.AddValue("StartupProgram", root.Hive, root.Label, root.Path, name,
                    "启动目标不存在: " + command, !removable, removable);
            }
        }
    }

    private static void ScanFonts(ScanContext c)
    {
        var fonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        foreach (var root in LmRoots("Microsoft\\Windows NT\\CurrentVersion\\Fonts"))
        {
            using var key = Open(root.Hive, root.Path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                var file = Value(key, name);
                if (string.IsNullOrWhiteSpace(file)) continue;
                var full = Path.IsPathRooted(file) ? file : Path.Combine(fonts, file.Trim('"'));
                if (File.Exists(full)) continue;
                c.AddValue("Fonts", root.Hive, root.Label, root.Path, name, "字体文件不存在: " + file);
            }
        }
    }

    private static void ScanSharedDll(ScanContext c)
    {
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\SharedDLLs"))
        {
            using var key = Open(root.Hive, root.Path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                if (MissingPath(name, false, out var removable))
                {
                    c.AddValue("SharedDLL", root.Hive, root.Label, root.Path, name,
                        "共享文件不存在: " + name, !removable, removable);
                    continue;
                }
                if (key.GetValue(name) is int count && count == 0)
                    c.AddValue("SharedDLL", root.Hive, root.Label, root.Path, name, "共享计数为 0");
            }
        }
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved"))
        {
            using var key = Open(root.Hive, root.Path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0 || name.StartsWith("{")) continue;
                if (ClassExists(c, name)) continue;
                c.AddValue("SharedDLL", root.Hive, root.Label, root.Path, name, "Shell 扩展 CLSID 不存在: " + name);
            }
        }
    }

    private static void ScanHelpFiles(ScanContext c)
    {
        foreach (var relative in new[] { "Microsoft\\Windows\\Help", "Microsoft\\Windows\\Html Help" })
        {
            foreach (var root in LmRoots(relative))
            {
                using var key = Open(root.Hive, root.Path);
                if (key is null) continue;
                foreach (var name in key.GetValueNames())
                {
                    if (name.Length == 0) continue;
                    var path = Value(key, name);
                    if (!MissingPath(path, false, out var removable)) continue;
                    c.AddValue("HelpFiles", root.Hive, root.Label, root.Path, name,
                        "帮助文件不存在: " + path, !removable, removable);
                }
            }
        }
    }

    private static void ScanFirewall(ScanContext c)
    {
        foreach (var profile in new[] { "DomainProfile", "StandardProfile", "PublicProfile" })
        {
            var path = "SYSTEM\\CurrentControlSet\\Services\\SharedAccess\\Parameters\\FirewallPolicy\\" +
                       profile + "\\AuthorizedApplications\\List";
            using var key = Open(RegHiveKind.LocalMachine, path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0 || !MissingPath(name, false, out var removable)) continue;
                c.AddValue("Firewall", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", path, name,
                    "防火墙程序不存在: " + name, !removable, removable);
            }
        }
    }

    private static void ScanMru(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            foreach (var relative in new[]
            {
                "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\TypedPaths",
                "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\RunMRU",
                "Software\\Microsoft\\Windows\\CurrentVersion\\Applets\\Wordpad\\Recent File List",
                "Software\\Microsoft\\Windows\\CurrentVersion\\Applets\\Paint\\Recent File List"
            })
            {
                using var key = Open(user.Hive, Join(user.BasePath, relative));
                if (key is null) continue;
                foreach (var name in key.GetValueNames())
                {
                    if (name.Length == 0) continue;
                    var value = Value(key, name);
                    if (!MissingPath(value, false, out var removable)) continue;
                    c.AddValue("MRULists", user.Hive, user.Label, Join(user.BasePath, relative), name,
                        "历史目标不存在: " + value, !removable, removable);
                }
            }
        }
    }

    private static void ScanStartMenu(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            string? programs = null;
            using (var folders = Open(user.Hive, Join(user.BasePath,
                       "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Shell Folders")))
            {
                programs = folders is null ? null : Value(folders, "Programs");
            }
            foreach (var relative in new[]
            {
                "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MenuOrder\\Start Menu2\\Programs",
                "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MenuOrder\\Start Menu\\Programs"
            })
            {
                using var menu = Open(user.Hive, Join(user.BasePath, relative));
                if (menu is null) continue;
                foreach (var name in menu.GetSubKeyNames())
                {
                    if (programs is not null && Directory.Exists(Path.Combine(programs, name))) continue;
                    c.AddKey("StartMenu", user.Hive, user.Label, Join(user.BasePath, relative + "\\" + name),
                        "开始菜单文件夹不存在: " + name);
                }
            }
        }
    }

    private static void ScanSoundEvents(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var root = Join(user.BasePath, "AppEvents\\Schemes\\Apps");
            ScanSoundRoot(c, user, root, 0);
        }
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\AppEvents\\Schemes\\Apps"))
            ScanSoundRoot(c, new UserRoot(root.Hive, "", root.Label), root.Path, 0);
    }

    private static void ScanSoundRoot(ScanContext c, UserRoot user, string path, int depth)
    {
        if (depth > 3) return;
        using var key = Open(user.Hive, path);
        if (key is null) return;
        var current = Open(user.Hive, path + "\\.Current");
        if (current is not null)
        {
            var value = Value(current, null);
            if (MissingPath(value, false, out var removable))
                c.AddValue("SoundandAppEvents", user.Hive, user.Label, path + "\\.Current", "",
                    "声音文件不存在: " + value, !removable, removable);
        }
        foreach (var name in key.GetSubKeyNames())
        {
            if (name.Equals(".Current", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".Default", StringComparison.OrdinalIgnoreCase)) continue;
            ScanSoundRoot(c, user, path + "\\" + name, depth + 1);
        }
    }

    private static void ScanIeHistory(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var path = Join(user.BasePath, "Software\\Microsoft\\Internet Explorer\\TypedURLs");
            using var key = Open(user.Hive, path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                c.AddValue("IEUrlHistory", user.Hive, user.Label, path, name, Value(key, name) ?? "");
            }
        }
    }

    private static void ScanIfeo(ScanContext c)
    {
        const string path = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Image File Execution Options";
        using var root = Open(RegHiveKind.LocalMachine, path);
        if (root is null) return;
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = Open(RegHiveKind.LocalMachine, path + "\\" + name);
            if (key is null) continue;
            var debugger = Value(key, "Debugger");
            if (!MissingPath(debugger, true, out var removable)) continue;
            c.AddValue("IFEO", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", path + "\\" + name,
                "Debugger", "调试器不存在: " + debugger, !removable, removable);
        }
    }

    private static void ScanEmptyKeys(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var classesPath = Join(user.BasePath, "Software\\Classes");
            using var classes = Open(user.Hive, classesPath);
            if (classes is null) continue;
            var count = 0;
            foreach (var ext in classes.GetSubKeyNames())
            {
                if (!ext.StartsWith('.') || ext.Length < 2) continue;
                using var key = Open(user.Hive, Join(classesPath, ext));
                if (key is null || key.SubKeyCount > 0 || key.ValueCount > 0) continue;
                c.AddKey("EmptyKey", user.Hive, user.Label, Join(classesPath, ext), "空注册表键");
                if (++count >= 400) break;
            }
        }
    }

    private static void ScanSoftwareSection(ScanContext c)
    {
        foreach (var root in LmRoots("Microsoft\\Windows\\CurrentVersion\\Installer\\Folders"))
        {
            using var key = Open(root.Hive, root.Path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0 || !MissingPath(name, false, out var removable)) continue;
                c.AddValue("SoftwareSection", root.Hive, root.Label, root.Path, name,
                    "安装目录不存在: " + name, !removable, removable);
            }
        }
    }

    private static void ScanAppSettings(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var softwarePath = Join(user.BasePath, "Software");
            using var software = Open(user.Hive, softwarePath);
            if (software is null) continue;
            var count = 0;
            foreach (var name in software.GetSubKeyNames())
            {
                using var key = Open(user.Hive, Join(softwarePath, name));
                if (key is null) continue;
                string? bad = null;
                foreach (var valueName in new[] { "InstallPath", "InstallLocation", "Path", "ExePath", "DisplayIcon" })
                {
                    var value = Value(key, valueName);
                    if (MissingPath(value, false)) { bad = valueName + "=" + value; break; }
                }
                if (bad is null) continue;
                c.AddKey("App", user.Hive, user.Label, Join(softwarePath, name),
                    "应用程序路径失效: " + name + " (" + bad + ")");
                if (++count >= 500) break;
            }
        }
    }

    private static void ScanServices(ScanContext c)
    {
        const string rootPath = "SYSTEM\\CurrentControlSet\\Services";
        using var root = Open(RegHiveKind.LocalMachine, rootPath);
        if (root is null) return;
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = Open(RegHiveKind.LocalMachine, rootPath + "\\" + name);
            if (key is null) continue;
            var start = Dword(key, "Start");
            // 服务 DLL 与扩展 DLL 由 ServiceDll 分类负责；这里只看可执行映像，禁用服务（Start=4）跳过。
            if (start is >= 4) continue;
            var image = Value(key, "ImagePath");
            if (MissingPath(image, true, out var removable))
            {
                c.AddValue("Services", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", rootPath + "\\" + name,
                    "ImagePath", "服务程序不存在: " + image, !removable, removable);
            }
        }
    }

    /// <summary>服务/驱动的 Parameters\\ServiceDll 与 Extension（扩展 DLL 列表）指向的文件失效。</summary>
    private static void ScanServiceDll(ScanContext c)
    {
        const string rootPath = "SYSTEM\\CurrentControlSet\\Services";
        using var root = Open(RegHiveKind.LocalMachine, rootPath);
        if (root is null) return;
        foreach (var name in root.GetSubKeyNames())
        {
            var parametersPath = rootPath + "\\" + name + "\\Parameters";
            using var parameters = Open(RegHiveKind.LocalMachine, parametersPath);
            if (parameters is null) continue;

            var dll = Value(parameters, "ServiceDll");
            if (!string.IsNullOrWhiteSpace(dll) && MissingPath(dll, true, out var removable))
            {
                c.AddValue("ServiceDll", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", parametersPath,
                    "ServiceDll", "服务/驱动 DLL 不存在: " + dll, !removable, removable);
            }

            if (parameters.GetValue("Extension") is string[] extensions)
            {
                foreach (var item in extensions)
                {
                    if (string.IsNullOrWhiteSpace(item)) continue;
                    if (!MissingPath(item, true, out var extRemovable)) continue;
                    c.AddValue("ServiceDll", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", parametersPath,
                        "Extension", "服务扩展 DLL 不存在: " + item, !extRemovable, extRemovable);
                }
            }
        }
    }

    /// <summary>Installer\\Folders：值名是安装程序登记过的目录，目录已不存在即为卸载残留。</summary>
    private static void ScanInstallerFolders(ScanContext c)
    {
        foreach (var path in new[]
        {
            "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Installer\\Folders",
            "SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Installer\\Folders"
        })
        {
            using var key = Open(RegHiveKind.LocalMachine, path);
            if (key is null) continue;
            foreach (var directory in key.GetValueNames())
            {
                if (directory.Length == 0) continue;
                if (!MissingPath(directory, false, out var removable)) continue;
                c.AddValue("InstallerFolders", RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", path,
                    directory, "安装目录已不存在: " + directory, !removable, removable);
            }
        }
    }

    /// <summary>托盘/任务栏图标记录（HKCU\Control Panel\NotifyIconSettings）：同一程序出现多条即重复，指向的程序不存在即失效。</summary>
    private static void ScanTrayIcons(ScanContext c)
    {
        const string relative = "Control Panel\\NotifyIconSettings";
        foreach (var user in Users(c))
        {
            var path = Join(user.BasePath, relative);
            using var root = Open(user.Hive, path);
            if (root is null) continue;

            var entries = new List<(string SubKey, string Target, bool Exists)>();
            foreach (var sub in root.GetSubKeyNames())
            {
                c.Token.ThrowIfCancellationRequested();
                using var key = root.OpenSubKey(sub);
                if (key?.GetValue("ExecutablePath") is not string raw || raw.Length == 0) continue;
                var target = ExpandKnownFolderPath(raw);
                var exists = false;
                try { exists = File.Exists(target); } catch { }
                entries.Add((sub, target, exists));
            }

            // 指向已消失程序的记录：直接算失效。
            foreach (var entry in entries.Where(item => !item.Exists))
            {
                c.AddKey("TrayIcons", user.Hive, user.Label, Join(path, entry.SubKey),
                    Loc.Get("L.Registry.Tray.Stale") + ": " + entry.Target, true, false);
            }

            // 同一目标多条：保留字典序最小的一条（等价于“最新可用项”的稳定近似），其余算重复。
            foreach (var group in entries.Where(item => item.Exists).GroupBy(item => item.Target, StringComparer.OrdinalIgnoreCase))
            {
                var ordered = group.OrderBy(item => item.SubKey, StringComparer.Ordinal).ToList();
                if (ordered.Count <= 1) continue;
                var keep = ordered[0];
                foreach (var duplicate in ordered.Skip(1))
                {
                    c.AddKey("TrayIcons", user.Hive, user.Label, Join(path, duplicate.SubKey),
                        string.Format(Loc.Get("L.Registry.Tray.Duplicate"), group.Count()), true, false);
                }
            }
        }
    }

    /// <summary>NotifyIconSettings 的路径可能写成 {已知文件夹 GUID}\子路径，转成绝对路径后再判存在性/分组。</summary>
    private static string ExpandKnownFolderPath(string raw)
    {
        var text = raw.Trim();
        if (!text.StartsWith('{')) return text;
        var end = text.IndexOf('}');
        if (end <= 0) return text;
        var rest = text[(end + 1)..].TrimStart('\\');
        var folder = text[1..end].ToUpperInvariant() switch
        {
            "1AC14E77-02E7-4E5D-B744-2EB1AE5198B7" => Environment.GetFolderPath(Environment.SpecialFolder.System),
            "6D809377-6AF0-444B-8957-A3773F02200E" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "F1B32785-6FBA-4FCF-9D55-7B8E7F157091" => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "3EB685DB-65F9-4CF6-A03A-E3EF65729F3D" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "5E6C858F-0E22-4760-9AFE-EA3317B67173" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            _ => null,
        };
        return folder is null ? text : Path.Combine(folder, rest);
    }

    private static void ScanMuiCache(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            foreach (var relative in new[]
            {
                "Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\Shell\\MuiCache",
                "Software\\Microsoft\\Windows\\ShellNoRoam\\MUICache"
            })
            {
                var path = Join(user.BasePath, relative);
                using var key = Open(user.Hive, path);
                if (key is null) continue;
                foreach (var name in key.GetValueNames())
                {
                    if (name.Length == 0 || !MissingPath(name, false, out var removable)) continue;
                    c.AddValue("MUICache", user.Hive, user.Label, path, name,
                        "MUI 程序路径不存在: " + name, !removable, removable);
                }
            }
        }
    }

    private static void ScanActiveX(ScanContext c)
    {
        foreach (var root in ClassesRoots(c))
        {
            using var clsidRoot = Open(root.Hive, Join(root.Path, "CLSID"));
            if (clsidRoot is null) continue;
            foreach (var clsid in clsidRoot.GetSubKeyNames())
            {
                if (!clsid.StartsWith('{')) continue;
                var clsidPath = Join(root.Path, "CLSID\\" + clsid);
                using var key = Open(root.Hive, clsidPath);
                if (key is null) continue;
                foreach (var server in new[] { "InprocServer32", "LocalServer32", "InprocHandler32", "LocalServer", "InprocServer" })
                {
                    var path = clsidPath + "\\" + server;
                    using var serverKey = Open(root.Hive, path);
                    if (serverKey is null) continue;
                    var value = Value(serverKey, null);
                    if (!MissingPath(value, false, out var removable)) continue;
                    c.AddValue("Activex", root.Hive, root.Label, path, "",
                        "COM 组件文件不存在: " + value, !removable, removable);
                }
                var appId = Value(key, "AppID");
                if (!string.IsNullOrWhiteSpace(appId) && !AppIdExists(c, appId))
                    c.AddValue("Activex", root.Hive, root.Label, clsidPath, "AppID", "AppID 不存在: " + appId);
                var typeLib = Value(key, "TypeLib");
                if (!string.IsNullOrWhiteSpace(typeLib) && !ClassExists(c, "TypeLib\\" + typeLib))
                    c.AddValue("Activex", root.Hive, root.Label, clsidPath, "TypeLib", "TypeLib 不存在: " + typeLib);
            }
        }
    }

    /// <summary>兼容性助手 Store：值名就是曾运行过的程序完整路径，目标不存在即为孤儿记录。</summary>
    private static void ScanCompatAssistant(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var path = Join(user.BasePath,
                "Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Compatibility Assistant\\Store");
            using var key = Open(user.Hive, path);
            if (key is null) continue;
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0) continue;
                if (!MissingPath(name, false, out var removable)) continue;
                c.AddValue("CompatAssistant", user.Hive, user.Label, path, name,
                    "兼容性助手记录的目标已不存在: " + name, !removable, removable);
            }
        }
    }

    /// <summary>AppCompatFlags\Layers：值名是被套用兼容性设置的程序路径。</summary>
    private static void ScanCompatLayers(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var path = Join(user.BasePath, "Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers");
            ScanCompatLayersKey(c, user.Hive, user.Label, path);
        }
        foreach (var relative in new[]
        {
            "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers",
            "SOFTWARE\\WOW6432Node\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers"
        })
        {
            ScanCompatLayersKey(c, RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE", relative);
        }
    }

    private static void ScanCompatLayersKey(ScanContext c, RegHiveKind hive, string label, string path)
    {
        using var key = Open(hive, path);
        if (key is null) return;
        foreach (var name in key.GetValueNames())
        {
            if (name.Length == 0) continue;
            if (!MissingPath(name, false, out var removable)) continue;
            c.AddValue("CompatLayers", hive, label, path, name,
                "兼容性设置指向的程序已不存在: " + name, !removable, removable);
        }
    }

    /// <summary>FileExts\OpenWithProgids：ProgID 在 HKCR 里已不存在，说明注册它的程序被卸载了。</summary>
    private static void ScanOpenWith(ScanContext c)
    {
        foreach (var user in Users(c))
        {
            var root = Join(user.BasePath, "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FileExts");
            using var exts = Open(user.Hive, root);
            if (exts is null) continue;
            foreach (var ext in exts.GetSubKeyNames())
            {
                var keyPath = Join(root, ext + "\\OpenWithProgids");
                using var progids = Open(user.Hive, keyPath);
                if (progids is null) continue;
                foreach (var name in progids.GetValueNames())
                {
                    if (name.Length == 0) continue;
                    if (ClassExists(c, name)) continue;
                    c.AddValue("OpenWith", user.Hive, user.Label, keyPath, name,
                        "打开方式指向的 ProgID 已不存在: " + name);
                }
            }
        }
    }

    private static void ScanContextMenu(ScanContext c)
    {
        foreach (var root in ClassesRoots(c))
        {
            foreach (var basePath in new[]
            {
                "*", "Directory", "Directory\\Background", "Folder", "Drive", "lnkfile", "AllFilesystemObjects", "exefile"
            })
            {
                var path = Join(root.Path, basePath + "\\shellex\\ContextMenuHandlers");
                using var handlers = Open(root.Hive, path);
                if (handlers is null) continue;
                foreach (var handler in handlers.GetSubKeyNames())
                {
                    using var key = Open(root.Hive, path + "\\" + handler);
                    if (key is null) continue;
                    var clsid = Value(key, null) ?? Value(key, "CLSID");
                    if (string.IsNullOrWhiteSpace(clsid)) continue;
                    if (ClassExists(c, "CLSID\\" + clsid)) continue;
                    c.AddKey("ContextMenu", root.Hive, root.Label, path + "\\" + handler,
                        "右键菜单 CLSID 不存在: " + clsid);
                }
            }
        }
    }
}
