using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services;

public static class RegistryCleanerService
{
    public static readonly string[] CategoryKeys = RegistryScanner.Categories.Select(c => c.Key).ToArray();

    public static Task<List<RegistryIssue>> ScanAsync(IReadOnlyCollection<string> categories, RegistrySettings settings,
        IProgress<RegistryScanProgress>? progress = null, CancellationToken cancellationToken = default)
        => RegistryScanner.ScanAsync(categories, settings, progress, cancellationToken);

    public static async Task<RegistryCleanResult> CleanAsync(IReadOnlyList<RegistryIssue> issues, RegistrySettings settings,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (settings.CreateRestorePoint)
        {
            progress?.Report("创建系统还原点");
            var result = await ProcessRunner.RunAsync("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"Checkpoint-Computer -Description 'DeepSeekCHAN Registry Clean' -RestorePointType MODIFY_SETTINGS\"",
                cancellationToken);
            if (result.ExitCode != 0)
                throw new InvalidOperationException("无法创建系统还原点。请检查系统保护设置，或在设置中关闭“清理前创建还原点”。");
        }

        string? backupPath = null;
        if (settings.BackupBeforeClean)
        {
            progress?.Report("导出注册表备份");
            Directory.CreateDirectory(settings.BackupFolder);
            backupPath = Path.Combine(settings.BackupFolder, "registry-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".reg");
            await Task.Run(() => WriteBackup(issues, backupPath), cancellationToken);
        }

        var deleted = 0;
        var failed = 0;
        foreach (var issue in issues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (Delete(issue)) deleted++; else failed++;
            }
            catch { failed++; }
        }
        return new RegistryCleanResult(deleted, failed, backupPath, failed > 0);
    }

    private static bool Delete(RegistryIssue issue)
    {
        var hive = ToHive(issue.Hive);
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        if (issue.ValueName is null)
        {
            var parentPath = ParentOf(issue.KeyPath);
            using var parent = baseKey.OpenSubKey(parentPath, true);
            if (parent is null) return false;
            parent.DeleteSubKeyTree(LeafOf(issue.KeyPath), throwOnMissingSubKey: false);
            return true;
        }
        using var key = baseKey.OpenSubKey(issue.KeyPath, true);
        if (key is null) return false;
        key.DeleteValue(issue.ValueName, throwOnMissingValue: false);
        return true;
    }

    private static RegistryHive ToHive(RegHiveKind kind) => kind switch
    {
        RegHiveKind.CurrentUser => RegistryHive.CurrentUser,
        RegHiveKind.Users => RegistryHive.Users,
        _ => RegistryHive.LocalMachine,
    };

    private static string ParentOf(string path)
    {
        var index = path.LastIndexOf('\\');
        return index > 0 ? path[..index] : path;
    }

    private static string LeafOf(string path)
    {
        var index = path.LastIndexOf('\\');
        return index >= 0 ? path[(index + 1)..] : path;
    }

    private static void WriteBackup(IReadOnlyList<RegistryIssue> issues, string path)
    {
        var builder = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n");
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in issues)
        {
            var key = issue.HiveLabel + "|" + issue.KeyPath;
            if (!done.Add(key)) continue;
            AppendKey(builder, issue, 0);
        }
        File.WriteAllText(path, builder.ToString(), Encoding.Unicode);
    }

    private static void AppendKey(StringBuilder builder, RegistryIssue issue, int depth)
    {
        if (depth > 40) return;
        using var baseKey = RegistryKey.OpenBaseKey(ToHive(issue.Hive), RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(issue.KeyPath);
        if (key is null) return;
        builder.Append('[').Append(issue.HiveLabel).Append('\\').Append(issue.KeyPath).AppendLine("]");
        AppendValues(builder, key, issue.ValueName);
        foreach (var child in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(child);
            if (sub is null) continue;
            builder.AppendLine();
            builder.Append('[').Append(issue.HiveLabel).Append('\\').Append(issue.KeyPath).Append('\\').Append(child).AppendLine("]");
            AppendValues(builder, sub, null, child);
            AppendChildren(builder, issue, child, sub, depth + 1);
        }
        builder.AppendLine();
    }

    private static void AppendChildren(StringBuilder builder, RegistryIssue issue, string relative, RegistryKey key, int depth)
    {
        if (depth > 40) return;
        foreach (var child in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(child);
            if (sub is null) continue;
            var full = issue.KeyPath + "\\" + relative + "\\" + child;
            builder.AppendLine();
            builder.Append('[').Append(issue.HiveLabel).Append('\\').Append(full).AppendLine("]");
            AppendValues(builder, sub, null, child);
            AppendChildren(builder, issue, relative + "\\" + child, sub, depth + 1);
        }
    }

    private static void AppendValues(StringBuilder builder, RegistryKey key, string? onlyName, string? /*unused*/ label = null)
    {
        var names = onlyName is null ? key.GetValueNames() : new[] { onlyName };
        foreach (var name in names)
        {
            if (onlyName is not null && name.Length == 0 && onlyName != "") continue;
            try
            {
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is null && name.Length > 0) continue;
                var kind = name.Length == 0 ? key.GetValueKind("") : key.GetValueKind(name);
                builder.Append(name.Length == 0 ? "@" : "\"" + Escape(name) + "\"").Append('=');
                switch (kind)
                {
                    case RegistryValueKind.String:
                        builder.AppendLine("\"" + Escape(value as string ?? "") + "\"");
                        break;
                    case RegistryValueKind.ExpandString:
                        builder.Append("hex(2):").AppendLine(Hex(Encoding.Unicode.GetBytes((value as string ?? "") + "\0")));
                        break;
                    case RegistryValueKind.DWord:
                        builder.AppendLine("dword:" + ((value as int?) ?? 0).ToString("x8"));
                        break;
                    case RegistryValueKind.QWord:
                        builder.Append("hex(b):").AppendLine(Hex(BitConverter.GetBytes((long)(value ?? 0L))));
                        break;
                    case RegistryValueKind.MultiString:
                        builder.Append("hex(7):").AppendLine(Hex(Multi(value as string[])));
                        break;
                    case RegistryValueKind.Binary:
                        builder.Append("hex:").AppendLine(Hex(value as byte[] ?? []));
                        break;
                    default:
                        builder.AppendLine("hex:").AppendLine(Hex(value as byte[] ?? []));
                        break;
                }
            }
            catch { }
        }
    }

    private static byte[] Multi(string[]? values)
    {
        var bytes = new List<byte>();
        foreach (var value in values ?? [])
        {
            bytes.AddRange(Encoding.Unicode.GetBytes(value));
            bytes.Add(0); bytes.Add(0);
        }
        bytes.Add(0); bytes.Add(0);
        return bytes.ToArray();
    }

    private static string Hex(byte[] bytes) => string.Join(",", bytes.Select(b => b.ToString("x2")));
    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    public static async Task<ProcessResult> RestoreAsync(string regFile, CancellationToken cancellationToken = default)
        => await ProcessRunner.RunAsync("reg.exe", "import \"" + regFile + "\"", cancellationToken);
}
