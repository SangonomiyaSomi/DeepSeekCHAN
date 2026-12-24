using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace DeepSeekCHAN.Services.Apps;

public enum RemovalAction { DeleteDirectory, DeleteFile, DeleteRegistryKey, DeleteRegistryValue, UnregisterAppxPackage }

public enum RemovalOutcome
{
    Removed,
    AlreadyAbsent,
    NeedsReboot,
    Failed,
    SkippedUnsafe,
    Cancelled,
}

public sealed record RemovalStep(RemovalAction Action, string Target, ResidueKind Kind,
    RegistryHive Hive = default, RegistryView View = default, string ValueName = "");

public sealed class RemovalAttempt
{
    public required RemovalAction Action { get; init; }
    public required string Target { get; init; }
    public required string DisplayPath { get; init; }
    public required RemovalOutcome Outcome { get; init; }
    public string Message { get; init; } = "";
    public string ActionText => Action switch
    {
        RemovalAction.DeleteDirectory => "删除目录",
        RemovalAction.DeleteFile => "删除文件",
        RemovalAction.DeleteRegistryKey => "删除注册表键",
        RemovalAction.DeleteRegistryValue => "删除注册表值",
        RemovalAction.UnregisterAppxPackage => "注销应用包注册",
        _ => "未知清理动作",
    };
}

public sealed class ResidueRemovalPlan
{
    public IReadOnlyList<RemovalStep> Steps { get; init; } = Array.Empty<RemovalStep>();
    public int Count => Steps.Count;
}

/// <summary>一次清理的真实执行报告。只有 Failed/SkippedUnsafe/Cancelled 使整体不成功；排队重启单列。</summary>
public sealed class ResidueRemovalResult
{
    public List<RemovalAttempt> Attempts { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool Cancelled { get; internal set; }
    public int Removed => Attempts.Count(x => x.Outcome == RemovalOutcome.Removed);
    public int AlreadyAbsent => Attempts.Count(x => x.Outcome == RemovalOutcome.AlreadyAbsent);
    public int PendingReboot => Attempts.Count(x => x.Outcome == RemovalOutcome.NeedsReboot);
    public int Failed => Attempts.Count(x => x.Outcome == RemovalOutcome.Failed);
    public int SkippedUnsafe => Attempts.Count(x => x.Outcome == RemovalOutcome.SkippedUnsafe);
    public int CancelledCount => Attempts.Count(x => x.Outcome == RemovalOutcome.Cancelled);
    public bool Success => !Cancelled && Failed == 0 && SkippedUnsafe == 0;
    public bool HasPendingReboot => PendingReboot > 0;

    public string Summary => Cancelled
        ? $"清理已取消：已清理 {Removed} 项，{Failed + SkippedUnsafe} 项失败或跳过。"
        : $"已清理 {Removed} 项；原本不存在 {AlreadyAbsent} 项；" +
          $"待重启删除 {PendingReboot} 项；失败 {Failed} 项；安全策略跳过 {SkippedUnsafe} 项。";

    public IEnumerable<string> ToLogLines()
    {
        yield return "[ResidueRemoval] " + Summary;
        if (HasPendingReboot) yield return "[ResidueRemoval] 部分路径被占用或受保护，已调用 MoveFileEx 登记重启后删除。";
        foreach (var warning in Warnings) yield return "[ResidueRemoval] WARN | " + warning;
        foreach (var attempt in Attempts)
        {
            var tag = attempt.Outcome switch
            {
                RemovalOutcome.Removed => "OK",
                RemovalOutcome.AlreadyAbsent => "SKIP/已不存在",
                RemovalOutcome.NeedsReboot => "REBOOT",
                RemovalOutcome.Failed => "FAIL",
                RemovalOutcome.SkippedUnsafe => "UNSAFE",
                _ => "CANCELLED",
            };
            yield return $"[ResidueRemoval] {tag} | {attempt.ActionText} | {attempt.DisplayPath}" +
                         (attempt.Message.Length > 0 ? " | " + attempt.Message : "");
        }
    }
}

/// <summary>
/// 残留与强制卸载共用的执行器：先生成可审阅计划，再按后序删除；结果逐项回传，不吞异常、不伪报成功。
/// 失败分三类：本就不存在、需要重启、实际失败/安全拒绝。
/// </summary>
public static class ResidueRemovalEngine
{
    private const int MoveFileDelayUntilReboot = 0x00000004;
    private const int MoveFileWriteThrough = 0x00000008;
    private const int MaxTransientAttempts = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string existingFileName, string? newFileName, int flags);

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStopAccess = 0x0020; // SERVICE_STOP；0x0010 是 SERVICE_START，会导致 OpenService 拒绝访问。
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceCannotAcceptCtrl = 1061;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatus", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "ControlService", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public static ResidueRemovalPlan BuildPlan(IEnumerable<ResidueItem> items)
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<(RemovalStep Step, string SortKey)>();
        foreach (var item in items)
        {
            var step = item.Kind switch
            {
                ResidueKind.Folder when item.FolderPath.Length > 0 => new RemovalStep(RemovalAction.DeleteDirectory, item.FolderPath, item.Kind),
                ResidueKind.File when item.FilePath.Length > 0 => new RemovalStep(RemovalAction.DeleteFile, item.FilePath, item.Kind),
                ResidueKind.Registry when item.SubKey.Length > 0 => new RemovalStep(RemovalAction.DeleteRegistryKey, item.SubKey, item.Kind, item.Hive, item.View),
                ResidueKind.RegistryValue when item.SubKey.Length > 0 => new RemovalStep(RemovalAction.DeleteRegistryValue, item.SubKey, item.Kind, item.Hive, item.View, item.ValueName),
                ResidueKind.AppxPackage when item.PackageFullName.Length > 0 => new RemovalStep(RemovalAction.UnregisterAppxPackage, item.PackageFullName, item.Kind),
                _ => null,
            };
            if (step == null) continue;
            var identity = $"{(int)step.Action}|{step.Hive}|{step.View}|{step.ValueName}|{step.Target}";
            if (!unique.Add(identity)) continue;
            steps.Add((step, BuildSortKey(step, item)));
        }

        // 数值越小越先执行：注册表值→深层键；文件→深层目录。这样的后序保证父目录不会先于其子项消失。
        return new ResidueRemovalPlan
        {
            Steps = steps.OrderBy(x => x.SortKey, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Step.Target, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Step).ToList(),
        };
    }

    private static string BuildSortKey(RemovalStep step, ResidueItem item)
    {
        // 应用包先注销：让系统先撤销 PackagedCOM/外壳扩展登记，再处理其余文件与键。
        if (step.Action == RemovalAction.UnregisterAppxPackage) return $"0|0appx|{item.PackageFullName}";
        if (step.Action == RemovalAction.DeleteRegistryValue) return $"0|{item.SubKey}";
        if (step.Action == RemovalAction.DeleteRegistryKey) return $"1|{9999 - item.SubKey.Count(c => c == '\\'):D4}|{item.SubKey}";
        var depth = step.Target.Count(c => c == '\\' || c == '/');
        if (step.Action == RemovalAction.DeleteFile) return $"2|{9999 - depth:D4}|{step.Target}";
        return $"3|{9999 - depth:D4}|{step.Target}";
    }

    public static async Task<ResidueRemovalResult> RemoveAsync(IEnumerable<ResidueItem> items, CancellationToken cancellationToken = default)
    {
        var snapshot = items.ToList();
        return await Task.Run(() => RemoveCore(snapshot, cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    public static ResidueRemovalResult RemoveMany(IEnumerable<ResidueItem> items, CancellationToken cancellationToken = default)
        => RemoveCore(items.ToList(), cancellationToken);

    /// <summary>同步单项入口，保留旧 ResidualScanner.Delete 调用形态。</summary>
    public static RemovalAttempt Remove(ResidueItem item)
    {
        var result = RemoveMany(new[] { item });
        return result.Attempts.FirstOrDefault() ?? new RemovalAttempt
        {
            Action = RemovalAction.DeleteFile, Target = "", DisplayPath = item.DisplayPath,
            Outcome = RemovalOutcome.SkippedUnsafe, Message = "对象缺少可删除的路径或注册表位置",
        };
    }

    private static ResidueRemovalResult RemoveCore(List<ResidueItem> items, CancellationToken token)
    {
        var result = new ResidueRemovalResult();
        var plan = BuildPlan(items);

        // 删除服务键前先尽力停止对应服务；仍占用时由后序的延迟重启机制兜底。
        foreach (var item in items.Where(x => x.Kind == ResidueKind.Registry && x.Source == ResidueSource.Service))
        {
            if (token.IsCancellationRequested) break;
            var prefix = "SYSTEM\\CurrentControlSet\\Services\\";
            if (item.SubKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var serviceName = item.SubKey[prefix.Length..].Split('\\')[0];
                if (serviceName.Length > 0 && !TryStopService(serviceName, token))
                    result.Warnings.Add($"服务 {serviceName} 未能在删除注册表前确认停止；将按实际删除或重启排队结果报告。");
            }
        }

        // 计划项与原始元数据一一对应；删除动作只使用路径/注册表位置，不重新解释命令行。
        var lookup = BuildLookup(items);
        foreach (var step in plan.Steps)
        {
            var key = LookupKey(step);
            lookup.TryGetValue(key, out var source);
            var display = source?.DisplayPath ?? step.Target;
            if (token.IsCancellationRequested)
            {
                result.Cancelled = true;
                result.Attempts.Add(Attempt(step, display, RemovalOutcome.Cancelled, "用户取消，后续对象未执行"));
                continue;
            }
            if (source == null)
            {
                result.Attempts.Add(Attempt(step, display, RemovalOutcome.SkippedUnsafe, "计划与对象元数据不一致"));
                continue;
            }
            var attempt = step.Action switch
            {
                RemovalAction.DeleteDirectory => RemoveDirectory(source, step),
                RemovalAction.DeleteFile => RemoveFile(source, step),
                RemovalAction.DeleteRegistryKey => RemoveRegistryKey(source, step),
                RemovalAction.DeleteRegistryValue => RemoveRegistryValue(source, step),
                RemovalAction.UnregisterAppxPackage => RemoveAppxPackage(source, step),
                _ => Attempt(step, string.IsNullOrWhiteSpace(source.DisplayPath) ? step.Target : source.DisplayPath,
                    RemovalOutcome.SkippedUnsafe, "未知清理动作，未执行"),
            };
            result.Attempts.Add(attempt);
            if (token.IsCancellationRequested) result.Cancelled = true;
        }
        return result;
    }

    private static Dictionary<string, ResidueItem> BuildLookup(IEnumerable<ResidueItem> items)
    {
        var lookup = new Dictionary<string, ResidueItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.Kind == ResidueKind.Folder && item.FolderPath.Length > 0)
                lookup.TryAdd($"{(int)RemovalAction.DeleteDirectory}|{item.Hive}|{item.View}||{item.FolderPath}", item);
            else if (item.Kind == ResidueKind.File && item.FilePath.Length > 0)
                lookup.TryAdd($"{(int)RemovalAction.DeleteFile}|{item.Hive}|{item.View}||{item.FilePath}", item);
            else if (item.Kind == ResidueKind.Registry && item.SubKey.Length > 0)
                lookup.TryAdd($"{(int)RemovalAction.DeleteRegistryKey}|{item.Hive}|{item.View}||{item.SubKey}", item);
            else if (item.Kind == ResidueKind.RegistryValue && item.SubKey.Length > 0)
                lookup.TryAdd($"{(int)RemovalAction.DeleteRegistryValue}|{item.Hive}|{item.View}|{item.ValueName}|{item.SubKey}", item);
            else if (item.Kind == ResidueKind.AppxPackage && item.PackageFullName.Length > 0)
                lookup.TryAdd($"{(int)RemovalAction.UnregisterAppxPackage}|{item.Hive}|{item.View}||{item.PackageFullName}", item);
        }
        return lookup;
    }

    private static string LookupKey(RemovalStep step)
    {
        return $"{(int)step.Action}|{step.Hive}|{step.View}|{step.ValueName}|{step.Target}";
    }

    private static RemovalAttempt Attempt(RemovalStep step, string display, RemovalOutcome outcome, string message = "") => new()
    {
        Action = step.Action, Target = step.Target, DisplayPath = display, Outcome = outcome, Message = message,
    };

    private static RemovalAttempt RemoveDirectory(ResidueItem item, RemovalStep step)
    {
        var path = item.FolderPath;
        var display = string.IsNullOrWhiteSpace(item.DisplayPath) ? path : item.DisplayPath;
        if (!Directory.Exists(path)) return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "复检时目录已不存在");
        if (!ResiduePolicy.IsSafeFolder(path, item.OwnershipRoot)) return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "路径命中系统根或共享目录保护");
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "拒绝递归处理目录联接或符号链接");
        }
        catch (Exception ex) { return Attempt(step, display, RemovalOutcome.Failed, ex.Message); }
        var lastError = "";
        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            try
            {
                ClearReadOnlyAttributes(path);
                Directory.Delete(path, recursive: true);
                if (!Directory.Exists(path)) return Attempt(step, display, RemovalOutcome.Removed, "目录及其子项已删除");
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                if (!Directory.Exists(path)) return Attempt(step, step.Target, RemovalOutcome.Removed, "目录已不存在");
                Thread.Sleep(120 * (attempt + 1));
            }
        }
        if (TryScheduleTree(path)) return Attempt(step, display, RemovalOutcome.NeedsReboot, "目录内仍有文件被占用；已登记重启后删除。上次错误：" + lastError);
        return Attempt(step, display, RemovalOutcome.Failed, lastError.Length > 0 ? lastError : "目录删除失败");
    }

    private static RemovalAttempt RemoveFile(ResidueItem item, RemovalStep step)
    {
        var path = item.FilePath;
        var display = string.IsNullOrWhiteSpace(item.DisplayPath) ? path : item.DisplayPath;
        if (!File.Exists(path)) return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "复检时文件已不存在");
        if (!ResiduePolicy.IsSafeFile(path)) return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "路径命中系统目录保护");
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "拒绝处理符号链接或重解析点");
        }
        catch (Exception ex) { return Attempt(step, display, RemovalOutcome.Failed, ex.Message); }
        var lastError = "";
        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0 || (attributes & FileAttributes.System) != 0 || (attributes & FileAttributes.Hidden) != 0)
                    File.SetAttributes(path, attributes & ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden));
                File.Delete(path);
                if (!File.Exists(path)) return Attempt(step, display, RemovalOutcome.Removed, "文件已删除");
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                if (!File.Exists(path)) return Attempt(step, display, RemovalOutcome.Removed, "文件已不存在");
                Thread.Sleep(120 * (attempt + 1));
            }
        }
        if (TryScheduleFile(path)) return Attempt(step, display, RemovalOutcome.NeedsReboot, "文件被占用或只读；已登记重启后删除。上次错误：" + lastError);
        return Attempt(step, display, RemovalOutcome.Failed, lastError.Length > 0 ? lastError : "文件删除失败");
    }

    private static RemovalAttempt RemoveRegistryKey(ResidueItem item, RemovalStep step)
    {
        var display = string.IsNullOrWhiteSpace(item.DisplayPath) ? step.Target : item.DisplayPath;
        if (!ResidualScanner.RegistryExists(item.Hive, item.View, item.SubKey))
            return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "复检时注册表键已不存在");
        var lastError = "";
        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(item.Hive, item.View);
                baseKey.DeleteSubKeyTree(item.SubKey, throwOnMissingSubKey: false);
                if (!ResidualScanner.RegistryExists(item.Hive, item.View, item.SubKey))
                    return Attempt(step, display, RemovalOutcome.Removed, "注册表键及子键已删除");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ArgumentException)
            {
                lastError = ex.Message;
                if (!ResidualScanner.RegistryExists(item.Hive, item.View, item.SubKey))
                    return Attempt(step, display, RemovalOutcome.Removed, "注册表键已不存在");
                Thread.Sleep(120 * (attempt + 1));
            }
        }
        return Attempt(step, display, RemovalOutcome.Failed, lastError.Length > 0 ? lastError : "注册表键删除失败");
    }

    private static RemovalAttempt RemoveRegistryValue(ResidueItem item, RemovalStep step)
    {
        var display = string.IsNullOrWhiteSpace(item.DisplayPath) ? step.Target + " :: " + item.ValueName : item.DisplayPath;
        if (!ResidualScanner.RegistryValueExists(item.Hive, item.View, item.SubKey, item.ValueName))
            return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "复检时注册表值已不存在");
        var lastError = "";
        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(item.Hive, item.View);
                using var key = baseKey.OpenSubKey(item.SubKey, writable: true);
                if (key == null) return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "注册表键已不存在");
                key.DeleteValue(item.ValueName, throwOnMissingValue: false);
                key.Flush();
                if (!ResidualScanner.RegistryValueExists(item.Hive, item.View, item.SubKey, item.ValueName))
                    return Attempt(step, display, RemovalOutcome.Removed, "只删除指定注册表值，未删除其所在共享键");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ArgumentException)
            {
                lastError = ex.Message;
                Thread.Sleep(120 * (attempt + 1));
            }
        }
        return Attempt(step, display, RemovalOutcome.Failed, lastError.Length > 0 ? lastError : "注册表值删除失败");
    }

    /// <summary>
    /// 注销当前用户仍保留、但外部内容目录已经消失的 AppX 包（典型是稀疏应用扩展）。
    /// 只调用部署服务的 RemovePackageAsync，让系统自行撤销 PackagedCOM、ClassIndex、AppModel 状态与缓存；
    /// 不直接删除 StateRepository 等系统数据库键。若期间外部目录恢复或包注册已不存在，则分别保留或报告已不存在。
    /// </summary>
    private static RemovalAttempt RemoveAppxPackage(ResidueItem item, RemovalStep step)
    {
        var display = string.IsNullOrWhiteSpace(item.DisplayPath) ? step.Target : item.DisplayPath;
        var before = ResidualScanner.InspectCurrentUserAppxRegistration(item.PackageFullName, out var registration);
        if (before == AppxRegistrationState.Absent)
            return Attempt(step, display, RemovalOutcome.AlreadyAbsent, "复检时当前用户已无该应用包注册");
        if (registration == null || (before != AppxRegistrationState.Stale && !(before == AppxRegistrationState.NotStale && item.AppxRetainedAfterUninstall)))
            return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "复检显示外部内容目录仍然存在或不再是外部位置包，保留该应用包注册");

        var lastError = "";
        for (var attempt = 0; attempt < MaxTransientAttempts; attempt++)
        {
            try
            {
                var manager = new PackageManager();
                var operation = manager.RemovePackageAsync(item.PackageFullName);
                var deployment = operation.GetResults();
                if (deployment is not null && deployment.ExtendedErrorCode is not null)
                    lastError = DescribeDeploymentFailure(deployment);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lastError = ex.Message;
            }

            // RemovePackageAsync 完成后，部署服务对当前用户 AppModel 注册键的回收可能稍有滞后；
            // 百度网盘同步扩展实测会先进入 DeploymentInProgress/Servicing，文件被外壳加载时
            // 状态回收可超过 15 秒。不能因为立刻读到旧键就误报失败；每次调用等待至多 30 秒，
            // 仍由外层最多重试 3 次，超时后如实报告失败而不直接改系统状态数据库。
            var deadline = Environment.TickCount64 + 30000;
            while (true)
            {
                var after = ResidualScanner.InspectCurrentUserAppxRegistration(item.PackageFullName, out _);
                if (after == AppxRegistrationState.Absent)
                    return Attempt(step, display, RemovalOutcome.Removed,
                        "应用包已注销，当前用户不再注册该扩展；PackagedCOM、状态缓存由 Windows 部署服务回收");
                if (after == AppxRegistrationState.NotStale && !item.AppxRetainedAfterUninstall)
                    return Attempt(step, display, RemovalOutcome.SkippedUnsafe, "注销后复检发现应用包已不再处于外部目录缺失的残留状态，停止处理");
                if (Environment.TickCount64 >= deadline) break;
                Thread.Sleep(150);
            }
        }
        return Attempt(step, display, RemovalOutcome.Failed,
            "Windows 部署服务未能注销该应用包" + (lastError.Length > 0 ? "：" + lastError : "（包注册仍存在，未直接改系统状态数据库）"));
    }

    private static string DescribeDeploymentFailure(DeploymentResult deployment)
    {
        var error = deployment.ExtendedErrorCode;
        var text = string.IsNullOrWhiteSpace(deployment.ErrorText) ? "" : " " + deployment.ErrorText.Trim();
        return error is null ? text.Trim() : $"0x{error.HResult:X8}{text}";
    }

    private static void ClearReadOnlyAttributes(string root)
    {
        foreach (var path in SafeTree(root, includeDirectories: true).Reverse())
        {
            try
            {
                var attributes = File.GetAttributes(path);
                var clear = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
                if ((attributes & clear) != 0) File.SetAttributes(path, attributes & ~clear);
            }
            catch { }
        }
    }

    private static IEnumerable<string> SafeTree(string root, bool includeDirectories)
    {
        var files = new List<string>();
        var dirs = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if (includeDirectories) dirs.Add(dir);
            string[] childFiles;
            string[] childDirs;
            try
            {
                childFiles = Directory.GetFiles(dir);
                childDirs = Directory.GetDirectories(dir);
            }
            catch { continue; }
            foreach (var file in childFiles)
            {
                try { if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue; } catch { }
                files.Add(file);
            }
            foreach (var child in childDirs)
            {
                // 目录联接/符号链接可能指向安装目录之外；枚举时绝不穿过它们，
                // 否则“清除只读属性”或“登记重启后删除”会作用到链接目标。
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                pending.Push(child);
            }
        }
        dirs.Reverse();
        return files.Concat(dirs);
    }

    private static bool TryScheduleTree(string root)
    {
        var scheduledAny = false;
        // 每个仍存在的文件都必须成功登记；不能因为某个目录登记成功，就把未能登记的占用文件报成“待重启”。
        foreach (var file in SafeTree(root, includeDirectories: false))
        {
            if (!File.Exists(file)) continue;
            if (!TryScheduleFile(file)) return false;
            scheduledAny = true;
        }
        foreach (var dir in SafeTree(root, includeDirectories: true).Where(Directory.Exists))
            scheduledAny |= MoveFileExW(dir, null, MoveFileDelayUntilReboot | MoveFileWriteThrough);
        return scheduledAny;
    }

    private static bool TryScheduleFile(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                File.SetAttributes(path, attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
        }
        catch { }
        return MoveFileExW(path, null, MoveFileDelayUntilReboot | MoveFileWriteThrough);
    }

    /// <summary>
    /// 通过 SCM 请求停止并等待真正进入 SERVICE_STOPPED；仅发出 sc stop 并不证明服务已经释放 DLL。
    /// 返回 true 也包括服务已不存在；停止失败时后续注册表删除仍会按实际结果/重启排队报告，不会伪报成功。
    /// </summary>
    private static bool TryStopService(string serviceName, CancellationToken token)
    {
        var manager = IntPtr.Zero;
        var service = IntPtr.Zero;
        try
        {
            manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager == IntPtr.Zero) return false;
            service = OpenServiceW(manager, serviceName, ServiceQueryStatus | ServiceStopAccess);
            if (service == IntPtr.Zero) return Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist;
            var stopRequested = false;
            var deadline = Environment.TickCount64 + 20000;
            while (!token.IsCancellationRequested)
            {
                if (!QueryServiceStatus(service, out var status)) return false;
                if (status.CurrentState == ServiceStopped) return true;
                if (!stopRequested && status.CurrentState == ServiceRunning)
                {
                    if (ControlService(service, ServiceControlStop, out _))
                    {
                        stopRequested = true;
                    }
                    else
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == ErrorServiceNotActive) return true;
                        // 启动尚未完成时暂时不能接收 STOP；继续等它进入 RUNNING。其余错误无法停止。
                        if (error != ErrorServiceCannotAcceptCtrl) return false;
                    }
                }
                if (Environment.TickCount64 >= deadline) return false;
                if (token.WaitHandle.WaitOne(250)) break;
            }
            return false;
        }
        catch { }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            if (manager != IntPtr.Zero) CloseServiceHandle(manager);
        }
        return false;
    }
}
