using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Apps;

public enum ResidueKind { Folder, File, Registry, RegistryValue, AppxPackage }

/// <summary>残留对象来自哪条发现规则。删除器只按对象类型执行，不按来源猜测路径。</summary>
public enum ResidueSource
{
    Unknown,
    InstallLocation,
    DataDirectory,
    Shortcut,
    UninstallEntry,
    ApplicationRegistry,
    AppPaths,
    Service,
    FileAssociation,
    ContextMenu,
    Notification,
    CompatibilityAssistant,
    SharedVendorDirectory,
    ComServer,
    ShellExtension,
    AppxPackage,
}

public enum ResidueConfidence { High, Medium }

/// <summary>
/// 一个已通过存在性复检的待清理对象。Capture 阶段保存候选，Scan 阶段重新检查，
/// 因而卸载程序已经删掉的项不会再出现在结果里。
/// </summary>
public sealed class ResidueItem
{
    public required ResidueKind Kind { get; init; }
    public required string DisplayPath { get; init; }
    public string FolderPath { get; init; } = "";
    /// <summary>仅扫描器核实过的厂商专属目录可非空；删除 Common Files 内子项时作为范围批准凭据。</summary>
    public string OwnershipRoot { get; init; } = "";
    public string FilePath { get; init; } = "";
    /// <summary>AppX 应用包的 PackageFullName；只有 <see cref="ResidueKind.AppxPackage"/> 使用。</summary>
    public string PackageFullName { get; init; } = "";
    /// <summary>卸载完成后仍保留的应用包注册；注销时允许其内容目录仍在（例如被锁文件尚待重启释放）。</summary>
    public bool AppxRetainedAfterUninstall { get; init; }
    public RegistryHive Hive { get; init; }
    public RegistryView View { get; init; }
    public string SubKey { get; init; } = "";
    public string ValueName { get; init; } = "";
    public ResidueSource Source { get; init; }
    public ResidueConfidence Confidence { get; init; } = ResidueConfidence.High;
    public string Reason { get; init; } = "";
    public string OwnerId { get; init; } = "";
    public string OwnerName { get; init; } = "";
    /// <summary>强制卸载必须处理的对象（安装位置、ARP 本体）；普通残留仍可由用户选择。</summary>
    public bool IsRequired { get; init; }
    public bool IsSelected { get; set; } = true;

    public string KindText => Kind switch
    {
        ResidueKind.Folder => Loc.Get("L.Apps.ResidueKindFolder"),
        ResidueKind.File => Loc.Get("L.Apps.ResidueKindFile"),
        ResidueKind.Registry => Loc.Get("L.Apps.ResidueKindRegistry"),
        ResidueKind.AppxPackage => Loc.Get("L.Apps.ResidueKindAppxPackage"),
        _ => Loc.Get("L.Apps.ResidueKindValue"),
    };

    /// <summary>对话框里显示成「[类型] 路径」。</summary>
    public string Label => "[" + KindText + "] " + DisplayPath;

    /// <summary>把依据展示给用户，避免把启发式命中伪装成确定事实。</summary>
    public string Detail
    {
        get
        {
            var confidence = Loc.Get(Confidence == ResidueConfidence.High ? "L.Apps.ResidueEvidenceHigh" : "L.Apps.ResidueEvidenceReview");
            return string.IsNullOrWhiteSpace(Reason) ? confidence : confidence + " · " + Reason;
        }
    }
}

// ShellLink 的只读最小投影：仅 Load + GetPath，不调用目标程序，也不修改快捷方式。
[ComImport, Guid("00021401-0000-0000-C000-000000000046")]
internal class ShellLink { }

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
internal interface IShellLinkW
{
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
internal interface IPersistFile
{
    void GetClassID(out Guid pClassID);
    [PreserveSig] int IsDirty();
    void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
}

/// <summary>
/// 卸载前抓取的候选及其复检结果。旧的四个列表继续保留，供诊断入口和已有调用方读取；
/// 新界面与删除器使用 Candidates，其中包含来源、置信度和所属应用。
/// </summary>
public sealed class ResidueSnapshot
{
    public required string AppName { get; init; }
    public string OwnerId { get; init; } = "";
    public required IReadOnlyList<string> Folders { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public required IReadOnlyList<(RegistryHive Hive, RegistryView View, string SubKey)> RegistryKeys { get; init; }
    public required IReadOnlyList<(RegistryHive Hive, RegistryView View, string SubKey, string ValueName)> RegistryValues { get; init; }
    public IReadOnlyList<ResidueItem> Candidates { get; init; } = Array.Empty<ResidueItem>();
}

/// <summary>
/// 卸载残留发现。流程借鉴 Geek Uninstaller 1.6.1 的普通扫描器：
/// 安装位置存在即入队、Shell 数据目录有限层匹配、快捷方式解析、注册表规则化遍历与受保护子树剪枝。
/// 与 Geek 一样只生成“对象”，不在这里直接删除；实际删除交给 ResidueRemovalEngine。
/// </summary>
public static partial class ResidualScanner
{
    internal sealed record ResidueTarget(
        string OwnerId,
        string Name,
        string Publisher,
        string InstallLocation,
        IReadOnlyList<string> ExeNames,
        RegistryHive Hive,
        RegistryView View,
        string ArpSubKey,
        string InfoUrl);

    private static readonly Regex VersionSuffix = new(
        @"\s+v?\d+(?:\.\d+)+.*$|\s+v?\d{4}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec.exe", "rundll32.exe", "regsvr32.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
        "wscript.exe", "cscript.exe", "explorer.exe", "services.exe", "svchost.exe", "setup.exe",
        "install.exe", "installer.exe", "update.exe", "updater.exe", "uninstall.exe", "uninstaller.exe",
        "unins000.exe", "unins001.exe", "helper.exe", "launcher.exe", "crashreporter.exe", "crashpad_handler.exe",
        "dotnet.exe", "java.exe", "javaw.exe", "conhost.exe", "rundll32.exe",
    };

    private static readonly HashSet<string> GenericProductAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "application", "program", "software", "client", "desktop", "launcher", "helper", "service",
        "runtime", "update", "updater", "setup", "installer", "system", "windows", "microsoft", "common",
    };

    private static readonly HashSet<string> ReservedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "windowsapps", "system32", "syswow64", "temp", "tmp", "programs",
        "program files", "program files (x86)", "common files", "packages", "system volume information",
        "$recycle.bin", "users", "programdata", "appdata", "local", "roaming", "locallow", "desktop",
        "documents", "start menu", "sendto", "default", "public", "all users", "default user",
    };

    private static readonly HashSet<string> ProtectedMicrosoftChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Office", "VisualStudio", "Windows NT", "Internet Explorer", "Windows Defender",
        "Windows Mail", "Windows Media Player", "Windows Photo Viewer", "AppCompatFlags",
        "Active Setup", "SystemCertificates", "Cryptography", "Crypto", "Policies", "Windows Search",
    };

    public static ResidueSnapshot Capture(AppItem item) => Capture(item, CancellationToken.None);

    public static ResidueSnapshot Capture(AppItem item, CancellationToken cancellationToken)
    {
        var arp = item.Arp;
        return CaptureCore(new ResidueTarget(
            item.Id,
            item.Name,
            arp?.Publisher ?? "",
            item.InstallLocation,
            BuildExeNames(item),
            arp?.Hive ?? RegistryHive.LocalMachine,
            arp?.View ?? RegistryView.Registry64,
            arp?.SubKey ?? "",
            arp?.UrlInfoAbout ?? ""), cancellationToken);
    }

    /// <summary>测试/诊断入口：只读扫描，不执行删除。</summary>
    public static IReadOnlyList<ResidueItem> ProbeForTest(string name, string publisher, string installLocation, string? displayIcon,
        bool afterUninstall = false)
    {
        var exeNames = new List<string>();
        AddExecutableName(exeNames, displayIcon);
        var target = new ResidueTarget("probe", name, publisher, installLocation, exeNames,
            RegistryHive.LocalMachine, RegistryView.Registry64, "", "");
        var snapshot = CaptureCore(target, CancellationToken.None);
        return afterUninstall ? ScanAfterUninstall(snapshot) : Scan(snapshot);
    }

    /// <summary>抓取并立即复检，等价于 Capture 后 Scan。</summary>
    public static IReadOnlyList<ResidueItem> CaptureAndScan(AppItem item, CancellationToken cancellationToken = default)
        => Scan(Capture(item, cancellationToken), cancellationToken);

    internal static ResidueSnapshot CaptureCore(ResidueTarget item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var collector = new CandidateCollector();
        var plan = new ScanPlan(item);
        var install = NormalizePath(item.InstallLocation);

        // 1. Geek 的文件阶段顺序：先验证安装位置本身，再做数据目录、快捷方式与注册表。
        DiscoverInstallLocation(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverEmptyVendorContainers(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverDataFolders(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverSharedVendorFolders(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverShortcuts(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverEmptyShortcutVendorContainers(plan, collector, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DiscoverRegistry(plan, collector, cancellationToken);

        var candidates = collector.Items;
        return new ResidueSnapshot
        {
            AppName = item.Name,
            OwnerId = item.OwnerId,
            Candidates = candidates,
            Folders = candidates.Where(x => x.Kind == ResidueKind.Folder).Select(x => x.FolderPath).ToList(),
            Files = candidates.Where(x => x.Kind == ResidueKind.File).Select(x => x.FilePath).ToList(),
            RegistryKeys = candidates.Where(x => x.Kind == ResidueKind.Registry)
                .Select(x => (x.Hive, x.View, x.SubKey)).ToList(),
            RegistryValues = candidates.Where(x => x.Kind == ResidueKind.RegistryValue)
                .Select(x => (x.Hive, x.View, x.SubKey, x.ValueName)).ToList(),
        };
    }

    public static IReadOnlyList<ResidueItem> Scan(ResidueSnapshot snapshot) => Scan(snapshot, CancellationToken.None);

    public static IReadOnlyList<ResidueItem> Scan(ResidueSnapshot snapshot, CancellationToken cancellationToken)
        => Scan(snapshot, cancellationToken, appxAfterUninstall: false);

    /// <summary>卸载已成功后复检：仍注册的同身份应用包即属于残留，无论其内容目录是否还在。</summary>
    public static IReadOnlyList<ResidueItem> ScanAfterUninstall(ResidueSnapshot snapshot, CancellationToken cancellationToken = default)
        => Scan(snapshot, cancellationToken, appxAfterUninstall: true);

    private static IReadOnlyList<ResidueItem> Scan(ResidueSnapshot snapshot, CancellationToken cancellationToken, bool appxAfterUninstall)
    {
        var items = new List<ResidueItem>();
        if (snapshot.Candidates.Count > 0)
        {
            foreach (var candidate in snapshot.Candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.Kind == ResidueKind.AppxPackage)
                {
                    // 捕获时仍注册的稀疏应用扩展可能是正常组件；只有复检确认外部内容目录已消失，
                    // 且用户仍保留包注册时才转为残留对象。卸载后包注册残留因此也能被发现。
                    var retained = RefreshAppxPackageCandidate(candidate, appxAfterUninstall);
                    if (retained != null) items.Add(retained);
                    continue;
                }
                if (StillExists(candidate)) items.Add(candidate);
            }
            return items;
        }

        // 兼容手工构造的旧快照/测试夹具。
        foreach (var folder in snapshot.Folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder) || !ResiduePolicy.IsSafeFolder(folder)) continue;
            items.Add(LegacyItem(snapshot, ResidueKind.Folder, folder, folderPath: folder));
        }
        foreach (var file in snapshot.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(file) || !ResiduePolicy.IsSafeFile(file)) continue;
            items.Add(LegacyItem(snapshot, ResidueKind.File, file, filePath: file));
        }
        foreach (var key in snapshot.RegistryKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RegistryExists(key.Hive, key.View, key.SubKey)) continue;
            items.Add(LegacyItem(snapshot, ResidueKind.Registry, RegistryDisplayPath(key.Hive, key.View, key.SubKey),
                hive: key.Hive, view: key.View, subKey: key.SubKey));
        }
        foreach (var value in snapshot.RegistryValues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RegistryValueExists(value.Hive, value.View, value.SubKey, value.ValueName)) continue;
            items.Add(LegacyItem(snapshot, ResidueKind.RegistryValue,
                RegistryDisplayPath(value.Hive, value.View, value.SubKey) + " :: " + value.ValueName,
                hive: value.Hive, view: value.View, subKey: value.SubKey, valueName: value.ValueName));
        }
        return items;
    }

    private static ResidueItem LegacyItem(ResidueSnapshot snapshot, ResidueKind kind, string display,
        string folderPath = "", string filePath = "", RegistryHive hive = default, RegistryView view = default,
        string subKey = "", string valueName = "") => new()
    {
        Kind = kind, DisplayPath = display, FolderPath = folderPath, FilePath = filePath,
        Hive = hive, View = view, SubKey = subKey, ValueName = valueName,
        Source = ResidueSource.Unknown, OwnerId = snapshot.OwnerId, OwnerName = snapshot.AppName,
    };

    /// <summary>同步兼容入口：走新执行器，失败时抛出异常而不是静默返回。</summary>
    public static void Delete(ResidueItem item) => ResidueRemovalEngine.Remove(item);

    private static bool StillExists(ResidueItem item) => item.Kind switch
    {
        ResidueKind.Folder => Directory.Exists(item.FolderPath) && ResiduePolicy.IsSafeFolder(item.FolderPath, item.OwnershipRoot),
        ResidueKind.File => File.Exists(item.FilePath) && ResiduePolicy.IsSafeFile(item.FilePath),
        ResidueKind.Registry => RegistryExists(item.Hive, item.View, item.SubKey),
        ResidueKind.RegistryValue => RegistryValueExists(item.Hive, item.View, item.SubKey, item.ValueName),
        ResidueKind.AppxPackage => IsStaleRegisteredAppxPackage(item.PackageFullName),
        _ => false,
    };

    private static void DiscoverInstallLocation(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var install = plan.InstallLocation;
        if (install.Length == 0) return;
        if (Directory.Exists(install))
        {
            if (!ResiduePolicy.IsSafeFolder(install))
            {
                // 安装位置本身若是盘符、Windows 或已知共享根，拒绝把它当删除对象；不阻断其它扫描。
                return;
            }
            output.Add(plan.Item(ResidueKind.Folder, install, ResidueSource.InstallLocation,
                ResidueConfidence.High, "卸载项记录的安装目录仍存在", folderPath: install, required: true));
            AddDedicatedVendorContainer(plan, output, install);
        }
        else if (File.Exists(install))
        {
            output.Add(plan.Item(ResidueKind.File, install, ResidueSource.InstallLocation,
                ResidueConfidence.High, "卸载项记录的安装文件仍存在", filePath: install, required: true));
        }
    }

    /// <summary>
    /// 有些厂商把单个产品放在 Program Files 下以厂商命名的独占目录里。只有父目录名确属本厂商、
    /// 且它当前唯一的内容就是本安装目录时才把父目录也列为候选；不泛化删除共享厂商目录。
    /// </summary>
    private static void AddDedicatedVendorContainer(ScanPlan plan, CandidateCollector output, string install)
    {
        var current = install;
        for (var depth = 0; depth < 2; depth++)
        {
            string? rawParent;
            try { rawParent = Path.GetDirectoryName(current); }
            catch { break; }
            if (string.IsNullOrWhiteSpace(rawParent)) break;
            var parent = NormalizePath(rawParent);
            if (parent.Length == 0 || !IsOwnedVendorName(plan, Path.GetFileName(parent))) break;
            if (!ResiduePolicy.IsSafeFolder(parent)) break;
            try
            {
                // 只接受“独占容器”：只含当前一个子目录，且父目录本身不是重解析点。
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) break;
                var entries = Directory.GetFileSystemEntries(parent);
                if (entries.Length != 1 || !NormalizePath(entries[0]).Equals(NormalizePath(current), StringComparison.OrdinalIgnoreCase)) break;
            }
            catch { break; }
            output.Add(plan.Item(ResidueKind.Folder, parent, ResidueSource.InstallLocation,
                ResidueConfidence.Medium, "安装目录位于以本厂商命名的独占父目录内，父目录当前只包含该安装目录",
                folderPath: parent));
            current = parent;
        }
    }

    /// <summary>安装目录已经消失后，补查遗留的空厂商容器；只认现为空目录的直属品牌名。</summary>
    private static void DiscoverEmptyVendorContainers(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        var install = plan.InstallLocation;
        if (install.Length == 0 || Directory.Exists(install) || File.Exists(install)) return;
        var current = install;
        for (var depth = 0; depth < 2; depth++)
        {
            token.ThrowIfCancellationRequested();
            string? rawParent;
            try { rawParent = Path.GetDirectoryName(current); }
            catch { break; }
            if (string.IsNullOrWhiteSpace(rawParent)) break;
            var parent = NormalizePath(rawParent);
            if (parent.Length == 0 || !IsOwnedVendorName(plan, Path.GetFileName(parent))) break;
            if (Directory.Exists(parent) && ResiduePolicy.IsSafeFolder(parent))
            {
                try
                {
                    if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) == 0
                        && Directory.GetFileSystemEntries(parent).Length == 0)
                    {
                        output.Add(plan.Item(ResidueKind.Folder, parent, ResidueSource.InstallLocation,
                            ResidueConfidence.Medium, "卸载项记录的安装目录已消失，遗留的直属厂商父目录现为空目录",
                            folderPath: parent));
                    }
                }
                catch { }
            }
            if (!Directory.Exists(parent)) break;
            current = parent;
        }
    }

    /// <summary>
    /// 枚举当前用户的 Shell 数据根：文档、Roaming、Local、LocalLow 与 ProgramData。
    /// 不把 Program Files 或所有用户配置目录当名称搜索根；安装位置只按 ARP 记录精确验证。
    /// </summary>
    private static void DiscoverDataFolders(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        if (plan.ProductAliases.Count == 0) return;
        foreach (var root in GetDataRoots())
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            string[] entries;
            try { entries = Directory.GetDirectories(root); }
            catch { continue; }

            var exact = new List<string>();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                if (IsReservedDirectoryName(name)) continue;
                if (plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, name))) exact.Add(entry);
            }

            // 精确层优先：命中即采用，不再对同一根做模糊匹配。
            if (exact.Count > 0)
            {
                foreach (var directory in exact)
                {
                    AddDataFolder(output, plan, directory, ResidueConfidence.High, "数据目录名与产品名精确匹配");
                }
                continue;
            }

            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var vendorName = Path.GetFileName(entry);
                if (IsReservedDirectoryName(vendorName)) continue;
                // 特殊保护：Origin 不能被含有 Origins 的显示名模糊吞掉。
                if (vendorName.Equals("Origin", StringComparison.OrdinalIgnoreCase)
                    && plan.ProductAliases.Any(a => a.Contains("Origins", StringComparison.OrdinalIgnoreCase))) continue;
                if (!plan.ProductAliases.Any(alias => IsFuzzyNameMatch(alias, vendorName))) continue;

                // 厂商直属目录：例如产品 “Thunder” 的 ProgramData\Thunder Network。
                // 名称必须由自有产品别名开头，其余部分只能是常见企业/业务后缀，不能是任意包含关系。
                if (IsOwnedVendorName(plan, vendorName))
                {
                    AddDataFolder(output, plan, entry, ResidueConfidence.Medium,
                        "数据根下的直属厂商目录名由本产品名加常见企业后缀组成，整目录归属该产品");
                    continue;
                }

                string[] children;
                try { children = Directory.GetDirectories(entry); }
                catch { continue; }
                foreach (var child in children)
                {
                    token.ThrowIfCancellationRequested();
                    var childName = Path.GetFileName(child);
                    if (vendorName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                        && ProtectedMicrosoftChildren.Contains(childName)) continue;
                    if (plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, childName) || IsFuzzyNameMatch(alias, childName)))
                    {
                        AddDataFolder(output, plan, child, ResidueConfidence.Medium,
                            "数据目录按“厂商目录/产品目录”有限下钻匹配");
                    }
                }
            }
        }
    }

    private static void AddDataFolder(CandidateCollector output, ScanPlan plan, string path,
        ResidueConfidence confidence, string reason)
    {
        if (!ResiduePolicy.IsSafeFolder(path)) return;
        output.Add(plan.Item(ResidueKind.Folder, path, ResidueSource.DataDirectory, confidence, reason, folderPath: path));
    }

    private static readonly HashSet<string> VendorSuffixWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "network", "networks", "software", "technology", "technologies", "tech", "system", "systems",
        "corporation", "corp", "inc", "incorporated", "ltd", "limited", "company", "co", "group",
        "studio", "studios", "entertainment", "interactive", "digital", "media", "solutions", "services",
        "labs", "laboratory", "laboratories", "international", "global", "holdings", "games", "gaming",
        "软件", "网络", "科技", "技术", "有限公司", "官方", "客户端",
    };

    /// <summary>由产品别名 + 有限企业后缀构成的直属厂商目录名；不是任意模糊包含匹配。</summary>
    private static bool IsOwnedVendorName(ScanPlan plan, string directoryName)
    {
        var name = directoryName.Trim();
        if (name.Length == 0 || IsReservedDirectoryName(name)) return false;
        foreach (var alias in plan.ProductAliases)
        {
            var prefix = alias.Trim();
            if (prefix.Length < 2) continue;
            var normalizedName = NormalizeNameKey(name);
            var normalizedPrefix = NormalizeNameKey(prefix);
            if (normalizedName.Equals(normalizedPrefix, StringComparison.Ordinal)) return true;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var remainder = name[prefix.Length..];
            // Latin 品牌要求词边界；中文品牌可直接跟企业后缀。
            if (char.IsLetterOrDigit(prefix[^1]) && prefix[^1] < 128 && remainder.Length > 0 && char.IsLetterOrDigit(remainder[0])) continue;
            var words = Regex.Matches(remainder, @"[\p{L}\p{N}]+").Select(m => m.Value).ToList();
            if (words.Count == 0 || words.Count > 2) continue;
            if (words.All(word => VendorSuffixWords.Contains(word))) return true;
        }
        return false;
    }

    private static void DiscoverSharedVendorFolders(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var common = Path.Combine(programFiles, "Common Files");
            if (!Directory.Exists(common)) continue;
            string[] entries;
            try { entries = Directory.GetDirectories(common); }
            catch { continue; }
            foreach (var vendor in entries)
            {
                token.ThrowIfCancellationRequested();
                var vendorName = Path.GetFileName(vendor);
                var owned = plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, vendorName)) || IsOwnedVendorName(plan, vendorName);
                if (!owned) continue;
                try
                {
                    var attributes = File.GetAttributes(vendor);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                var normalized = NormalizePath(vendor);
                if (!ResiduePolicy.IsSafeFolder(normalized, normalized)) continue;
                output.Add(plan.Item(ResidueKind.Folder, normalized, ResidueSource.SharedVendorDirectory,
                    ResidueConfidence.Medium, "Common Files 下存在以本产品/厂商命名的直属专属目录；只对该厂商目录授予删除范围，不触碰 Common Files 或其他共享组件",
                    folderPath: normalized, ownershipRoot: normalized));
            }
        }
    }

    /// <summary>
    /// 参与名称匹配的 Shell 数据根。LocalLow 也是低完整性进程实际写入的用户数据位置
    /// （例如迅雷卸载后遗留的 LocalLow\Thunder Network）；根自身受 ResiduePolicy 保护。
    /// </summary>
    internal static IReadOnlyList<string> GetDataRoots()
    {
        var roots = new List<string>();
        void Add(string path)
        {
            var normalized = NormalizePath(path);
            if (normalized.Length == 0) return;
            if (!roots.Contains(normalized, StringComparer.OrdinalIgnoreCase)) roots.Add(normalized);
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile)) Add(Path.Combine(userProfile, "AppData", "LocalLow"));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        var drive = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(drive))
        {
            // 极少数服务账户拿不到 KnownFolder 时，仍显式纳入系统盘的 ProgramData。
            if (!roots.Any(r => r.EndsWith("\\ProgramData", StringComparison.OrdinalIgnoreCase)))
                Add(Path.Combine(drive, "ProgramData"));
        }
        return roots;
    }

    internal static string NormalizePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (text.Length == 0) return "";
        try
        {
            var full = Path.GetFullPath(text);
            var root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }
        catch { return ""; }
    }

    private static IReadOnlyList<string> BuildExeNames(AppItem item)
    {
        var result = new List<string>();
        foreach (var raw in new[] { item.Arp?.DisplayIcon, item.Arp?.UninstallString, item.Arp?.QuietUninstallString })
            AddExecutableName(result, raw);
        return result;
    }

    internal static void AddExecutableName(ICollection<string> result, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var file = Path.GetFileName(ResiduePathEvidence.TryExtractExecutable(raw));
        if (file.Length == 0) file = Path.GetFileName(raw.Trim().Trim('"').Split(',')[0].Trim());
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        if (GenericExeNames.Contains(file)) return;
        if (!result.Contains(file, StringComparer.OrdinalIgnoreCase)) result.Add(file);
    }

    internal static bool IsStrongNameMatch(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        if (left.Trim().Equals(right.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        var a = NormalizeNameKey(left);
        var b = NormalizeNameKey(right);
        return a.Length >= 2 && a.Equals(b, StringComparison.Ordinal);
    }

    /// <summary>
    /// Geek 的模糊层是带长度门槛的双向包含，用词缀式名称容纳“Chrome / Google Chrome”。
    /// 这里只用于选择待核对的数据目录候选，并要求较短方至少 4 字符且满足长度比例或完整词元包含。
    /// </summary>
    internal static bool IsFuzzyNameMatch(string alias, string entry)
    {
        var a = NormalizeNameKey(alias);
        var b = NormalizeNameKey(entry);
        if (a.Length < 4 || b.Length < 4 || a.Equals(b, StringComparison.Ordinal)) return false;
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length > b.Length ? a : b;
        if (!longer.Contains(shorter, StringComparison.Ordinal)) return false;
        if (shorter.Length * 5 >= longer.Length * 3) return true;
        return ContainsWholeWord(alias, entry) || ContainsWholeWord(entry, alias);
    }

    private static bool ContainsWholeWord(string longer, string shorter)
    {
        var words = Regex.Matches(longer, @"[\p{L}\p{N}]+").Select(m => m.Value).Where(w => w.Length >= 3).ToList();
        var target = Regex.Matches(shorter, @"[\p{L}\p{N}]+").Select(m => m.Value).ToList();
        if (target.Count == 0) return false;
        for (var i = 0; i + target.Count <= words.Count; i++)
        {
            var same = true;
            for (var j = 0; j < target.Count; j++)
                if (!words[i + j].Equals(target[j], StringComparison.OrdinalIgnoreCase)) { same = false; break; }
            if (same) return true;
        }
        return false;
    }

    internal static string NormalizeNameKey(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
            if (char.IsLetterOrDigit(c)) builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }

    internal static bool IsGenericExeName(string fileName) => GenericExeNames.Contains(fileName);

    private static bool IsReservedDirectoryName(string name) => ReservedDirectoryNames.Contains(name.Trim());

    private static string Clean(string value)
    {
        var text = value.Trim();
        var cut = text.IndexOf(" (", StringComparison.Ordinal);
        if (cut > 0) text = text[..cut];
        foreach (var suffix in new[] { " x64", " x86", " 64-bit", " 32-bit" })
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) text = text[..^suffix.Length];
        foreach (var c in Path.GetInvalidFileNameChars()) text = text.Replace(c, '_');
        return text.Trim().TrimEnd('.');
    }

    private static IReadOnlyList<string> BuildProductAliases(string name, string publisher, IReadOnlyList<string> exeNames)
    {
        var result = new List<string>();
        void Add(string? alias)
        {
            var text = alias?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(text)) return;
            if (GenericProductAliases.Contains(text)) return;
            if (NormalizeNameKey(text).Length < 2) return;
            if (!result.Contains(text, StringComparer.OrdinalIgnoreCase)) result.Add(text);
        }

        foreach (var raw in new[] { name, Clean(name) })
        {
            Add(raw);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var versionTrimmed = VersionSuffix.Replace(raw.Trim(), "").Trim();
            Add(versionTrimmed);
            // 去掉发行商前缀：Google Chrome → Chrome，Teams 等二级产品目录即可精确匹配。
            foreach (var vendor in GetPublisherAliases(publisher))
            {
                foreach (var candidate in new[] { raw.Trim(), versionTrimmed })
                {
                    if (candidate.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase))
                        Add(candidate[vendor.Length..].Trim());
                }
            }
        }
        foreach (var exe in exeNames)
        {
            var stem = Path.GetFileNameWithoutExtension(exe);
            if (stem.Length >= 3) Add(stem);
        }
        return result;
    }

    private static IReadOnlyList<string> GetPublisherAliases(string publisher)
    {
        var result = new List<string>();
        var clean = Clean(publisher);
        if (clean.Length < 3) return result;
        if (clean.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase)) return result;
        void Add(string value)
        {
            value = value.Trim();
            if (value.Length >= 3 && !result.Contains(value, StringComparer.OrdinalIgnoreCase)) result.Add(value);
        }
        Add(clean);
        var legalTrimmed = Regex.Replace(clean, @"\s+(?:GmbH|Inc\.?|Ltd\.?|LLC|Corp\.?|Corporation|Co\.?|Limited|Software|Technologies)\b.*$", "", RegexOptions.IgnoreCase).Trim();
        Add(legalTrimmed);
        var first = legalTrimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (first.Length >= 3 && !first.Equals("The", StringComparison.OrdinalIgnoreCase)) Add(first);
        return result;
    }

    private static readonly HashSet<string> HostAliasStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "www", "com", "net", "org", "co", "cn", "uk", "jp", "de", "fr", "io", "info", "biz",
        "gov", "edu", "app", "global", "site", "online",
    };

    /// <summary>
    /// 外壳登记名常是厂商域名品牌（如 XunleiBHO），不一定等于 ARP 的中文产品名或 exe 名。
    /// 只从卸载项公开的官方网址取域名标签作为补充归属证据；非 http/https 或泛用主机标签一律忽略。
    /// </summary>
    private static IReadOnlyList<string> BuildOwnershipAliases(IReadOnlyList<string> productAliases, string infoUrl)
    {
        var result = new List<string>(productAliases);
        if (string.IsNullOrWhiteSpace(infoUrl)) return result;
        if (!Uri.TryCreate(infoUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return result;
        foreach (var raw in uri.Host.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var label = raw.Trim();
            var normalized = NormalizeNameKey(label);
            if (normalized.Length < 3 || normalized.Length > 48 || HostAliasStopWords.Contains(normalized)) continue;
            if (!normalized.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9')) continue;
            if (!result.Contains(label, StringComparer.OrdinalIgnoreCase)) result.Add(label);
        }
        return result;
    }

    /// <summary>
    /// 孤儿外壳登记没有服务器路径可核验，名称证据必须从标签开头锚定并保留品牌词边界：
    /// 迅雷→迅雷下载、Thunder→ThunderPlayShell/ThunderExt、Xunlei→XunleiBHO 命中；
    /// Thunder→Thunderbird 或任意中间包含不命中。完整合法厂商名（含公司后缀）同样受支持。
    /// </summary>
    private static bool IsOwnedShellLabel(ScanPlan plan, string label)
    {
        var text = label.Trim().Trim('"');
        if (text.Length < 2) return false;
        var normalizedText = NormalizeNameKey(text);
        if (normalizedText.Length < 2) return false;
        foreach (var rawAlias in plan.OwnershipAliases)
        {
            var alias = rawAlias.Trim().Trim('"');
            if (alias.Length < 2) continue;
            var normalizedAlias = NormalizeNameKey(alias);
            if (normalizedAlias.Length < 2) continue;
            if (normalizedText.Equals(normalizedAlias, StringComparison.Ordinal)) return true;
            if (!text.StartsWith(alias, StringComparison.OrdinalIgnoreCase)) continue;
            var remainder = text[alias.Length..];
            if (remainder.Length == 0) return true;
            // 域名标签以小写保存，但外壳注册名会改成 XunleiBHO 这样的词首大写形式。
            if (alias.All(c => c < 128))
            {
                if (remainder[0] is >= 'A' and <= 'Z') return true;
                // AppX 包名常用点号或连字符分隔组件，例如 BaiduNetdisk.DesktopSyncClient。
                if (remainder[0] is '.' or '-' or '_' && remainder.Length > 1 && char.IsLetterOrDigit(remainder[1])) return true;
            }
            else return true;
        }
        return false;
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

    private sealed class ScanPlan
    {
        public ScanPlan(ResidueTarget target)
        {
            Target = target;
            OwnerId = target.OwnerId;
            OwnerName = target.Name;
            InstallLocation = NormalizePath(target.InstallLocation);
            ExeNames = target.ExeNames;
            RawPublisher = target.Publisher;
            PublisherAliases = GetPublisherAliases(target.Publisher);
            ProductAliases = BuildProductAliases(target.Name, target.Publisher, target.ExeNames);
            OwnershipAliases = BuildOwnershipAliases(ProductAliases, target.InfoUrl);
        }

        public ResidueTarget Target { get; }
        public string OwnerId { get; }
        public string OwnerName { get; }
        public string InstallLocation { get; }
        public IReadOnlyList<string> ExeNames { get; }
        public string RawPublisher { get; }
        public IReadOnlyList<string> PublisherAliases { get; }
        public IReadOnlyList<string> ProductAliases { get; }
        public IReadOnlyList<string> OwnershipAliases { get; }

        public ResidueItem Item(ResidueKind kind, string display, ResidueSource source,
            ResidueConfidence confidence, string reason, string folderPath = "", string filePath = "",
            RegistryHive hive = default, RegistryView view = default, string subKey = "", string valueName = "",
            bool required = false, string ownershipRoot = "", string packageFullName = "") => new()
        {
            Kind = kind, DisplayPath = display, FolderPath = folderPath, FilePath = filePath,
            OwnershipRoot = ownershipRoot, PackageFullName = packageFullName,
            Hive = hive, View = view, SubKey = subKey, ValueName = valueName,
            Source = source, Confidence = confidence, Reason = reason,
            OwnerId = OwnerId, OwnerName = OwnerName, IsRequired = required,
        };
    }

    private sealed class CandidateCollector
    {
        private readonly Dictionary<string, ResidueItem> _items = new(StringComparer.OrdinalIgnoreCase);

        public void Add(ResidueItem item)
        {
            var key = item.Kind switch
            {
                ResidueKind.Folder => "D|" + item.FolderPath,
                ResidueKind.File => "F|" + item.FilePath,
                ResidueKind.Registry => $"K|{(int)item.Hive}|{(int)item.View}|{item.SubKey}",
                ResidueKind.AppxPackage => "A|" + item.PackageFullName,
                _ => $"V|{(int)item.Hive}|{(int)item.View}|{item.SubKey}|{item.ValueName}",
            };
            if (!_items.TryGetValue(key, out var existing)) { _items[key] = item; return; }
            // 同一物理对象有多条证据时，保留更强的一条，但不要丢掉强制卸载的必需标记。
            if (existing.IsRequired && !item.IsRequired) return;
            if (item.IsRequired
                || existing.OwnershipRoot.Length == 0 && item.OwnershipRoot.Length > 0
                || existing.Confidence == ResidueConfidence.Medium && item.Confidence == ResidueConfidence.High)
                _items[key] = item;
        }

        public IReadOnlyList<ResidueItem> Items => _items.Values.ToList();
    }
}
