using System.Diagnostics;
using System.Text;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.BunManager;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Managers.DotNetManager;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.Managers.PowerShell7Manager;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
using UniGetUI.PackageEngine.Managers.UvManager;
using UniGetUI.PackageEngine.Managers.VcpkgManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.Managers.WinInstallerManager;
using UniGetUI.PackageEngine.Serializable;
using CoreSettings = UniGetUI.Core.SettingsEngine.Settings;

namespace DeepSeekCHAN.Services.Apps;

public sealed record AppOperationResult(bool Success, int ExitCode, string Output, string Verdict);

public static class AppsEngine
{
    private static readonly object Gate = new();
    private static readonly List<IPackageManager> _managers = new();
    private static readonly Dictionary<string, string> _managerErrors = new(StringComparer.OrdinalIgnoreCase);
    private static Task[]? _initTasks;

    public static IReadOnlyList<IPackageManager> Managers
    {
        get { lock (Gate) return _managers.ToArray(); }
    }

    public static bool IsReady => _managers.Any(m => m.IsReady());
    public static string StatusText { get; private set; } = "";

    public static async Task<IReadOnlyList<AppManagerInfo>> GetManagersAsync(CancellationToken cancellationToken = default)
    {
        StartInitialize();
        IPackageManager[] managers;
        lock (Gate) managers = _managers.ToArray();

        return managers.Select(manager =>
        {
            var status = manager.Status;
            string state;
            if (!manager.IsEnabled()) state = "已禁用";
            else if (manager.IsReady()) state = "就绪";
            else if (manager.IsInitializing) state = "检测中…";
            else if (status.Found) state = "已找到，但无法启动";
            else state = "未安装";

            if (_managerErrors.TryGetValue(manager.Name, out var error))
                state = error;

            return new AppManagerInfo(
                manager.Id,
                manager.DisplayName,
                status.Version ?? "",
                manager.IsEnabled(),
                manager.IsReady(),
                status.Found,
                status.ExecutablePath ?? "",
                state,
                manager.IsInitializing);
        }).ToArray();
    }

    public static IPackageManager? FindManager(string idOrName)
    {
        lock (Gate)
        {
            return _managers.FirstOrDefault(m =>
                string.Equals(m.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Name, idOrName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public static void StartInitialize()
    {
        lock (Gate)
        {
            if (_initTasks is not null) return;

            var winGet = new WinGet();
            var microsoftStore = new MicrosoftStore();
            // WinGet has priority: Microsoft Store omits apps and updates WinGet already lists.
            microsoftStore.WinGetInstalledRows = wait => winGet.IsReady() ? winGet.PeekInstalledRows(wait) : null;
            microsoftStore.WinGetUpdateRows = wait => winGet.IsReady() ? winGet.PeekUpdateRows(wait) : null;

            // Same order as UniGetUI PEInterface.Managers on Windows.
            _managers.AddRange(new IPackageManager[]
            {
                winGet,
                microsoftStore,
                new WinInstaller(),
                new Scoop(),
                new Chocolatey(),
                new Npm(),
                new Bun(),
                new Pip(),
                new Uv(),
                new Cargo(),
                new Vcpkg(),
                new DotNet(),
                new PowerShell7(),
                new PowerShell(),
            });

            StatusText = "正在初始化包管理器…";
            _initTasks = _managers.Select(manager => Task.Run(() =>
            {
                try
                {
                    manager.Initialize();
                }
                catch (Exception ex)
                {
                    _managerErrors[manager.Name] = "初始化失败：" + ex.Message;
                }
            })).ToArray();
        }
    }

    private static async Task WaitForWinGetAsync(CancellationToken cancellationToken)
    {
        var winGet = FindManager("WinGet");
        if (winGet is null) return;
        if (!winGet.IsEnabled()) { await Task.Delay(3000, cancellationToken); return; }
        for (var i = 0; i < 90 && !winGet.IsReady(); i++)
            await Task.Delay(1000, cancellationToken);
        await Task.Delay(500, cancellationToken);
    }

    private static async Task WaitForManagerAsync(IPackageManager manager, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 90 && manager.IsEnabled() && !manager.IsReady(); i++)
            await Task.Delay(1000, cancellationToken);
    }

    public static async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        StartInitialize();
        Task[] tasks;
        lock (Gate) tasks = _initTasks ?? Array.Empty<Task>();
        await Task.WhenAll(tasks).WaitAsync(cancellationToken);
        StatusText = _managers.Count(m => m.IsReady()) + " / " + _managers.Count + " 个包管理器已就绪";
    }

    public static async Task<IReadOnlyList<AppItem>> GetInstalledAsync(CancellationToken cancellationToken = default)
    {
        StartInitialize();
        await WaitForWinGetAsync(cancellationToken);
        var managers = _managers.Where(m => m.IsEnabled() && m.IsReady()).ToArray();
        if (managers.Length == 0) return Array.Empty<AppItem>();

        var lists = await Task.WhenAll(managers.Select(manager => Task.Run(() =>
        {
            try { return manager.GetInstalledPackages(); }
            catch { return Array.Empty<IPackage>(); }
        }, cancellationToken)));

        var items = lists.SelectMany(packages => packages.Select(package => ToItem(package, isUpdate: false)))
            .Where(item => item.Id.Length > 0)
            .GroupBy(item => item.Manager + "\u001f" + item.Id + "\u001f" + item.Version, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        StatusText = "已加载 " + items.Length + " 个应用（" + managers.Length + " 个包管理器）";
        return items;
    }

    public static async Task<IReadOnlyList<AppItem>> GetUpdatesAsync(CancellationToken cancellationToken = default)
    {
        StartInitialize();
        await WaitForWinGetAsync(cancellationToken);
        var managers = _managers.Where(m => m.IsEnabled() && m.IsReady()).ToArray();
        if (managers.Length == 0) return Array.Empty<AppItem>();

        var lists = await Task.WhenAll(managers.Select(manager => Task.Run(() =>
        {
            try { return manager.GetAvailableUpdates(); }
            catch { return Array.Empty<IPackage>(); }
        }, cancellationToken)));

        return lists.SelectMany(packages => packages.Select(package => ToItem(package, isUpdate: true)))
            .Where(item => item.Id.Length > 0)
            .GroupBy(item => item.Manager + "\u001f" + item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static async Task<AppItem?> FindExactAsync(string id, CancellationToken cancellationToken = default)
    {
        var results = await SearchAsync(id, cancellationToken);
        return results.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<IReadOnlyList<AppItem>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        StartInitialize();
        await WaitForWinGetAsync(cancellationToken);
        var managers = _managers.Where(m => m.IsEnabled() && m.IsReady()).ToArray();
        if (managers.Length == 0) return Array.Empty<AppItem>();

        var lists = await Task.WhenAll(managers.Select(manager => Task.Run(() =>
        {
            try { return manager.FindPackages(query); }
            catch { return Array.Empty<IPackage>(); }
        }, cancellationToken)));

        return lists.SelectMany(packages => packages.Select(package => ToItem(package, isUpdate: false)))
            .Where(item => item.Id.Length > 0)
            .GroupBy(item => item.Manager + "\u001f" + item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static AppItem ToItem(IPackage package, bool isUpdate)
    {
        var arp = ArpAppInfo.FromPackage(package);
        return new AppItem
        {
            Package = package,
            Name = package.Name ?? "",
            Id = package.Id ?? "",
            Version = package.VersionString ?? "",
            NewVersion = isUpdate ? package.NewVersionString ?? "" : "",
            HasUpdate = isUpdate,
            Source = package.Source?.Name ?? "",
            Manager = package.Manager?.DisplayName ?? package.Manager?.Name ?? "",
            InstallLocation = package.InstallLocation ?? arp?.InstallLocation ?? "",
            Arp = arp
        };
    }

    public static bool SetManagerEnabled(string idOrName, bool enabled)
    {
        var manager = FindManager(idOrName);
        if (manager is null) return false;
        CoreSettings.SetDictionaryItem(CoreSettings.K.DisabledManagers, manager.Name, !enabled);
        Task.Run(() =>
        {
            try { manager.Initialize(); }
            catch (Exception ex) { _managerErrors[manager.Name] = "初始化失败：" + ex.Message; }
        });
        return true;
    }

    public static bool SetManagerPath(string idOrName, string path)
    {
        var manager = FindManager(idOrName);
        if (manager is null) return false;
        SecureSettings.TrySet(SecureSettings.K.AllowCustomManagerPaths, true);
        CoreSettings.SetDictionaryItem(CoreSettings.K.ManagerPaths, manager.Name, path);
        Task.Run(() =>
        {
            try { manager.Initialize(); }
            catch (Exception ex) { _managerErrors[manager.Name] = "初始化失败：" + ex.Message; }
        });
        return true;
    }

    public static async Task ReloadManagerAsync(string idOrName)
    {
        var manager = FindManager(idOrName);
        if (manager is null) return;
        await Task.Run(() =>
        {
            try { manager.Initialize(); }
            catch (Exception ex) { _managerErrors[manager.Name] = "初始化失败：" + ex.Message; }
        });
    }

    public static async Task<AppOperationResult> RunOperationAsync(IPackage package, OperationType operation, bool interactive = false, bool removeData = false, string? pythonRequest = null, string? version = null, CancellationToken cancellationToken = default)
    {
        StartInitialize();
        await WaitForManagerAsync(package.Manager, cancellationToken);
        var manager = package.Manager;
        var (found, executable) = manager.GetExecutableFile();
        if (!found || string.IsNullOrWhiteSpace(executable))
            return new AppOperationResult(false, -1, "找不到包管理器可执行文件。", "Failure");

        var appsSettings = AppsSettings.Current;
        var options = new InstallOptions
        {
            InteractiveInstallation = interactive || appsSettings.InteractiveInstall,
            RemoveDataOnUninstall = removeData,
            RunAsAdministrator = appsSettings.RunAsAdministrator,
            SkipHashCheck = appsSettings.SkipHashCheck,
            PreRelease = appsSettings.InstallPreRelease,
            UninstallPreviousVersionsOnUpdate = appsSettings.UninstallPreviousVersions,
            Architecture = appsSettings.DefaultArchitecture,
            InstallationScope = appsSettings.DefaultScope
        };
        if (pythonRequest is not null)
        {
            options.Uv_PythonRequest = pythonRequest;
            options.Uv_PythonOptionsChosen = true;
        }
        if (!string.IsNullOrWhiteSpace(version))
        {
            options.Version = version;
            options.VersionIsExplicit = true;
        }

        IReadOnlyList<string> args;
        try
        {
            args = manager.OperationHelper.GetStandaloneParameters(package, options, operation);
        }
        catch (Exception ex)
        {
            return new AppOperationResult(false, -1, ex.Message, "Failure");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = manager.OutputEncoding,
            StandardErrorEncoding = manager.OutputEncoding
        };
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return new AppOperationResult(false, -1, "无法启动包管理器。", "Failure");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var output = await stdoutTask + await stderrTask;
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var verdict = manager.OperationHelper.GetResult(package, operation, lines, process.ExitCode, options);
            return new AppOperationResult(
                verdict is OperationVeredict.Success or OperationVeredict.RestartRequired,
                process.ExitCode,
                output.Trim(),
                verdict.ToString());
        }
        catch (OperationCanceledException)
        {
            return new AppOperationResult(false, -1, "操作已取消。", "Canceled");
        }
        catch (Exception ex)
        {
            return new AppOperationResult(false, -1, ex.Message, "Failure");
        }
    }

    public static async Task<AppOperationResult> InstallBackupAsync(AppBackupEntry entry, CancellationToken cancellationToken = default)
    {
        var item = await FindExactAsync(entry.Id, cancellationToken);
        if (item is null)
            return new AppOperationResult(false, -1, "找不到备份中的应用：" + entry.Id, "Failure");
        return await RunOperationAsync(
            item.Package,
            OperationType.Install,
            AppsSettings.Current.InteractiveInstall,
            AppsSettings.Current.RemoveDataOnUninstall,
            pythonRequest: null,
            version: entry.Version,
            cancellationToken);
    }

    public static bool IsInstalledProgramUnconfirmed(AppItem item)
    {
        var package = item.Package;
        return package.InstalledVersionIsUnverified &&
            (string.IsNullOrWhiteSpace(package.VersionString) ||
             string.Equals(package.VersionString, "Unknown", StringComparison.OrdinalIgnoreCase));
    }

    public static Task<AppOperationResult> ForceDeleteAsync(AppItem item, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var log = new StringBuilder();
            try
            {
                if (!string.IsNullOrWhiteSpace(item.InstallLocation) && Directory.Exists(item.InstallLocation))
                {
                    foreach (var process in Process.GetProcesses())
                    {
                        try
                        {
                            var path = process.MainModule?.FileName;
                            if (path != null && path.StartsWith(item.InstallLocation, StringComparison.OrdinalIgnoreCase))
                            {
                                process.Kill(entireProcessTree: true);
                                log.AppendLine("已结束进程 " + process.ProcessName);
                            }
                        }
                        catch { }
                    }
                }
                if (!string.IsNullOrWhiteSpace(item.InstallLocation) && Directory.Exists(item.InstallLocation))
                {
                    try
                    {
                        ResidualScanner.Delete(new ResidueItem
                        {
                            Kind = ResidueKind.Folder,
                            FolderPath = item.InstallLocation,
                            DisplayPath = item.InstallLocation
                        });
                        log.AppendLine("已删除文件夹 " + item.InstallLocation);
                    }
                    catch (Exception ex)
                    {
                        log.AppendLine("文件夹删除失败：" + ex.Message);
                    }
                }
                if (item.Arp is { } arp)
                {
                    try
                    {
                        DeleteArpEntry(arp);
                        log.AppendLine("已删除注册表项 " + arp.RegistryPath);
                    }
                    catch (Exception ex)
                    {
                        log.AppendLine("注册表删除失败：" + ex.Message);
                    }
                }
                return new AppOperationResult(true, 0, log.ToString(), "Success");
            }
            catch (Exception ex)
            {
                return new AppOperationResult(false, -1, log.ToString() + ex.Message, "Failure");
            }
        }, cancellationToken);
    }

    public static void DeleteArpEntry(ArpAppInfo arp)
    {
        using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(arp.Hive, arp.View);
        baseKey.DeleteSubKeyTree(arp.SubKey, throwOnMissingSubKey: false);
    }
}
