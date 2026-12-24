using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Apps;

public static partial class ResidualScanner
{
    private static readonly (RegistryHive Hive, RegistryView View)[] UserAndMachineViews =
    {
        (RegistryHive.CurrentUser, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
    };

    private static readonly string[] ProtectedSoftwareTops =
    {
        "Classes", "Wow6432Node", "Policies", "RegisteredApplications", "Clients", "ODBC", "Microsoft",
    };

    private static readonly string[] StaticContextScopes =
    {
        "*", "AllFilesystemObjects", "Directory", "Directory\\Background", "Folder", "Drive", "exefile",
    };

    // ───────────────────────────── 快捷方式 ─────────────────────────────

    private static void DiscoverShortcuts(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var root in GetShortcutRoots())
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            foreach (var linkPath in EnumerateShortcutFiles(root, token))
            {
                token.ThrowIfCancellationRequested();
                string? target;
                try { target = ResolveShortcutTarget(linkPath); }
                catch { target = null; }
                if (string.IsNullOrWhiteSpace(target))
                {
                    // 解析失败的快捷方式只允许文件主名与产品名/long exe stem 强相等，不按发布商猜。
                    var stem = Path.GetFileNameWithoutExtension(linkPath);
                    if (plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, stem)))
                    {
                        output.Add(plan.Item(ResidueKind.File, linkPath, ResidueSource.Shortcut,
                            ResidueConfidence.Medium, "快捷方式目标无法解析，文件名与产品名强匹配", filePath: linkPath));
                    }
                    continue;
                }

                var normalized = ResiduePathEvidence.Normalize(target);
                if (normalized.Length > 0 && plan.InstallLocation.Length > 0
                    && ResiduePathEvidence.IsWithin(normalized, plan.InstallLocation))
                {
                    output.Add(plan.Item(ResidueKind.File, linkPath, ResidueSource.Shortcut,
                        ResidueConfidence.High, "快捷方式目标位于卸载项记录的安装目录内", filePath: linkPath));
                    continue;
                }

                var fileName = Path.GetFileName(normalized);
                if (fileName.Length == 0) fileName = Path.GetFileName(target);
                if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && !IsGenericExeName(fileName)
                    && plan.ExeNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    var exists = normalized.Length > 0 && (File.Exists(normalized) || Directory.Exists(normalized));
                    if (!exists || plan.InstallLocation.Length == 0)
                    {
                        output.Add(plan.Item(ResidueKind.File, linkPath, ResidueSource.Shortcut,
                            ResidueConfidence.Medium, "快捷方式目标已不存在，其可执行文件名与卸载项登记的主程序一致",
                            filePath: linkPath));
                    }
                }
            }
        }
    }

    private static IReadOnlyList<string> GetShortcutRoots()
    {
        var roots = new List<string>();
        void Add(string path)
        {
            var normalized = NormalizePath(path);
            if (normalized.Length > 0 && !roots.Contains(normalized, StringComparer.OrdinalIgnoreCase)) roots.Add(normalized);
        }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        var userStart = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        var commonStart = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        if (userStart.Length > 0) Add(Path.Combine(userStart, "Programs"));
        if (commonStart.Length > 0) Add(Path.Combine(commonStart, "Programs"));
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
            Add(Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch"));
        return roots;
    }

    /// <summary>
    /// 快捷方式文件删除后，开始菜单里常留下以厂商/产品命名的空目录。只对 Programs 下的
    /// 直属专有目录授予删除范围，而且整棵子树必须只剩普通目录（没有任何文件、链接或重解析点）。
    /// 这样不会把仍包含其他快捷方式、文档或联接的文件夹当作空壳删除。
    /// </summary>
    private static void DiscoverEmptyShortcutVendorContainers(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        var roots = new List<string>();
        var userStart = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        var commonStart = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        if (userStart.Length > 0) roots.Add(NormalizePath(Path.Combine(userStart, "Programs")));
        if (commonStart.Length > 0) roots.Add(NormalizePath(Path.Combine(commonStart, "Programs")));
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (root.Length == 0 || !Directory.Exists(root)) continue;
            string[] entries;
            try { entries = Directory.GetDirectories(root); }
            catch { continue; }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var normalized = NormalizePath(entry);
                if (normalized.Length == 0 || !IsOwnedVendorName(plan, Path.GetFileName(normalized))) continue;
                if (!ResiduePolicy.IsSafeFolder(normalized, normalized)) continue;
                if (!IsTreeOnlyEmptyDirectories(normalized)) continue;
                output.Add(plan.Item(ResidueKind.Folder, normalized, ResidueSource.Shortcut,
                    ResidueConfidence.Medium, "开始菜单中本厂商的快捷方式目录现只剩空目录，无任何文件、链接或重解析点",
                    folderPath: normalized, ownershipRoot: normalized));
            }
        }
    }

    private static bool IsTreeOnlyEmptyDirectories(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch { return false; }
    }

    private static IEnumerable<string> EnumerateShortcutFiles(string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] files;
            string[] dirs;
            try
            {
                files = Directory.GetFiles(directory, "*.lnk", SearchOption.TopDirectoryOnly);
                dirs = Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly);
            }
            catch { continue; }
            foreach (var file in files)
            {
                if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    && ResiduePolicy.IsSafeFile(file)) yield return file;
            }
            foreach (var dir in dirs)
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                pending.Push(dir);
            }
        }
    }

    private static string? ResolveShortcutTarget(string linkPath)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(linkPath, 0);
            var buffer = new System.Text.StringBuilder(32768);
            link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            var path = buffer.ToString();
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            if (Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
        }
    }

    // ───────────────────────────── 注册表 ─────────────────────────────

    private static void DiscoverRegistry(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        var target = plan.Target;
        if (target.ArpSubKey.Length > 0 && RegistryExists(target.Hive, target.View, target.ArpSubKey))
        {
            output.Add(plan.Item(ResidueKind.Registry, RegistryDisplayPath(target.Hive, target.View, target.ArpSubKey),
                ResidueSource.UninstallEntry, ResidueConfidence.High,
                "卸载项自身登记在 Windows“应用和功能”列表", hive: target.Hive, view: target.View,
                subKey: target.ArpSubKey, required: true));
        }
        token.ThrowIfCancellationRequested();
        DiscoverApplicationSoftware(plan, output, token);
        DiscoverAppPaths(plan, output, token);
        DiscoverServices(plan, output, token);
        DiscoverAssociations(plan, output, token);
        DiscoverOwnedComAndClasses(plan, output, token);
        DiscoverContextMenus(plan, output, token);
        DiscoverShellExtensionRegistrations(plan, output, token);
        DiscoverNotifications(plan, output, token);
        DiscoverCompatibilityAssistant(plan, output, token);
        DiscoverRegisteredAppxPackages(plan, output, token);
    }

    private static void AddRegistryKey(CandidateCollector output, ScanPlan plan, RegistryHive hive, RegistryView view,
        string subKey, ResidueSource source, ResidueConfidence confidence, string reason, bool required = false)
    {
        subKey = subKey.Trim('\\');
        if (!RegistryExists(hive, view, subKey)) return;
        output.Add(plan.Item(ResidueKind.Registry, RegistryDisplayPath(hive, view, subKey), source, confidence,
            reason, hive: hive, view: view, subKey: subKey, required: required));
    }

    private static void AddRegistryValue(CandidateCollector output, ScanPlan plan, RegistryHive hive, RegistryView view,
        string subKey, string valueName, ResidueSource source, ResidueConfidence confidence, string reason)
    {
        subKey = subKey.Trim('\\');
        if (!RegistryValueExists(hive, view, subKey, valueName)) return;
        output.Add(plan.Item(ResidueKind.RegistryValue,
            RegistryDisplayPath(hive, view, subKey) + " :: " + (valueName.Length == 0 ? "(默认)" : valueName),
            source, confidence, reason, hive: hive, view: view, subKey: subKey, valueName: valueName));
    }

    internal static bool RegistryExists(RegistryHive hive, RegistryView view, string subKey)
    {
        if (string.IsNullOrWhiteSpace(subKey)) return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            return key != null;
        }
        catch { return false; }
    }

    internal static bool RegistryValueExists(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey, false);
            return key != null && key.GetValueNames().Contains(valueName ?? "", StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? ReadString(RegistryKey key, string valueName)
    {
        try { return key.GetValue(valueName, null, RegistryValueOptions.None) as string; }
        catch { return null; }
    }

    /// <summary>HKCU/HKLM 的 Software 产品键；剪枝规则与 Geek 1.6.1 的观察一致。</summary>
    private static void DiscoverApplicationSoftware(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                     (RegistryHive.CurrentUser, RegistryView.Registry32),
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                 })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var software = baseKey.OpenSubKey("Software");
                if (software == null) continue;
                foreach (var top in software.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    var topPath = "Software\\" + top;
                    if (IsExcludedSoftwarePath(topPath)) continue;
                    var topProduct = plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, top));
                    var topOwnedVendor = IsOwnedVendorName(plan, top);
                    var topPublisher = plan.PublisherAliases.Any(alias => IsStrongNameMatch(alias, top))
                                       || plan.RawPublisher.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                                       && top.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

                    if ((topProduct || topOwnedVendor) && !top.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
                    {
                        AddRegistryKey(output, plan, hive, view, topPath, ResidueSource.ApplicationRegistry,
                            topProduct ? ResidueConfidence.High : ResidueConfidence.Medium,
                            topProduct ? "软件注册表键名与产品名或主程序名强匹配"
                                : "Software 下的直属键名由本产品名加常见企业后缀组成，归属本产品");
                        continue;
                    }

                    if (!topPublisher && !top.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                        && ProtectedSoftwareTops.Contains(top, StringComparer.OrdinalIgnoreCase)) continue;

                    RegistryKey? topKey;
                    try { topKey = software.OpenSubKey(top); }
                    catch { continue; }
                    if (topKey == null) continue;
                    using (topKey)
                    {
                        var vendorLevel = topPublisher || top.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);
                        foreach (var child in topKey.GetSubKeyNames())
                        {
                            token.ThrowIfCancellationRequested();
                            if (top.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                                && ProtectedMicrosoftChildren.Contains(child)) continue;
                            var strong = plan.ProductAliases.Any(alias => IsStrongNameMatch(alias, child));
                            var fuzzy = vendorLevel && plan.ProductAliases.Any(alias => IsFuzzyNameMatch(alias, child));
                            if (!strong && !fuzzy) continue;
                            AddRegistryKey(output, plan, hive, view, topPath + "\\" + child, ResidueSource.ApplicationRegistry,
                                strong ? ResidueConfidence.High : ResidueConfidence.Medium,
                                strong ? "厂商注册表键下的产品子键与产品名强匹配" : "厂商注册表键下的产品子键与产品名模糊匹配");
                        }
                    }
                }
            }
            catch { /* 单个根的权限/重定向异常不阻断其它发现。 */ }
        }
    }

    private static bool IsExcludedSoftwarePath(string path)
    {
        var normalized = path.Replace('/', '\\').Trim('\\').ToLowerInvariant();
        var excluded = new[]
        {
            "software\\wow6432node", "software\\classes",
            "software\\microsoft\\windows\\currentversion\\sidebyside",
            "software\\microsoft\\fusion", "software\\microsoft\\windows\\currentversion\\installer",
            "software\\microsoft\\.netframework",
            "software\\microsoft\\windows\\currentversion\\app paths",
            "software\\microsoft\\windows\\currentversion\\component based servicing",
        };
        return excluded.Any(prefix => normalized.Equals(prefix, StringComparison.Ordinal)
                                      || normalized.StartsWith(prefix + "\\", StringComparison.Ordinal));
    }

    /// <summary>App Paths 是独立注册表节点，不按产品名删整棵 shared 树，只删登记了本应用 exe 的那个子键。</summary>
    private static void DiscoverAppPaths(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        if (plan.ExeNames.Count == 0) return;
        foreach (var (hive, view) in UserAndMachineViews)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (root == null) continue;
                foreach (var exeName in plan.ExeNames)
                {
                    token.ThrowIfCancellationRequested();
                    if (IsGenericExeName(exeName)) continue;
                    RegistryKey? appKey;
                    try { appKey = root.OpenSubKey(exeName); }
                    catch { continue; }
                    if (appKey == null) continue;
                    using (appKey)
                    {
                        var defaultCommand = ReadString(appKey, "") ?? "";
                        var registeredPath = ReadString(appKey, "Path") ?? "";
                        var underInstall = plan.InstallLocation.Length > 0
                                           && (ResiduePathEvidence.IsWithin(ResiduePathEvidence.Normalize(ResiduePathEvidence.TryExtractExecutable(defaultCommand)), plan.InstallLocation)
                                               || ResiduePathEvidence.IsWithin(ResiduePathEvidence.Normalize(registeredPath), plan.InstallLocation));
                        // exe 名来自本应用 ARP 的 DisplayIcon/UninstallString，且剔除了系统/通用宿主。
                        if (underInstall)
                        {
                            AddRegistryKey(output, plan, hive, view,
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName,
                                ResidueSource.AppPaths, ResidueConfidence.High, "App Paths 登记项的命令路径位于安装目录内");
                        }
                        else if (defaultCommand.Length == 0 && registeredPath.Length == 0)
                        {
                            // 空壳键没有指向别的应用；仍只清理登记名与本应用主程序完全相同的键。
                            AddRegistryKey(output, plan, hive, view,
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName,
                                ResidueSource.AppPaths, ResidueConfidence.Medium, "空的 App Paths 登记项，名称与卸载项登记的主程序相同");
                        }
                    }
                }
            }
            catch { }
        }
    }

    private static void DiscoverServices(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var services = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services == null) return;
            foreach (var name in services.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                RegistryKey? service;
                try { service = services.OpenSubKey(name); }
                catch { continue; }
                if (service == null) continue;
                using (service)
                {
                    var image = ReadString(service, "ImagePath");
                    string? serviceDll = null;
                    using (var parameters = service.OpenSubKey("Parameters"))
                        serviceDll = parameters == null ? null : ReadString(parameters, "ServiceDll");
                    var byInstall = false;
                    var matched = !string.IsNullOrWhiteSpace(image) && CommandReferences(plan, image, out byInstall);
                    var dllMatched = false;
                    if (!string.IsNullOrWhiteSpace(serviceDll))
                    {
                        var dll = NormalizePath(ResiduePathEvidence.TryExtractExecutable("\"" + serviceDll.Trim() + "\""));
                        if (dll.Length == 0) dll = NormalizePath(serviceDll);
                        if (dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                            && (IsWithinOwnedInstall(plan, dll) || IsOwnedVendorLocation(plan, dll)))
                        {
                            dllMatched = true;
                            byInstall |= IsWithinOwnedInstall(plan, dll);
                        }
                    }
                    if (!matched && !dllMatched) continue;
                    AddRegistryKey(output, plan, RegistryHive.LocalMachine, RegistryView.Registry64,
                        @"SYSTEM\CurrentControlSet\Services\" + name, ResidueSource.Service,
                        byInstall || dllMatched ? ResidueConfidence.High : ResidueConfidence.Medium,
                        dllMatched ? "后台服务由通用 svchost 承载，但 Parameters\\ServiceDll 指向本应用安装目录或专属厂商目录"
                            : byInstall ? "后台服务 ImagePath 的二进制位于安装目录内"
                            : "后台服务 ImagePath 的主程序名与卸载项登记一致");
                }
            }
        }
        catch { }
    }

    private static bool IsWithinOwnedInstall(ScanPlan plan, string normalizedPath)
        => normalizedPath.Length > 0 && plan.InstallLocation.Length > 0
           && ResiduePathEvidence.IsWithin(normalizedPath, plan.InstallLocation);

    /// <summary>
    /// 文件是否位于已知的数据根下、且第一层就是本厂商的直属目录；或位于 Program Files 下的直属厂商目录，
    /// 包括 Common Files 中获准的专属厂商子树。用于将注册表服务器路径归因到产品，而不是按文件名碰运气。
    /// </summary>
    private static bool IsOwnedVendorLocation(ScanPlan plan, string normalizedPath)
    {
        if (normalizedPath.Length == 0) return false;
        bool FirstSegmentOwned(string root)
        {
            if (root.Length == 0 || !ResiduePathEvidence.IsWithin(normalizedPath, root)) return false;
            if (normalizedPath.Equals(root, StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                var relative = Path.GetRelativePath(root, normalizedPath);
                var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? "";
                return IsOwnedVendorName(plan, first);
            }
            catch { return false; }
        }

        if (GetDataRoots().Any(FirstSegmentOwned)) return true;
        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Program Files 下面的直属厂商目录或其专属 Common Files 子树。
            if (FirstSegmentOwned(NormalizePath(programFiles))) return true;
            var common = NormalizePath(Path.Combine(programFiles, "Common Files"));
            if (FirstSegmentOwned(common)) return true;
        }
        return false;
    }

    private static bool CommandReferences(ScanPlan plan, string command, out bool byInstall)
    {
        byInstall = false;
        var exe = ResiduePathEvidence.TryExtractExecutable(command);
        if (exe.Length == 0) return false;
        var full = ResiduePathEvidence.Normalize(exe);
        if (full.Length > 0 && plan.InstallLocation.Length > 0
            && ResiduePathEvidence.IsWithin(full, plan.InstallLocation))
        {
            byInstall = true;
            return true;
        }
        var fileName = Path.GetFileName(full.Length > 0 ? full : exe);
        if (fileName.Length == 0 || IsGenericExeName(fileName)) return false;
        return plan.ExeNames.Contains(fileName, StringComparer.OrdinalIgnoreCase);
    }

    private sealed record OwnedAssociation(string ProgId, bool WholeProgId, string? CommandSubKey);

    private static void DiscoverAssociations(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        var scopes = new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        };
        var owned = new Dictionary<string, OwnedAssociation>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view) in scopes)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var classes = baseKey.OpenSubKey("Software\\Classes");
                if (classes == null) continue;
                foreach (var progId in classes.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    if (progId.StartsWith(".", StringComparison.Ordinal)
                        || progId.Equals("Applications", StringComparison.OrdinalIgnoreCase)
                        || progId.Equals("CLSID", StringComparison.OrdinalIgnoreCase)
                        || progId.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)
                        || progId.Equals("Interface", StringComparison.OrdinalIgnoreCase)) continue;
                    var commandRel = progId + "\\shell\\open\\command";
                    string? command;
                    try
                    {
                        using var commandKey = classes.OpenSubKey(commandRel);
                        command = commandKey == null ? null : ReadString(commandKey, "");
                    }
                    catch { continue; }
                    if (string.IsNullOrWhiteSpace(command) || !CommandReferences(plan, command, out _)) continue;

                    var normalizedProgId = NormalizeNameKey(progId);
                    var explicitlyOwned = plan.ExeNames.Any(exe =>
                    {
                        var stem = NormalizeNameKey(Path.GetFileNameWithoutExtension(exe));
                        return stem.Length >= 3 && normalizedProgId.StartsWith(stem, StringComparison.Ordinal);
                    }) || plan.ProductAliases.Any(alias =>
                    {
                        var key = NormalizeNameKey(alias);
                        return key.Length >= 4 && normalizedProgId.StartsWith(key, StringComparison.Ordinal);
                    });
                    var classesPath = "Software\\Classes\\" + progId;
                    if (explicitlyOwned)
                    {
                        AddRegistryKey(output, plan, hive, view, classesPath, ResidueSource.FileAssociation,
                            ResidueConfidence.High, "打开命令指向本应用，且 ProgID 名称带本应用前缀；仅删除这个自有 ProgID");
                        owned.TryAdd(progId, new OwnedAssociation(progId, true, null));
                    }
                    else
                    {
                        var commandPath = "Software\\Classes\\" + commandRel;
                        AddRegistryValue(output, plan, hive, view, commandPath, "", ResidueSource.FileAssociation,
                            ResidueConfidence.Medium, "共享 ProgID 的打开命令指向本应用；只移除 command 默认值，不删除整个 ProgID");
                        owned.TryAdd(progId, new OwnedAssociation(progId, false, commandPath));
                    }
                }

                foreach (var exeName in plan.ExeNames)
                {
                    if (IsGenericExeName(exeName)) continue;
                    var appRel = "Applications\\" + exeName;
                    string? command;
                    try
                    {
                        using var commandKey = classes.OpenSubKey(appRel + "\\shell\\open\\command");
                        command = commandKey == null ? null : ReadString(commandKey, "");
                    }
                    catch { continue; }
                    if (!string.IsNullOrWhiteSpace(command) && CommandReferences(plan, command, out _))
                    {
                        AddRegistryKey(output, plan, hive, view, "Software\\Classes\\" + appRel, ResidueSource.FileAssociation,
                            ResidueConfidence.High, "Applications 中以本应用 exe 命名的打开命令节点");
                    }
                }
            }
            catch { }
        }

        if (owned.Count == 0) return;
        // 映射层：只解除对自有 ProgID 的默认关联，不删除整个 .ext。
        foreach (var (hive, view) in scopes)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var classes = baseKey.OpenSubKey("Software\\Classes");
                if (classes == null) continue;
                foreach (var ext in classes.GetSubKeyNames().Where(x => x.StartsWith(".", StringComparison.Ordinal)))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var extKey = classes.OpenSubKey(ext);
                        if (extKey == null) continue;
                        var defaultProgId = ReadString(extKey, "");
                        if (!string.IsNullOrEmpty(defaultProgId) && owned.ContainsKey(defaultProgId))
                        {
                            AddRegistryValue(output, plan, hive, view, "Software\\Classes\\" + ext, "",
                                ResidueSource.FileAssociation, ResidueConfidence.Medium,
                                "文件扩展名的默认 ProgID 指向本应用的关联类；只重置默认值，不删除扩展键");
                        }
                        using var openWith = extKey.OpenSubKey("OpenWithProgids");
                        if (openWith != null)
                        {
                            foreach (var valueName in openWith.GetValueNames())
                                if (owned.ContainsKey(valueName))
                                    AddRegistryValue(output, plan, hive, view,
                                        "Software\\Classes\\" + ext + "\\OpenWithProgids", valueName,
                                        ResidueSource.FileAssociation, ResidueConfidence.High,
                                        "OpenWithProgids 中本应用 ProgID 的候选值");
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var fileExts = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FileExts");
            if (fileExts != null)
            {
                foreach (var ext in fileExts.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var extKey = fileExts.OpenSubKey(ext);
                        using var openWith = extKey?.OpenSubKey("OpenWithProgids");
                        if (openWith == null) continue;
                        foreach (var valueName in openWith.GetValueNames())
                        {
                            if (!owned.ContainsKey(valueName)) continue;
                            AddRegistryValue(output, plan, RegistryHive.CurrentUser, RegistryView.Registry64,
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FileExts\" + ext + "\\OpenWithProgids",
                                valueName, ResidueSource.FileAssociation, ResidueConfidence.High,
                                "Explorer 的 OpenWithProgids 缓存仍列出本应用 ProgID");
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    // ───────────────────── 产品专属 COM 服务器与文件类 ─────────────────────

    private static void DiscoverOwnedComAndClasses(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        var scopes = new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        };
        foreach (var (hive, view) in scopes)
        {
            token.ThrowIfCancellationRequested();
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var classes = baseKey.OpenSubKey("Software\\Classes");
            if (classes == null) continue;

            foreach (var progId in classes.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                if (progId.StartsWith(".", StringComparison.Ordinal)
                    || progId.Equals("CLSID", StringComparison.OrdinalIgnoreCase)
                    || progId.Equals("Applications", StringComparison.OrdinalIgnoreCase)
                    || progId.Equals("Interface", StringComparison.OrdinalIgnoreCase)
                    || progId.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)) continue;
                using var key = classes.OpenSubKey(progId);
                if (key == null) continue;
                var strongName = plan.ProductAliases.Any(alias =>
                {
                    var a = NormalizeNameKey(alias);
                    var p = NormalizeNameKey(progId);
                    return a.Length >= 3 && p.StartsWith(a, StringComparison.Ordinal);
                });
                if (strongName)
                {
                    AddRegistryKey(output, plan, hive, view, "Software\\Classes\\" + progId,
                        ResidueSource.FileAssociation, ResidueConfidence.High,
                        "ProgID 名称以本产品别名开头，整个文件类是产品自身注册的类型");
                    continue;
                }

                // 非产品前缀的自有 Xunlei.* 等：只有整个键的自有路径证据占主导，且没有第三方路径、
                // 没有打开命令时，才把它视为厂商自建的文件类型壳，而不是共享文件类的打开命令劫持。
                string? openCommand = null;
                using (var cmd = key.OpenSubKey("shell\\open\\command"))
                    openCommand = cmd == null ? null : ReadString(cmd, "");
                if (!string.IsNullOrWhiteSpace(openCommand)) continue;
                var evidence = InspectRegistryPathEvidence(key, plan, token);
                if (evidence.Owned == 0 || evidence.External != 0) continue;
                AddRegistryKey(output, plan, hive, view, "Software\\Classes\\" + progId,
                    ResidueSource.FileAssociation, ResidueConfidence.Medium,
                    "文件类的图标/服务器等路径只指向本应用安装目录或直属厂商目录，且没有共享的打开命令；整项为产品自建类型");
            }

            using var clsidRoot = classes.OpenSubKey("CLSID");
            if (clsidRoot == null) continue;
            foreach (var clsid in clsidRoot.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                var normalizedId = clsid.Trim();
                Guid parsed;
                if (!Guid.TryParse(normalizedId, out parsed)) continue;
                using var key = clsidRoot.OpenSubKey(clsid);
                if (key == null) continue;
                var evidence = InspectRegistryPathEvidence(key, plan, token);
                if (evidence.Owned == 0 || evidence.External != 0) continue;
                AddRegistryKey(output, plan, hive, view, "Software\\Classes\\CLSID\\" + normalizedId,
                    ResidueSource.ComServer, ResidueConfidence.High,
                    "CLSID 的 InprocServer32/LocalServer32/图标等路径只指向本应用安装目录或直属厂商目录；未发现指向第三方的路径");
            }
        }
    }

    private static (int Owned, int External) InspectRegistryPathEvidence(RegistryKey root, ScanPlan plan, CancellationToken token)
    {
        var owned = 0;
        var external = 0;
        void Walk(RegistryKey key, int depth)
        {
            token.ThrowIfCancellationRequested();
            string[] names;
            try { names = key.GetValueNames(); }
            catch { return; }
            foreach (var name in names)
            {
                object? value;
                try { value = key.GetValue(name, null, RegistryValueOptions.None); }
                catch { continue; }
                var texts = value switch { string s => new[] { s }, string[] a => a, _ => Array.Empty<string>() };
                foreach (var text in texts)
                {
                    foreach (var path in ExtractWindowsPaths(text))
                    {
                        if (IsWithinOwnedInstall(plan, path) || IsOwnedVendorLocation(plan, path)) owned++;
                        else external++;
                    }
                }
            }
            if (depth >= 12) return;
            string[] children;
            try { children = key.GetSubKeyNames(); }
            catch { return; }
            foreach (var child in children)
            {
                try
                {
                    using var sub = key.OpenSubKey(child);
                    if (sub != null) Walk(sub, depth + 1);
                }
                catch { }
            }
        }
        Walk(root, 0);
        return (owned, external);
    }

    /// <summary>只提取带盘符的绝对路径字符串，用于判断注册表值引用了谁的二进制；相对路径不当作归属证据。</summary>
    private static IReadOnlyList<string> ExtractWindowsPaths(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        try { text = Environment.ExpandEnvironmentVariables(text); } catch { }
        var paths = new List<string>();
        var quoted = Regex.Matches(text, "\"([A-Za-z]:\\\\[^\"\\r\\n]+)\"");
        foreach (Match match in quoted)
        {
            var normalized = NormalizePath(match.Groups[1].Value);
            if (normalized.Length > 0) paths.Add(normalized);
        }
        if (paths.Count > 0) return paths;

        var extension = Regex.Matches(text,
            "([A-Za-z]:\\\\[^\\r\\n,;\"]+?\\.(?:exe|dll|ico|cpl|ocx|sys|msi|chm|lnk|bat|cmd|scr))(?=\\s|$|[,;\"])",
            RegexOptions.IgnoreCase);
        foreach (Match match in extension)
        {
            var normalized = NormalizePath(match.Groups[1].Value);
            if (normalized.Length > 0) paths.Add(normalized);
        }
        if (paths.Count == 0)
        {
            var trimmed = text.Trim().Trim('"');
            if (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
            {
                var normalized = NormalizePath(trimmed);
                if (normalized.Length > 0) paths.Add(normalized);
            }
        }
        return paths;
    }

    private static void DiscoverContextMenus(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var (hive, view) in UserAndMachineViews)
        {
            token.ThrowIfCancellationRequested();
            foreach (var scopeName in StaticContextScopes)
            {
                token.ThrowIfCancellationRequested();
                var basePath = @"Software\Classes\" + scopeName;
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var scope = baseKey.OpenSubKey(basePath);
                    if (scope == null) continue;

                    using (var shell = scope.OpenSubKey("shell"))
                    {
                        if (shell != null)
                        {
                            foreach (var verb in shell.GetSubKeyNames())
                            {
                                token.ThrowIfCancellationRequested();
                                try
                                {
                                    using var verbKey = shell.OpenSubKey(verb);
                                    using var commandKey = verbKey?.OpenSubKey("command");
                                    var command = commandKey == null ? null : ReadString(commandKey, "");
                                    if (string.IsNullOrWhiteSpace(command) || !CommandReferences(plan, command, out _)) continue;
                                    AddRegistryKey(output, plan, hive, view, basePath + "\\shell\\" + verb,
                                        ResidueSource.ContextMenu, ResidueConfidence.High,
                                        "静态右键菜单动词的 command 指向本应用，删除该动词键而非整个菜单根");
                                }
                                catch { }
                            }
                        }
                    }

                    using var handlers = scope.OpenSubKey("shellex\\ContextMenuHandlers");
                    if (handlers == null) continue;
                    foreach (var handler in handlers.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            using var handlerKey = handlers.OpenSubKey(handler);
                            var clsid = handlerKey == null ? null : ReadString(handlerKey, "");
                            if (string.IsNullOrWhiteSpace(clsid)) continue;
                            if (!Guid.TryParse(clsid.Trim(), out var handlerGuid)) continue;
                            clsid = handlerGuid.ToString("B").ToUpperInvariant();
                            var server = ResolveClsidServer(clsid);
                            var handlerPath = basePath + "\\shellex\\ContextMenuHandlers\\" + handler;
                            if (server.Length > 0)
                            {
                                if (!CommandReferences(plan, server, out var byInstall)) continue;
                                AddRegistryKey(output, plan, hive, view, handlerPath, ResidueSource.ContextMenu,
                                    byInstall ? ResidueConfidence.High : ResidueConfidence.Medium,
                                    "右键菜单处理器登记的 COM 服务器位于本应用安装目录或指向本应用 exe");
                                // CLSID 可被多个外壳扩展、其他 ProgID 或 COM 客户端共享。这里没有可靠的
                                // 独占引用计数，故只登记“本静态菜单动词/处理器”这一可证实归属的节点，
                                // 不把整个 CLSID 树作为残留删除；反注册共享 COM 服务器属于未实现的独立能力。
                                continue;
                            }
                            // CLSID 已整体消失时没有服务器路径可读。只在入口确为单层叶键且登记名从词首
                            // 命中本产品/厂商时清理这个孤立挂载点；不碰仍有其他 COM 注册的 GUID。
                            if (handlerKey!.SubKeyCount != 0 || IsReflectedRegistry32Alias(hive, view, handlerPath)) continue;
                            if (InspectClsidOwnership(plan, clsid, token) != ClsidOwnership.Missing
                                || !IsOwnedShellLabel(plan, handler)) continue;
                            AddRegistryKey(output, plan, hive, view, handlerPath, ResidueSource.ShellExtension,
                                ResidueConfidence.Medium,
                                "右键处理器指向的 CLSID 已不存在（孤立挂载点）；登记名从词首匹配本产品/厂商，仅删除该叶键");
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }

    private static string ResolveClsidServer(string clsid)
    {
        if (string.IsNullOrWhiteSpace(clsid)) return "";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            foreach (var kind in new[] { "InprocServer32", "LocalServer32" })
            {
                using var serverKey = baseKey.OpenSubKey("CLSID\\" + clsid + "\\" + kind);
                var value = serverKey == null ? null : ReadString(serverKey, "");
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch { }
        return "";
    }

    private enum ClsidOwnership { Missing, Present, Owned }

    /// <summary>只把显式 WOW6432Node 下不存在物理项的 32 位视图读取视为 64 位反射副本。</summary>
    private static bool IsReflectedRegistry32Alias(RegistryHive hive, RegistryView view, string subKey)
    {
        if (view != RegistryView.Registry32 || hive != RegistryHive.LocalMachine) return false;
        const string prefix = "Software\\";
        if (!subKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var physical = prefix + "WOW6432Node\\" + subKey[prefix.Length..];
        return !RegistryExists(RegistryHive.LocalMachine, RegistryView.Registry64, physical);
    }

    /// <summary>
    /// 区分“CLSID 已不存在”和“CLSID 仍存在”。只有服务器值明确、全部指向本应用时才认作自有；
    /// 空壳类、第三方或无法解析的服务器都保留，孤儿登记才允许使用名称证据。
    /// </summary>
    private static ClsidOwnership InspectClsidOwnership(ScanPlan plan, string normalizedClsid, CancellationToken token)
    {
        var exists = false;
        var owned = false;
        var external = false;
        foreach (var (hive, view) in UserAndMachineViews)
        {
            token.ThrowIfCancellationRequested();
            var classPath = "Software\\Classes\\CLSID\\" + normalizedClsid;
            if (IsReflectedRegistry32Alias(hive, view, classPath)) continue;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var classKey = baseKey.OpenSubKey(classPath);
                if (classKey == null) continue;
                exists = true;
                foreach (var kind in new[] { "InprocServer32", "LocalServer32" })
                {
                    using var serverKey = classKey.OpenSubKey(kind);
                    if (serverKey == null) continue;
                    var command = ReadString(serverKey, "");
                    if (string.IsNullOrWhiteSpace(command)) continue;
                    if (CommandReferences(plan, command, out _))
                    {
                        owned = true;
                        continue;
                    }
                    var evidence = InspectRegistryPathEvidence(serverKey, plan, token);
                    if (evidence.Owned > 0 && evidence.External == 0) owned = true;
                    else external = true;
                }
            }
            catch { }
        }
        if (owned && !external) return ClsidOwnership.Owned;
        return exists ? ClsidOwnership.Present : ClsidOwnership.Missing;
    }

    /// <summary>
    /// Geek 的外壳清理不只看活的 COM 服务器，也会发现 CLSID 已不在的资源管理器孤挂载点。
    /// 这里覆盖命名空间、BHO、图标叠加；均以“叶键 + CLSID 缺失 + 登记标签归属”限定，
    /// 活的自有登记需要有服务器路径证据，第三方/未知 GUID 不按名字猜测。
    /// </summary>
    private static void DiscoverShellExtensionRegistrations(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var root in new[]
                 {
                     @"Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
                     @"Software\Microsoft\Windows\CurrentVersion\Explorer\NetworkNeighborhood\NameSpace",
                     @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace",
                 })
        {
            DiscoverClsidRegistrationRoot(plan, output, root, labelFromChildName: false, token);
        }
        DiscoverClsidRegistrationRoot(plan, output,
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects",
            labelFromChildName: false, token);
        DiscoverClsidRegistrationRoot(plan, output,
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
            labelFromChildName: true, token);
    }

    private static void DiscoverClsidRegistrationRoot(ScanPlan plan, CandidateCollector output,
        string subKey, bool labelFromChildName, CancellationToken token)
    {
        foreach (var (hive, view) in UserAndMachineViews)
        {
            token.ThrowIfCancellationRequested();
            if (IsReflectedRegistry32Alias(hive, view, subKey)) continue;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var container = baseKey.OpenSubKey(subKey);
                if (container == null) continue;
                foreach (var child in container.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var entry = container.OpenSubKey(child);
                        if (entry == null || entry.SubKeyCount != 0) continue;
                        string label;
                        string clsid;
                        if (labelFromChildName)
                        {
                            label = child.Trim();
                            clsid = (ReadString(entry, "") ?? "").Trim();
                        }
                        else
                        {
                            if (!Guid.TryParse(child.Trim(), out var registeredId)) continue;
                            label = (ReadString(entry, "") ?? "").Trim();
                            clsid = registeredId.ToString("B").ToUpperInvariant();
                        }
                        if (!Guid.TryParse(clsid, out var parsedId)) continue;
                        var normalizedClsid = parsedId.ToString("B").ToUpperInvariant();
                        var state = InspectClsidOwnership(plan, normalizedClsid, token);
                        var labelOwned = IsOwnedShellLabel(plan, label);
                        var path = subKey + "\\" + child;
                        if (state == ClsidOwnership.Owned)
                        {
                            AddRegistryKey(output, plan, hive, view, path, ResidueSource.ShellExtension,
                                ResidueConfidence.High,
                                "外壳扩展仍登记本产品的 COM 服务器且路径证据全部归属本应用；只删除这个扩展登记叶键，保留共享系统项");
                        }
                        else if (state == ClsidOwnership.Missing && labelOwned)
                        {
                            AddRegistryKey(output, plan, hive, view, path, ResidueSource.ShellExtension,
                                ResidueConfidence.Medium,
                                "外壳扩展指向的 CLSID 已不存在（孤立挂载点）；登记标签从词首匹配本产品/厂商，仅删除该叶键，不改其他 CLSID 或父容器");
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void DiscoverNotifications(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        const string settingsPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings";
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var settings = baseKey.OpenSubKey(settingsPath);
            if (settings == null) return;
            foreach (var appUserModelId in settings.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                if (!IsOwnedAppUserModelId(plan, appUserModelId)) continue;
                AddRegistryKey(output, plan, RegistryHive.CurrentUser, RegistryView.Registry64,
                    settingsPath + "\\" + appUserModelId, ResidueSource.Notification, ResidueConfidence.Medium,
                    "通知设置 AUMID 的产品段或包名前缀与卸载项登记名称/exe 相同；不按发布商泛匹配");
            }
        }
        catch { }
    }

    private static bool IsOwnedAppUserModelId(ScanPlan plan, string aumid)
    {
        var left = aumid.Split('!')[0];
        if (left.Length == 0) return false;
        var segments = left.Split(new[] { '.', '_', '\\', '/', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in plan.ProductAliases)
        {
            var normalized = NormalizeNameKey(alias);
            if (normalized.Length >= 4) keys.Add(normalized);
        }
        foreach (var exe in plan.ExeNames.Where(x => !IsGenericExeName(x)))
        {
            var stem = NormalizeNameKey(Path.GetFileNameWithoutExtension(exe));
            if (stem.Length >= 3) keys.Add(stem);
        }
        foreach (var segment in segments)
        {
            if (keys.Contains(NormalizeNameKey(segment))) return true;
            // 包名常为 Publisher.Product[.More]：只比较完整产品段，绝不做任意子串包含。
            foreach (var key in keys)
                if (segment.StartsWith(key + ".", StringComparison.OrdinalIgnoreCase)
                    || segment.EndsWith("." + key, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void DiscoverCompatibilityAssistant(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                token.ThrowIfCancellationRequested();
                const string store = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(store);
                    if (key == null) continue;
                    foreach (var valueName in key.GetValueNames())
                    {
                        token.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(valueName)) continue;
                        var normalized = ResiduePathEvidence.Normalize(valueName);
                        var underInstall = normalized.Length > 0 && plan.InstallLocation.Length > 0
                                           && ResiduePathEvidence.IsWithin(normalized, plan.InstallLocation);
                        var isOwnExe = normalized.Length > 0 && plan.ExeNames.Any(exe =>
                            Path.GetFileName(normalized).Equals(exe, StringComparison.OrdinalIgnoreCase)) && !IsGenericExeName(Path.GetFileName(normalized));
                        if (!underInstall && !isOwnExe) continue;
                        AddRegistryValue(output, plan, hive, view, store, valueName,
                            ResidueSource.CompatibilityAssistant, underInstall ? ResidueConfidence.High : ResidueConfidence.Medium,
                            "兼容性助手 Store 中的路径位于安装目录内，或文件名为本应用登记的专用 exe；只删这一个值");
                    }
                }
                catch { }
            }
        }
    }
}
