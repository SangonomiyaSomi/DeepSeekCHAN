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

/// <summary>Actual successful work reported by a custom cleaner, independent of scan estimates.</summary>
public sealed class CustomCleanMetrics
{
    public bool HasReport { get; private set; }
    public long SucceededBytes { get; private set; }
    public int SucceededItems { get; private set; }

    public void Report(long bytes, int items)
    {
        HasReport = true;
        if (bytes > 0) SucceededBytes += bytes;
        if (items > 0) SucceededItems += items;
    }
}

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
        "NCDeliveryOptimizationCacheCleanup",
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
                "ncdeliveryoptimizationcachecleanup" => ProbeDeliveryOptimizationCache(cancellationToken),
                _ => new CustomProbeResult(false, false, false, 0, 0, "暂未实现"),
            };
        }
        catch (Exception ex)
        {
            // A failed probe must not look like "nothing to clean", especially for MFT/WMI queries.
            return new CustomProbeResult(true, false, true, 0, 0, ex.Message);
        }
    }

    public static async Task<int> ExecuteAsync(ActionNode action, IProgress<string>? log, CancellationToken cancellationToken,
        CustomCleanMetrics? metrics = null)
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
                "ncsrpointonlinecleanup" => await CleanRestorePoints(log, metrics, cancellationToken),
                "ncpackagecachefoldercleanup" => DeleteDirectory(CommonAppData("Package Cache"), log),
                "ncvspackagecachecleanup" => DeleteDirectory(CommonAppData("Microsoft", "VisualStudio", "Packages"), log),
                "ncotherlogscleanup" => CleanOtherLogs(log, metrics, cancellationToken),
                "ncdeliveryoptimizationcachecleanup" => await CleanDeliveryOptimizationCache(log, metrics, cancellationToken),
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

    private const string RestoreStorageProbeScript = """
        $ErrorActionPreference = 'Stop'
        try {
          $volume = Get-CimInstance -ClassName Win32_Volume -Filter "DriveLetter='C:'" | Select-Object -First 1
          if ($null -eq $volume) { throw 'System volume C: was not found.' }
          $volId = ([string]$volume.DeviceID).TrimEnd('\')
          $storage = @(Get-CimInstance -ClassName Win32_ShadowStorage | Where-Object { ([string]$_.Volume.DeviceID).TrimEnd('\') -ieq $volId })
          $copies = @(Get-CimInstance -ClassName Win32_ShadowCopy | Where-Object { ([string]$_.VolumeName).TrimEnd('\') -ieq $volId })
          [long]$used = 0
          foreach ($item in $storage) { $used += [long]$item.UsedSpace }
          Write-Output ($copies.Count.ToString() + '|' + $used.ToString())
        } catch {
          [Console]::Error.WriteLine($_.Exception.Message)
          exit 1
        }
        """;

    private sealed record RestoreStorageSnapshot(bool Success, long Bytes, long Count, string Error);

    private static RestoreStorageSnapshot QueryRestoreStorage(CancellationToken cancellationToken)
    {
        var result = RunPowerShellFileAsync(RestoreStorageProbeScript, cancellationToken).GetAwaiter().GetResult();
        if (result.ExitCode != 0)
            return new RestoreStorageSnapshot(false, 0, 0, (result.Error ?? "").Trim());
        var (count, bytes) = ParsePowerShellMetric(result.Output);
        return new RestoreStorageSnapshot(true, bytes, count, "");
    }

    private static CustomProbeResult ProbeRestorePoints(CancellationToken cancellationToken)
    {
        var snapshot = QueryRestoreStorage(cancellationToken);
        if (!snapshot.Success)
            return new CustomProbeResult(true, false, true, 0, 0, "无法读取系统还原点存储用量: " + snapshot.Error);
        var items = (int)Math.Min(snapshot.Count, int.MaxValue);
        return new CustomProbeResult(true, snapshot.Count > 0 || snapshot.Bytes > 0, true, snapshot.Bytes, items);
    }

    private static async Task<int> CleanRestorePoints(IProgress<string>? log, CustomCleanMetrics? metrics, CancellationToken cancellationToken)
    {
        // Measure the shadow storage that is about to be removed, not a localized vssadmin listing.
        var before = QueryRestoreStorage(cancellationToken);
        var result = await ProcessRunner.RunAsync("vssadmin.exe", "delete shadows /for=C: /all /quiet", cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
        if (result.ExitCode != 0)
        {
            if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
            return result.ExitCode;
        }

        if (before.Success)
            metrics?.Report(before.Bytes, (int)Math.Min(before.Count, int.MaxValue));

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

    private static async Task<ProcessResult> RunPowerShellFileAsync(string script, CancellationToken cancellationToken)
    {
        var path = WriteTempScript(script);
        try
        {
            return await ProcessRunner.RunAsync("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + path + "\"", cancellationToken);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static (long Count, long Bytes) ParsePowerShellMetric(string? output)
    {
        var line = (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?.Trim() ?? "";
        var parts = line.Split('|');
        if (parts.Length == 2 && long.TryParse(parts[0], out var count) && long.TryParse(parts[1], out var bytes))
            return (count, bytes);
        return (0, 0);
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
        foreach (var target in NtfsLogScanner.FindTargets(cancellationToken))
        {
            bytes += target.Bytes;
            items += target.Files;
        }
        return new CustomProbeResult(true, items > 0, true, bytes, items);
    }

    private static int CleanOtherLogs(IProgress<string>? log, CustomCleanMetrics? metrics, CancellationToken cancellationToken)
    {
        var targets = NtfsLogScanner.FindTargets(cancellationToken);
        metrics?.Report(0, 0);
        var errors = 0;
        long bytes = 0;
        var items = 0;
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var path = NtfsLogScanner.ToExtendedPath(target.Path);
                if (target.IsDirectory) Directory.Delete(path, true);
                else File.Delete(path);
                bytes += target.Bytes;
                items += target.Files;
                metrics?.Report(target.Bytes, target.Files);
                log?.Report(Loc.Get("L.Cleanup.OtherLogsDeleted") + " " + target.Path);
            }
            catch (Exception ex)
            {
                errors++;
                log?.Report(target.Path + ": " + ex.Message);
            }
        }
        log?.Report(string.Format(Loc.Get("L.Cleanup.OtherLogsSummary"), items, bytes));
        return errors == 0 ? 0 : 1;
    }

    private const string DeliveryOptimizationProbeScript = """
        $ErrorActionPreference = 'Stop'
        try {
          Import-Module DeliveryOptimization -ErrorAction Stop
          [long]$files = 0
          [long]$size = 0
          foreach ($snap in @(Get-DeliveryOptimizationPerfSnap -ErrorAction Stop)) {
            if ($null -ne $snap.Files) { $files += [long]$snap.Files }
            if ($null -ne $snap.CacheSizeBytes) { $size += [long]$snap.CacheSizeBytes }
          }
          Write-Output ($files.ToString() + '|' + $size.ToString())
        } catch {
          [Console]::Error.WriteLine($_.Exception.Message)
          exit 1
        }
        """;

    private const string DeliveryOptimizationCleanScript = """
        $ErrorActionPreference = 'Stop'
        try {
          Import-Module DeliveryOptimization -ErrorAction Stop
          function Get-CacheTotals {
            [long]$files = 0
            [long]$size = 0
            foreach ($snap in @(Get-DeliveryOptimizationPerfSnap -ErrorAction Stop)) {
              if ($null -ne $snap.Files) { $files += [long]$snap.Files }
              if ($null -ne $snap.CacheSizeBytes) { $size += [long]$snap.CacheSizeBytes }
            }
            return @($files, $size)
          }
          $before = @(Get-CacheTotals)
          if ($before[0] -gt 0 -or $before[1] -gt 0) {
            Delete-DeliveryOptimizationCache -IncludePinnedFiles -Force -ErrorAction Stop
          }
          $after = @(Get-CacheTotals)
          $removedFiles = [long]$before[0] - [long]$after[0]
          $removedSize = [long]$before[1] - [long]$after[1]
          if ($removedFiles -lt 0) { $removedFiles = 0 }
          if ($removedSize -lt 0) { $removedSize = 0 }
          Write-Output ($removedFiles.ToString() + '|' + $removedSize.ToString())
        } catch {
          [Console]::Error.WriteLine($_.Exception.Message)
          exit 1
        }
        """;

    private static CustomProbeResult ProbeDeliveryOptimizationCache(CancellationToken cancellationToken)
    {
        var result = RunPowerShellFileAsync(DeliveryOptimizationProbeScript, cancellationToken).GetAwaiter().GetResult();
        if (result.ExitCode != 0)
            return new CustomProbeResult(true, false, true, 0, 0, "无法查询传递优化缓存: " + (result.Error ?? "").Trim());
        var (files, bytes) = ParsePowerShellMetric(result.Output);
        return new CustomProbeResult(true, files > 0 || bytes > 0, true, bytes, (int)Math.Min(files, int.MaxValue));
    }

    private static async Task<int> CleanDeliveryOptimizationCache(IProgress<string>? log, CustomCleanMetrics? metrics, CancellationToken cancellationToken)
    {
        var result = await RunPowerShellFileAsync(DeliveryOptimizationCleanScript, cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.Output)) log?.Report(result.Output.Trim());
        if (result.ExitCode != 0)
        {
            if (!string.IsNullOrWhiteSpace(result.Error)) log?.Report(result.Error.Trim());
            return result.ExitCode;
        }

        var (removedFiles, removedBytes) = ParsePowerShellMetric(result.Output);
        metrics?.Report(removedBytes, (int)Math.Min(removedFiles, int.MaxValue));
        return 0;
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
