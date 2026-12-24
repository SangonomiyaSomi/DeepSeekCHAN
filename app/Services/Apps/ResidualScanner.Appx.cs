using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Apps;

internal enum AppxRegistrationState
{
    /// <summary>当前用户的包注册已经不存在。</summary>
    Absent,
    /// <summary>注册仍在，但外部内容目录存在或无法确认是外部位置包；不列为残留。</summary>
    NotStale,
    /// <summary>当前用户仍注册外部位置包，而注册所指向的内容目录已经不存在。</summary>
    Stale,
}

internal sealed record AppxRegistrationInfo(string PackageFullName, string PackageName, string DisplayName, string ExternalRoot);

/// <summary>
/// 稀疏 AppX（外部位置）应用包的残留发现。Windows 11 的文件资源管理器“应用扩展”可以来自
/// PackagedCOM + windows.fileExplorerContextMenus 清单，而不是传统的 ContextMenuHandlers 键。
/// 安装器只删除 Program Files 下的 DLL、不注销用户包注册时，设置页仍会显示 ThunderExt1/2 之类的条目。
/// 这里只识别“当前用户仍注册 + 外部内容目录已不存在”的外部位置包；正常注册的包不进入残留结果。
/// 不按清单类别过滤：同厂其他失效的外部位置包同样只是卸载残留，且只走部署服务注销。
/// </summary>
public static partial class ResidualScanner
{
    private const string CurrentUserAppxRepository =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static void DiscoverRegisteredAppxPackages(ScanPlan plan, CandidateCollector output, CancellationToken token)
    {
        string[] names;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var packages = baseKey.OpenSubKey(CurrentUserAppxRepository);
            if (packages == null) return;
            names = packages.GetSubKeyNames();
        }
        catch { return; }

        foreach (var fullName in names)
        {
            token.ThrowIfCancellationRequested();
            var packageName = AppxPackageName(fullName);
            if (packageName.Length == 0 || !IsOwnedShellLabel(plan, packageName)) continue;

            // 先收集所有身份匹配的外部位置包，不管当前是否健康。Capture 在卸载前执行，卸载后
            // Scan 复检时同一候选可能已经变成“外部目录消失而注册仍残留”，从而被准确报告。
            var state = InspectCurrentUserAppxRegistration(fullName, out var registration);
            if (state == AppxRegistrationState.Absent || registration == null) continue;
            output.Add(plan.Item(ResidueKind.AppxPackage, fullName, ResidueSource.AppxPackage,
                ResidueConfidence.Medium,
                "当前用户注册了名称从词首匹配本应用身份的外部位置 AppX 应用包；仅当外部内容目录已不存在而注册仍在时列为残留",
                packageFullName: fullName));
        }
    }

    private static string AppxPackageName(string packageFullName)
    {
        var name = packageFullName.Trim();
        if (name.Length == 0 || name.IndexOfAny(new[] { '\\', '/' }) >= 0) return "";
        var cut = name.IndexOf('_');
        return cut > 0 ? name[..cut] : name;
    }

    /// <summary>
    /// 读取当前用户的包注册并判定状态。只有同时满足下列条件才是 Stale：
    /// 注册键仍在；PackageRootFolder 是外部位置（不在 WindowsApps 或 Windows 系统目录内）；该目录已不存在。
    /// 这样不会把商店应用、系统应用、正常安装的稀疏扩展或已经恢复的包当作残留。
    /// </summary>
    internal static AppxRegistrationState InspectCurrentUserAppxRegistration(string packageFullName,
        out AppxRegistrationInfo? registration)
    {
        registration = null;
        if (string.IsNullOrWhiteSpace(packageFullName) || packageFullName.IndexOfAny(new[] { '\\', '/' }) >= 0)
            return AppxRegistrationState.Absent;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var packages = baseKey.OpenSubKey(CurrentUserAppxRepository);
            using var key = packages?.OpenSubKey(packageFullName);
            if (key == null) return AppxRegistrationState.Absent;

            var root = NormalizePath(ReadString(key, "PackageRootFolder") ?? "");
            var packageName = AppxPackageName(packageFullName);
            if (root.Length == 0 || packageName.Length == 0 || !IsExternalAppxContentRoot(root))
                return AppxRegistrationState.NotStale;
            var displayName = (ReadString(key, "DisplayName") ?? "").Trim();
            registration = new AppxRegistrationInfo(packageFullName, packageName, displayName, root);
            return Directory.Exists(root) || File.Exists(root)
                ? AppxRegistrationState.NotStale
                : AppxRegistrationState.Stale;
        }
        catch
        {
            // 读不到状态时不能证明它已失效，保持保守，不列入可删除对象。
            return AppxRegistrationState.NotStale;
        }
    }

    private static bool IsExternalAppxContentRoot(string normalizedRoot)
    {
        var windows = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (windows.Length > 0 && ResiduePathEvidence.IsWithin(normalizedRoot, windows)) return false;
        var windowsApps = NormalizePath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"));
        if (windowsApps.Length > 0 && ResiduePathEvidence.IsWithin(normalizedRoot, windowsApps)) return false;
        return true;
    }

    private static ResidueItem? RefreshAppxPackageCandidate(ResidueItem candidate, bool afterUninstall)
    {
        if (candidate.PackageFullName.Length == 0) return null;
        var state = InspectCurrentUserAppxRegistration(candidate.PackageFullName, out var registration);
        if (state == AppxRegistrationState.Absent || registration == null) return null;
        if (state != AppxRegistrationState.Stale && !afterUninstall) return null;
        return new ResidueItem
        {
            Kind = ResidueKind.AppxPackage,
            DisplayPath = candidate.DisplayPath,
            PackageFullName = candidate.PackageFullName,
            Source = ResidueSource.AppxPackage,
            Confidence = ResidueConfidence.Medium,
            AppxRetainedAfterUninstall = afterUninstall,
            Reason = state == AppxRegistrationState.Stale
                ? $"当前用户仍注册此 AppX 应用包，但外部内容目录已不存在：{registration.ExternalRoot}。" +
                  "包名从词首匹配本应用身份；仅通过 Windows 部署服务注销该应用包注册，不直接删除系统状态数据库或 CLSID。"
                : "卸载完成后当前用户仍注册此同身份 AppX 应用包（内容目录仍存在）。" +
                  "仅通过 Windows 部署服务注销该应用包注册，不直接删除系统状态数据库或 CLSID。",
            OwnerId = candidate.OwnerId,
            OwnerName = candidate.OwnerName,
            IsRequired = candidate.IsRequired,
            IsSelected = candidate.IsSelected,
        };
    }

    internal static bool IsStaleRegisteredAppxPackage(string packageFullName)
        => InspectCurrentUserAppxRegistration(packageFullName, out _) == AppxRegistrationState.Stale;
}
