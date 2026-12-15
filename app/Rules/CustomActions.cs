using System.Text;
using DeepSeekCHAN.Services;
using Microsoft.Win32;

namespace DeepSeekCHAN.Rules;

public sealed record CustomProbeResult(
    bool Supported,
    bool Applicable,
    bool RequiresAdmin,
    long Bytes,
    int Items,
    string? Reason = null);

public static class CustomActions
{
    private static readonly string[] SupportedNames =
    {
        "DismComponentCleanup",
        "DismCompactOs",
        "WindowsUpdateHistoryCleanup",
        "WindowsDefenderHistoryCleanup",
        "NCCorruptedAppXOnlineCleanup",
        "DismAppxsCleanup",
        "NCSRPointOnlineCleanup",
        "NCPackageCacheFolderCleanup",
        "NCVSPackageCacheCleanup",
        "NCWinEventLogOnlineCleanup",
        "NCInstallerFolderCleanup",
        "NCOtherLogsCleanup",
    };

    public static bool IsSupported(string? procName) =>
        procName is not null && SupportedNames.Contains(procName, StringComparer.OrdinalIgnoreCase);

    public static CustomProbeResult Probe(ActionNode action, ScanContext context, CancellationToken cancellationToken)
    {
        var name = action.ProcName ?? "";
        if (!IsSupported(name))
        {
            return new CustomProbeResult(false, false, false, 0, 0, name switch
            {
                "DismHardLinkMerge" => "硬链接合并需要遍历整个系统卷，暂未安全实现",
                _ => "暂未实现",
            });
        }

        try
        {
            return name.ToLowerInvariant() switch
            {
                "dismcomponentcleanup" => new CustomProbeResult(true, true, true, 0, 0),
                "dismcompactos" => ProbeCompactOs(cancellationToken),
                "windowsupdatehistorycleanup" => ProbeWindowsUpdateHistory(),
                "windowsdefenderhistorycleanup" => ProbeDefenderHistory(),
                "ncwineventlogonlinecleanup" => ProbeWindowsEventLogs(cancellationToken),
                "nccorruptedappxonlinecleanup" => ProbeAppx("corrupted", cancellationToken),
                "dismappxscleanup" => action.Flags?.Contains("All", StringComparison.OrdinalIgnoreCase) == true ? ProbeAppx("all", cancellationToken) : ProbeOldAppx(cancellationToken),
                "ncinstallerfoldercleanup" => ProbeInstallerCache(),
                "ncsrpointonlinecleanup" => ProbeRestorePoints(cancellationToken),
                "ncpackagecachefoldercleanup" => ProbeDirectory(CommonAppData("Package Cache")),
                "ncvspackagecachecleanup" => ProbeDirectory(CommonAppData("Microsoft", "VisualStudio", "Packages")),
                "ncotherlogscleanup" => ProbeOtherLogs(cancellationToken),
                _ => new CustomProbeResult(false, false, false, 0, 0, "暂未实现"),
            };
        }
        catch (Exception ex)
        {
            return new CustomProbeResult(true, false, false, 0, 0, ex.Message);
        }
    }

    public static async Task<int> ExecuteAsync(ActionNode action, IProgress<string>? log, CancellationToken cancellationToken)
    {
        var name = action.ProcName ?? "";
        try
        {
            return name.ToLowerInvariant() switch
            {
                "dismcomponentcleanup" => await DismComponentCleanup(action, log, cancellationToken),
                "dismcompactos" => await DismCompactOs(log, cancellationToken),
                "windowsupdatehistorycleanup" => await CleanWindowsUpdateHistory(log, cancellationToken),
                "windowsdefenderhistorycleanup" => await CleanDefenderHistory(log, cancellationToken),
                "ncwineventlogonlinecleanup" => await CleanWindowsEventLogs(log, cancellationToken),
                "nccorruptedappxonlinecleanup" => await CleanAppx("corrupted", log, cancellationToken),
                "dismappxscleanup" => action.Flags?.Contains("All", StringComparison.OrdinalIgnoreCase) == true ? await CleanAppx("all", log, cancellationToken) : await CleanOldAppx(log, cancellationToken),
                "ncinstallerfoldercleanup" => CleanInstallerCache(log),
                "ncsrpointonlinecleanup" => await CleanRestorePoints(log, cancellationToken),
                "ncpackagecachefoldercleanup" => DeleteDirectory(CommonAppData("Package Cache"), log),
                "ncvspackagecachecleanup" => DeleteDirectory(CommonAppData("Microsoft", "VisualStudio", "Packages"), log),
                "ncotherlogscleanup" => CleanOtherLogs(log, cancellationToken),
                _ => -1,
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log?.Report(ex.Message);
            return 1;
        }
    }

    private static async Task<int> DismComponentCleanup(ActionNode action, IProgress<string>? log, CancellationToken cancellationToken)
    {
        var args = "/Online /Cleanup-Image /StartComponentCleanup";
        if (action.Flags?.Contains('1') == true) args += " /ResetBase";
        log?.Report("dism.exe " + args);
        var result = await ProcessRunner.RunAsync("dism.exe", args, cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
        if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
        return result.ExitCode;
    }

    private static CustomProbeResult ProbeCompactOs(CancellationToken cancellationToken)
    {
        var result = ProcessRunner.RunAsync("compact.exe", "/CompactOS:query", cancellationToken).GetAwaiter().GetResult();
        var text = (result.Output + " " + result.Error).Trim();
        var enabled = text.Contains("enabled", StringComparison.OrdinalIgnoreCase)
                      || text.Contains("已启用", StringComparison.OrdinalIgnoreCase)
                      || text.Contains("已开启", StringComparison.OrdinalIgnoreCase);
        return new CustomProbeResult(true, !enabled, true, 0, 0);
    }

    private static async Task<int> DismCompactOs(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var compression = string.IsNullOrWhiteSpace(App.Settings.CompactOsCompression)
            ? "Xpress4k"
            : App.Settings.CompactOsCompression;
        var args = "/CompactOS:always /EXE:" + compression;
        log?.Report("compact.exe " + args);
        var result = await ProcessRunner.RunAsync("compact.exe", args, cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
        if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
        return result.ExitCode;
    }

    private static CustomProbeResult ProbeWindowsUpdateHistory()
    {
        var root = WindowsDirectory();
        var files = new List<FileInfo>();
        var dataStore = Path.Combine(root, "SoftwareDistribution", "DataStore");
        foreach (var name in new[] { "DataStore.edb", "DataStore.jfm" })
        {
            var path = Path.Combine(dataStore, name);
            if (File.Exists(path)) files.Add(new FileInfo(path));
        }
        foreach (var name in new[] { "edb.log", "edb.chk", "tmp.edb" })
        {
            var path = Path.Combine(dataStore, "Logs", name);
            if (File.Exists(path)) files.Add(new FileInfo(path));
        }
        var uso = CommonAppData("USOPrivate", "UpdateStore");
        if (Directory.Exists(uso))
        {
            try { files.AddRange(new DirectoryInfo(uso).EnumerateFiles("*", SearchOption.TopDirectoryOnly)); }
            catch { }
        }
        var bytes = files.Sum(f => f.Length);
        return new CustomProbeResult(true, files.Count > 0, true, bytes, files.Count);
    }

    private static async Task<int> CleanWindowsUpdateHistory(IProgress<string>? log, CancellationToken cancellationToken)
    {
        foreach (var service in new[] { "usosvc", "wuauserv" })
        {
            var stop = await ProcessRunner.RunAsync("net.exe", "stop " + service, cancellationToken);
            log?.Report($"net stop {service}: {stop.ExitCode}");
        }

        var errors = 0;
        try
        {
            var root = WindowsDirectory();
            var dataStore = Path.Combine(root, "SoftwareDistribution", "DataStore");
            foreach (var name in new[] { "DataStore.edb", "DataStore.jfm" })
            {
                var path = Path.Combine(dataStore, name);
                if (!File.Exists(path)) continue;
                try { File.Delete(path); log?.Report("已删除 " + path); }
                catch (Exception ex) { errors++; log?.Report(path + ": " + ex.Message); }
            }
            foreach (var name in new[] { "edb.log", "edb.chk", "tmp.edb" })
            {
                var path = Path.Combine(dataStore, "Logs", name);
                if (!File.Exists(path)) continue;
                try { File.Delete(path); log?.Report("已删除 " + path); }
                catch (Exception ex) { errors++; log?.Report(path + ": " + ex.Message); }
            }

            var uso = CommonAppData("USOPrivate", "UpdateStore");
            if (Directory.Exists(uso))
            {
                foreach (var file in Directory.EnumerateFiles(uso, "*", SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try { File.Delete(file); log?.Report("已删除 " + file); }
                    catch (Exception ex) { errors++; log?.Report(file + ": " + ex.Message); }
                }
            }
        }
        finally
        {
            foreach (var service in new[] { "wuauserv", "usosvc" })
            {
                var start = await ProcessRunner.RunAsync("net.exe", "start " + service, cancellationToken);
                log?.Report($"net start {service}: {start.ExitCode}");
            }

            try { await ProcessRunner.RunAsync("UsoClient.exe", "RefreshSettings", cancellationToken); }
            catch { }
        }

        return errors == 0 ? 0 : 1;
    }

    private static CustomProbeResult ProbeDefenderHistory()
    {
        var root = CommonAppData("Microsoft", "Windows Defender");
        var service = Path.Combine(root, "Scans", "History", "Service");
        var quarantine = Path.Combine(root, "Quarantine");
        long bytes = 0;
        var count = 0;
        foreach (var dir in new[] { service, quarantine })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(file).Length; count++; } catch { }
                }
            }
            catch { }
        }
        var scans = Path.Combine(root, "Scans");
        if (Directory.Exists(scans))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(scans, "mpenginedb.db*", SearchOption.TopDirectoryOnly))
                {
                    try { bytes += new FileInfo(file).Length; count++; } catch { }
                }
            }
            catch { }
        }
        return new CustomProbeResult(true, count > 0, true, bytes, count);
    }

    private static async Task<int> CleanDefenderHistory(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var root = CommonAppData("Microsoft", "Windows Defender");
        var stopped = new List<string>();
        foreach (var service in new[] { "WinDefend", "WdNisSvc" })
        {
            var stop = await ProcessRunner.RunAsync("net.exe", "stop " + service, cancellationToken);
            if (stop.ExitCode == 0) stopped.Add(service);
            log?.Report($"net stop {service}: {stop.ExitCode}");
        }

        var errors = 0;
        try
        {
            foreach (var dir in new[]
            {
                Path.Combine(root, "Scans", "History", "Service"),
                Path.Combine(root, "Quarantine")
            })
            {
                errors += DeleteTree(dir, log);
            }

            var scans = Path.Combine(root, "Scans");
            if (Directory.Exists(scans))
            {
                foreach (var file in Directory.EnumerateFiles(scans, "mpenginedb.db*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(file); log?.Report("已删除 " + file); }
                    catch (Exception ex) { errors++; log?.Report(file + ": " + ex.Message); }
                }
            }
        }
        finally
        {
            foreach (var service in stopped)
            {
                var start = await ProcessRunner.RunAsync("net.exe", "start " + service, cancellationToken);
                log?.Report($"net start {service}: {start.ExitCode}");
            }
        }

        if (errors > 0)
        {
            log?.Report(Loc.Get("L.Cleanup.DefenderTamper"));
            return 1;
        }
        return 0;
    }

    private static int DeleteTree(string path, IProgress<string>? log)
    {
        if (!Directory.Exists(path)) return 0;
        var errors = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray())
            {
                try { File.Delete(file); }
                catch (Exception ex) { errors++; log?.Report(file + ": " + ex.Message); }
            }
            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length).ToArray())
            {
                try { Directory.Delete(dir); }
                catch (Exception ex) { errors++; log?.Report(dir + ": " + ex.Message); }
            }
            Directory.Delete(path);
            log?.Report("已删除 " + path);
        }
        catch (Exception ex) { errors++; log?.Report(path + ": " + ex.Message); }
        return errors;
    }

    private static CustomProbeResult ProbeDirectory(string path)
    {
        if (!Directory.Exists(path)) return new CustomProbeResult(true, false, true, 0, 0);
        long bytes = 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(file).Length; count++; } catch { }
            }
        }
        catch { }
        return new CustomProbeResult(true, count > 0, true, bytes, count);
    }

    private static CustomProbeResult ProbeWindowsEventLogs(CancellationToken cancellationToken)
    {
        var result = ProcessRunner.RunAsync("wevtutil.exe", "el", cancellationToken).GetAwaiter().GetResult();
        var count = (result.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        return new CustomProbeResult(true, count > 0, true, 0, count);
    }

    private static async Task<int> CleanWindowsEventLogs(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var list = await ProcessRunner.RunAsync("wevtutil.exe", "el", cancellationToken);
        var logs = (list.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        var errors = 0;
        foreach (var name in logs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ProcessRunner.RunAsync("wevtutil.exe", "cl \"" + name + "\"", cancellationToken);
            if (result.ExitCode != 0) errors++;
        }
        log?.Report($"已清理 {logs.Length - errors}/{logs.Length} 个事件日志");
        return errors == 0 ? 0 : 1;
    }

    private static CustomProbeResult ProbeRestorePoints(CancellationToken cancellationToken)
    {
        var result = ProcessRunner.RunAsync("vssadmin.exe", "list shadows", cancellationToken).GetAwaiter().GetResult();
        var text = result.Output + " " + result.Error;
        var count = text.Split('\n').Count(line =>
            line.Contains("Shadow Copy ID", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("卷影副本 ID", StringComparison.OrdinalIgnoreCase));
        return new CustomProbeResult(true, count > 0, true, 0, count);
    }

    private static async Task<int> CleanRestorePoints(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync("vssadmin.exe", "delete shadows /for=C: /all /quiet", cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
        if (result.ExitCode != 0)
        {
            if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
            return result.ExitCode;
        }

        var checkpoint = await ProcessRunner.RunAsync("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"Checkpoint-Computer -Description 'DeepSeekCHAN' -RestorePointType MODIFY_SETTINGS\"",
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(checkpoint.Output)) log?.Report(checkpoint.Output.Trim());
        return 0;
    }

    private static CustomProbeResult ProbeAppx(string mode, CancellationToken cancellationToken)
    {
        if (mode == "none")
            return new CustomProbeResult(false, false, false, 0, 0, "旧版 Appx 清理暂未安全实现");

        var script = mode == "all"
            ? "$apps=@(Get-AppxPackage -AllUsers | Where-Object { $_.SignatureKind -eq 'System' -and -not $_.NonRemovable -and -not $_.IsFramework }); $bytes=0; foreach($a in $apps){try{$bytes+=(Get-ChildItem -LiteralPath $a.InstallLocation -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum}catch{}}; Write-Output ($apps.Count.ToString()+'|'+$bytes)"
            : "$apps=@(Get-AppxPackage -AllUsers | Where-Object { $_.Status -ne 'Ok' }); $bytes=0; foreach($a in $apps){try{$bytes+=(Get-ChildItem -LiteralPath $a.InstallLocation -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum}catch{}}; Write-Output ($apps.Count.ToString()+'|'+$bytes)";
        var (count, bytes, _) = RunPowerShellProbe(script, cancellationToken);
        return new CustomProbeResult(true, count > 0, true, bytes, count);
    }

    private static async Task<int> CleanAppx(string mode, IProgress<string>? log, CancellationToken cancellationToken)
    {
        if (mode == "none") return -1;
        var remove = mode == "all"
            ? "$apps=@(Get-AppxPackage -AllUsers | Where-Object { $_.SignatureKind -eq 'System' -and -not $_.NonRemovable -and -not $_.IsFramework }); foreach($a in $apps){ Remove-AppxPackage -Package $a.PackageFullName -AllUsers -ErrorAction SilentlyContinue }"
            : "$apps=@(Get-AppxPackage -AllUsers | Where-Object { $_.Status -ne 'Ok' }); foreach($a in $apps){ Remove-AppxPackage -Package $a.PackageFullName -AllUsers -ErrorAction SilentlyContinue }";
        var path = WriteTempScript(remove);
        try
        {
            var result = await ProcessRunner.RunAsync("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + path + "\"", cancellationToken);
            if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
            if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
            return result.ExitCode;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private const string OldAppxProbeScript = @"
$ErrorActionPreference='SilentlyContinue'
$all=@(Get-AppxPackage -AllUsers)
$victims=New-Object System.Collections.ArrayList
foreach($g in ($all | Group-Object PackageFamilyName)) {
  $ordered=@($g.Group | Sort-Object { try { [version]$_.Version } catch { [version]'0.0.0.0' } } -Descending)
  if($ordered.Count -lt 2){ continue }
  for($i=1;$i -lt $ordered.Count;$i++){
    $p=$ordered[$i]
    if($p.IsFramework -or $p.NonRemovable){ continue }
    $states=@($p.PackageUserInformation | ForEach-Object { $_.InstallState })
    $active=@($states | Where-Object { $_ -and $_ -ne 'Staged' })
    if($states.Count -eq 0 -or $active.Count -eq 0){ [void]$victims.Add($p) }
  }
}
$bytes=0
foreach($p in $victims){ try { $bytes+=(Get-ChildItem -LiteralPath $p.InstallLocation -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum } catch {} }
Write-Output ($victims.Count.ToString()+'|'+$bytes)
""";

    private const string OldAppxCleanScript = @"
$ErrorActionPreference='SilentlyContinue'
$all=@(Get-AppxPackage -AllUsers)
$victims=New-Object System.Collections.ArrayList
foreach($g in ($all | Group-Object PackageFamilyName)) {
  $ordered=@($g.Group | Sort-Object { try { [version]$_.Version } catch { [version]'0.0.0.0' } } -Descending)
  if($ordered.Count -lt 2){ continue }
  for($i=1;$i -lt $ordered.Count;$i++){
    $p=$ordered[$i]
    if($p.IsFramework -or $p.NonRemovable){ continue }
    $states=@($p.PackageUserInformation | ForEach-Object { $_.InstallState })
    $active=@($states | Where-Object { $_ -and $_ -ne 'Staged' })
    if($states.Count -eq 0 -or $active.Count -eq 0){ [void]$victims.Add($p) }
  }
}
$removed=0
foreach($p in $victims){ try { Remove-AppxPackage -Package $p.PackageFullName -AllUsers -ErrorAction Stop; $removed++ } catch {} }
Write-Output ('removed='+$removed)
""";

    private static CustomProbeResult ProbeOldAppx(CancellationToken cancellationToken)
    {
        var (count, bytes, _) = RunPowerShellProbe(OldAppxProbeScript, cancellationToken);
        return new CustomProbeResult(true, count > 0, true, bytes, count);
    }

    private static async Task<int> CleanOldAppx(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var path = WriteTempScript(OldAppxCleanScript);
        try
        {
            var result = await ProcessRunner.RunAsync("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + path + "\"", cancellationToken);
            if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
            if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
            return result.ExitCode;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private sealed record PatchCacheEntry(string RegistryPath, string PatchCode, string FilePath);

    private static List<PatchCacheEntry> FindSupersededPatchCache()
    {
        var result = new List<PatchCacheEntry>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var userData = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData");
            if (userData is null) return result;

            var productPatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sidName in userData.GetSubKeyNames())
            {
                using var sid = userData.OpenSubKey(sidName);
                using var products = sid?.OpenSubKey("Products");
                if (products is null) continue;
                foreach (var productName in products.GetSubKeyNames())
                {
                    using var product = products.OpenSubKey(productName);
                    using var patches = product?.OpenSubKey("Patches");
                    if (patches is null) continue;
                    foreach (var patchName in patches.GetSubKeyNames()) productPatches.Add(patchName);
                }
            }

            foreach (var sidName in userData.GetSubKeyNames())
            {
                using var sid = userData.OpenSubKey(sidName);
                using var patches = sid?.OpenSubKey("Patches");
                if (patches is null) continue;
                foreach (var patchCode in patches.GetSubKeyNames())
                {
                    if (productPatches.Contains(patchCode)) continue;
                    using var patch = patches.OpenSubKey(patchCode);
                    var file = patch?.GetValue("LocalPackage") as string;
                    if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) continue;
                    if (!Path.GetFullPath(file).StartsWith(WindowsDirectory() + "\\Installer\\", StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(new PatchCacheEntry(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\" + sidName + "\\Patches\\" + patchCode, patchCode, file));
                }
            }
        }
        catch { }
        return result;
    }

    private static CustomProbeResult ProbeInstallerCache()
    {
        var entries = FindSupersededPatchCache();
        long bytes = 0;
        foreach (var entry in entries) { try { bytes += new FileInfo(entry.FilePath).Length; } catch { } }
        return new CustomProbeResult(true, entries.Count > 0, true, bytes, entries.Count);
    }

    private static int CleanInstallerCache(IProgress<string>? log)
    {
        var entries = FindSupersededPatchCache();
        if (entries.Count == 0) return 0;
        var failed = 0;
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (var entry in entries)
        {
            try
            {
                File.Delete(entry.FilePath);
                try { baseKey.DeleteSubKeyTree(entry.RegistryPath, false); } catch { }
                log?.Report("已删除 " + entry.FilePath);
            }
            catch (Exception ex)
            {
                failed++;
                log?.Report(entry.FilePath + ": " + ex.Message);
            }
        }
        return failed > 0 ? 1 : 0;
    }

    private static (int Count, long Bytes, string Path) RunPowerShellProbe(string script, CancellationToken cancellationToken)
    {
        var path = WriteTempScript(script);
        try
        {
            var result = ProcessRunner.RunAsync("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + path + "\"", cancellationToken).GetAwaiter().GetResult();
            var line = (result.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()?.Trim() ?? "";
            var parts = line.Split('|');
            if (parts.Length == 2 && int.TryParse(parts[0], out var count) && long.TryParse(parts[1], out var bytes))
                return (count, bytes, path);
            return (0, 0, path);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static string WriteTempScript(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "dsc-probe-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, script, new UTF8Encoding(false));
        return path;
    }

    private static int DeleteDirectory(string path, IProgress<string>? log)
    {
        if (!Directory.Exists(path)) return 0;
        try
        {
            Directory.Delete(path, true);
            log?.Report("已删除 " + path);
            return 0;
        }
        catch (Exception ex)
        {
            log?.Report(path + ": " + ex.Message);
            return 1;
        }
    }

    private static CustomProbeResult ProbeOtherLogs(CancellationToken cancellationToken)
    {
        long bytes = 0;
        var items = 0;
        WalkOtherLogs((_, _, size, count) =>
        {
            bytes += size;
            items += count;
        }, cancellationToken);
        return new CustomProbeResult(true, items > 0, false, bytes, items);
    }

    private static int CleanOtherLogs(IProgress<string>? log, CancellationToken cancellationToken)
    {
        var errors = 0;
        long bytes = 0;
        var items = 0;
        WalkOtherLogs((path, isDirectory, size, count) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (isDirectory) Directory.Delete(path, true);
                else File.Delete(path);
                bytes += size;
                items += count;
                log?.Report(Loc.Get("L.Cleanup.OtherLogsDeleted") + " " + path);
            }
            catch (Exception ex)
            {
                errors++;
                log?.Report(path + ": " + ex.Message);
            }
        }, cancellationToken);
        log?.Report(string.Format(Loc.Get("L.Cleanup.OtherLogsSummary"), items, bytes));
        return errors == 0 ? 0 : 1;
    }

    /// <summary>
    /// 遍历系统盘，找出未被其他日志条目覆盖的 .log 文件，以及名为 log/logs 的文件夹（整目录作为目标）。
    /// 跳过重解析点、受保护目录和上述日志条目已覆盖的路径。
    /// </summary>
    private static void WalkOtherLogs(Action<string, bool, long, int> onTarget, CancellationToken cancellationToken)
    {
        var root = Path.GetPathRoot(WindowsDirectory()) ?? "C:\\";
        if (!root.EndsWith('\\')) root += "\\";
        var windows = WindowsDirectory().TrimEnd('\\');
        var programData = CommonAppData().TrimEnd('\\');
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        var usersRoot = Path.Combine(root, "Users");
        var skip = new List<string>();
        void AddSkip(string path)
        {
            if (!string.IsNullOrWhiteSpace(path)) skip.Add(path.TrimEnd('\\') + "\\");
        }

        foreach (var part in new[]
        {
            "WinSxS", "Installer", "SoftwareDistribution", "LiveKernelReports", "Logs", "Panther",
            "Performance\\WinSAT", "System32\\winevt", "System32\\WDI\\LogFiles", "System32\\LogFiles",
            "debug", "CbsTemp", "System32\\DriverStore", "SysWOW64\\DriverStore",
        })
        {
            AddSkip(Path.Combine(windows, part.Replace('/', '\\')));
        }
        foreach (var part in new[]
        {
            "USOShared\\Logs", "USOPrivate\\UpdateStore", "Microsoft\\Windows\\WER",
            "Microsoft\\Windows Defender", "Microsoft\\Microsoft Antimalware", "Microsoft\\ClickToRun",
        })
        {
            AddSkip(Path.Combine(programData, part));
        }
        AddSkip(Path.Combine(programFiles, "WindowsApps"));
        AddSkip(Path.Combine(root, "$Recycle.Bin"));
        AddSkip(Path.Combine(root, "System Volume Information"));

        try
        {
            foreach (var user in Directory.GetDirectories(usersRoot))
            {
                foreach (var part in new[]
                {
                    "AppData\\Local\\Microsoft\\Windows\\WER",
                    "AppData\\Local\\Microsoft\\VisualStudio\\SettingsLogs",
                    "AppData\\Local\\DBG",
                    "AppData\\Local\\MigWiz",
                })
                {
                    AddSkip(Path.Combine(user, part));
                }
            }
        }
        catch
        {
            // 用户目录枚举失败不影响其余扫描。
        }

        bool IsSkipped(string directory)
        {
            string full;
            try { full = Path.GetFullPath(directory).TrimEnd('\\') + "\\"; }
            catch { return true; }
            foreach (var prefix in skip)
            {
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        bool IsCoveredLogFile(string path)
        {
            var parent = (Path.GetDirectoryName(path) ?? string.Empty).ToLowerInvariant();
            if (parent == windows.ToLowerInvariant()) return true;
            if (parent.StartsWith(usersRoot.ToLowerInvariant() + "\\")
                && (parent.EndsWith("\\appdata\\local\\microsoft\\windows", StringComparison.Ordinal)
                    || parent.EndsWith("\\appdata\\roaming\\microsoft\\windows", StringComparison.Ordinal)))
            {
                return true;
            }
            var lower = path.ToLowerInvariant();
            if (lower.Contains("\\appdata\\local\\microsoft\\clr_", StringComparison.Ordinal)) return true;
            if (lower.Contains("\\appdata\\local\\packages\\", StringComparison.Ordinal)
                && (lower.Contains("\\ac\\microsoft\\clr_", StringComparison.Ordinal)
                    || lower.Contains("\\ac\\#!\\microsoft\\clr_", StringComparison.Ordinal)))
            {
                return true;
            }
            return false;
        }

        static void MeasureDirectory(string directory, CancellationToken token, out long bytes, out int files)
        {
            long total = 0;
            var count = 0;
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var current = pending.Pop();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(current); }
                catch { continue; }
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(entry); }
                    catch { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                        continue;
                    }
                    count++;
                    try { total += new FileInfo(entry).Length; }
                    catch { }
                }
            }
            bytes = total;
            files = count;
        }

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = stack.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(directory); }
            catch { continue; }
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (IsSkipped(entry)) continue;
                    var name = Path.GetFileName(entry);
                    if (name.Equals("log", StringComparison.OrdinalIgnoreCase) || name.Equals("logs", StringComparison.OrdinalIgnoreCase))
                    {
                        MeasureDirectory(entry, cancellationToken, out var bytes, out var files);
                        onTarget(entry, true, bytes, files);
                        continue;
                    }
                    stack.Push(entry);
                    continue;
                }
                if (!entry.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsCoveredLogFile(entry)) continue;
                long length = 0;
                try { length = new FileInfo(entry).Length; }
                catch { }
                onTarget(entry, false, length, 1);
            }
        }
    }

    private static string WindowsDirectory()
    {
        var path = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return string.IsNullOrWhiteSpace(path) ? "C:\\Windows" : path;
    }

    private static string CommonAppData(params string[] parts) =>
        Path.Combine(new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }
            .Concat(parts).ToArray());
}