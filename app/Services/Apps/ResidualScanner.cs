using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Apps;

public enum ResidueKind { Folder, Registry }

public sealed class ResidueItem
{
    public required ResidueKind Kind { get; init; }
    public required string DisplayPath { get; init; }
    public string FolderPath { get; init; } = "";
    public RegistryHive Hive { get; init; }
    public RegistryView View { get; init; }
    public string SubKey { get; init; } = "";
    public bool IsSelected { get; set; } = true;
    public string KindText => Kind == ResidueKind.Folder ? "文件夹" : "注册表";
}

public sealed class ResidueSnapshot
{
    public required string AppName { get; init; }
    public required IReadOnlyList<string> Folders { get; init; }
    public required IReadOnlyList<(RegistryHive Hive, RegistryView View, string SubKey)> RegistryKeys { get; init; }
}

public static class ResidualScanner
{
    private static readonly string[] RegistryRoots =
    [
        "SOFTWARE",
        @"SOFTWARE\WOW6432Node",
    ];

    public static ResidueSnapshot Capture(AppItem item)
    {
        var names = BuildNames(item);
        var folders = new List<string>();
        foreach (var path in BuildFolderCandidates(names, item.InstallLocation))
        {
            try
            {
                if (Directory.Exists(path) && !folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                    folders.Add(path);
            }
            catch { }
        }

        var keys = new List<(RegistryHive, RegistryView, string)>();
        if (item.Arp is { } arp)
        {
            keys.Add((arp.Hive, arp.View, arp.SubKey));
            foreach (var root in RegistryRoots)
            {
                keys.Add((arp.Hive, arp.View, root + @"\" + names.Name));
                if (names.Publisher.Length > 0)
                    keys.Add((arp.Hive, arp.View, root + @"\" + names.Publisher + @"\" + names.Name));
            }
        }
        foreach (var root in RegistryRoots)
        {
            keys.Add((RegistryHive.CurrentUser, RegistryView.Registry64, root + @"\" + names.Name));
            if (names.Publisher.Length > 0)
                keys.Add((RegistryHive.CurrentUser, RegistryView.Registry64, root + @"\" + names.Publisher + @"\" + names.Name));
        }

        var existing = keys
            .Distinct()
            .Where(key => RegistryExists(key.Item1, key.Item2, key.Item3))
            .ToList();
        return new ResidueSnapshot { AppName = item.Name, Folders = folders, RegistryKeys = existing };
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
        foreach (var key in snapshot.RegistryKeys)
        {
            if (!RegistryExists(key.Hive, key.View, key.SubKey)) continue;
            var hive = key.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
            var view = key.View == RegistryView.Registry32 ? "32" : "64";
            items.Add(new ResidueItem
            {
                Kind = ResidueKind.Registry,
                Hive = key.Hive,
                View = key.View,
                SubKey = key.SubKey,
                DisplayPath = $"Computer\\{hive}\\{key.SubKey} ({view} 位)",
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

        using var baseKey = RegistryKey.OpenBaseKey(item.Hive, item.View);
        baseKey.DeleteSubKeyTree(item.SubKey, throwOnMissingSubKey: false);
    }

    private static (string Name, string Publisher) BuildNames(AppItem item)
    {
        var name = Clean(item.Name);
        var publisher = Clean(item.Arp?.Publisher ?? "");
        if (publisher.Length < 3 || publisher.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            publisher = "";
        return (name, publisher);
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

    private static IEnumerable<string> BuildFolderCandidates((string Name, string Publisher) names, string installLocation)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(installLocation))
        {
            try { candidates.Add(Path.GetFullPath(installLocation.Trim().Trim('"'))); } catch { }
        }

        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (names.Publisher.Length > 0)
                candidates.Add(Path.Combine(root, names.Publisher, names.Name));
            candidates.Add(Path.Combine(root, names.Name));
        }

        return candidates.Where(path => IsSafeFolder(path));
    }

    private static bool IsSafeFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar); } catch { return false; }
        if (full.Length < 8) return false;
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        }.Where(root => !string.IsNullOrWhiteSpace(root))
         .Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar))
         .ToArray();
        return roots.Any(root => full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                 && full.Length > root.Length + 1);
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
}