using System.Text.RegularExpressions;

namespace DeepSeekCHAN.Services.Apps;

/// <summary>把注册表命令行、DisplayIcon 和服务 ImagePath 还原成可比较的路径证据。</summary>
public static class ResiduePathEvidence
{
    private static readonly Regex ExecutablePattern = new(
        @"^\s*(?<path>.*?\.(?:exe|dll|sys|com|bat|cmd))(?=\s|,|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string TryExtractExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var text = command.Trim();
        try { text = Environment.ExpandEnvironmentVariables(text); } catch { }
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0)
        {
            if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                text = Path.Combine(windows, text[@"\SystemRoot\".Length..]);
            else if (text.Equals(@"\SystemRoot", StringComparison.OrdinalIgnoreCase)) text = windows;
            else if (text.StartsWith("SystemRoot\\", StringComparison.OrdinalIgnoreCase))
                text = Path.Combine(windows, text["SystemRoot\\".Length..]);
        }

        if (text.StartsWith('"'))
        {
            var endQuote = text.IndexOf('"', 1);
            return (endQuote > 1 ? text[1..endQuote] : text.Trim('"')).Trim();
        }
        var match = ExecutablePattern.Match(text);
        if (match.Success) return match.Groups["path"].Value.Trim().Trim('"');
        // DisplayIcon 可能为 "path",0（没有引号路径）或裸路径，最后才按逗号截断。
        var comma = text.IndexOf(',');
        if (comma > 0) text = text[..comma];
        return text.Trim().Trim('"');
    }

    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var expanded = path.Trim().Trim('"');
        try { expanded = Environment.ExpandEnvironmentVariables(expanded); } catch { }
        return ResidualScanner.NormalizePath(expanded);
    }

    public static bool IsWithin(string candidate, string root)
    {
        var child = Normalize(candidate);
        var parent = Normalize(root);
        if (child.Length == 0 || parent.Length == 0) return false;
        if (child.Equals(parent, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>删除范围底线。发现规则与删除器都调用这里，防止把整个系统根/共享目录当残留。</summary>
public static class ResiduePolicy
{
    /// <summary>
    /// approvedProductSubtree 只能由扫描器在核实“Common Files 下这个直属目录属于当前产品/厂商”后写入待删对象。
    /// 它是具体的厂商子目录，绝不是 Common Files 本身；这样共享目录仍默认受保护。
    /// </summary>
    public static bool IsSafeFolder(string? path, string? approvedProductSubtree = null) => IsSafePath(path, folder: true, approvedProductSubtree);

    public static bool IsSafeFile(string? path) => IsSafePath(path, folder: false);

    private static bool IsSafePath(string? raw, bool folder, string? approvedProductSubtree = null)
    {
        var full = ResiduePathEvidence.Normalize(raw);
        if (full.Length == 0 || !Path.IsPathRooted(full)) return false;
        var root = Path.GetPathRoot(full) ?? "";
        if (root.Length == 0 || full.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;

        var windows = ResiduePathEvidence.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (windows.Length > 0 && ResiduePathEvidence.IsWithin(full, windows)) return false;

        var drive = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(drive))
        {
            foreach (var special in new[] { "$Recycle.Bin", "System Volume Information" })
            {
                if (ResiduePathEvidence.IsWithin(full, Path.Combine(drive, special))) return false;
            }
        }

        var programFiles = ResiduePathEvidence.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var programFilesX86 = ResiduePathEvidence.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var programData = ResiduePathEvidence.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        foreach (var baseDir in new[] { programFiles, programFilesX86 })
        {
            if (baseDir.Length == 0) continue;
            foreach (var shared in new[] { "WindowsApps", "Common Files", "Internet Explorer", "Windows Defender", "Windows NT" })
            {
                var sharedPath = Path.Combine(baseDir, shared);
                if (!ResiduePathEvidence.IsWithin(full, sharedPath)) continue;
                // 只有扫描器基于产品归属证据选出的、直接位于 Common Files 下的专属厂商子目录可以放行；
                // Common Files 本身、其他共享子树和任意未带归属信息的路径仍然拒绝。
                if (shared == "Common Files" && IsApprovedCommonVendorSubtree(full, approvedProductSubtree, sharedPath)) continue;
                return false;
            }
        }
        if (programData.Length > 0)
        {
            foreach (var shared in new[] { @"Microsoft\Windows", @"Microsoft\Windows Defender", @"Microsoft\Windows NT", "Package Cache" })
                if (ResiduePathEvidence.IsWithin(full, Path.Combine(programData, shared))) return false;
        }

        var protectedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Protect(string? p)
        {
            var n = ResiduePathEvidence.Normalize(p);
            if (n.Length > 0) protectedExact.Add(n);
        }
        Protect(programFiles);
        Protect(programFilesX86);
        Protect(programData);
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));
        Protect(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));
        Protect(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"));
        if (programData.Length > 0) Protect(Path.Combine(programData, "Microsoft"));
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Protect(Path.Combine(localAppData, "Temp"));
        Protect(Path.Combine(localAppData, "Programs"));
        Protect(Path.Combine(localAppData, "Packages"));
        Protect(Path.Combine(localAppData, "Microsoft", "Windows"));
        Protect(Path.Combine(roamingAppData, "Microsoft", "Windows"));
        Protect(Path.Combine(roamingAppData, "Microsoft", "Internet Explorer"));

        if (protectedExact.Contains(full.TrimEnd('\\'))) return false;

        // 残留对象必须是可枚举的实际对象；同一条规则既用于发现也用于真正删除前的再次检查。
        return folder ? Directory.Exists(full) : File.Exists(full);
    }

    private static bool IsApprovedCommonVendorSubtree(string full, string? approved, string commonFiles)
    {
        var vendor = ResiduePathEvidence.Normalize(approved);
        if (vendor.Length == 0 || !ResiduePathEvidence.IsWithin(full, vendor)) return false;
        var normalizedCommon = ResiduePathEvidence.Normalize(commonFiles);
        var parent = ResiduePathEvidence.Normalize(Path.GetDirectoryName(vendor));
        if (parent.Length == 0 || !parent.Equals(normalizedCommon, StringComparison.OrdinalIgnoreCase)) return false;
        if (vendor.Equals(normalizedCommon, StringComparison.OrdinalIgnoreCase)) return false;
        var name = Path.GetFileName(vendor);
        if (name.Length == 0) return false;
        var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Windows", "System", "Shared", "Common", "Temp", "Temporary", "Programs", "Packages", "Services",
        };
        return !generic.Contains(name.Trim());
    }
}
