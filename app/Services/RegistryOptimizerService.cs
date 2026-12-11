using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services;

public static class RegistryOptimizerService
{
    private sealed record HiveTarget(string Name, RegHiveKind Hive, string RootName, string KeyPath, string? FilePath);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyEx(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegReplaceKey(IntPtr hKey, string? subKey, string newFile, string? backupFile);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public Luid Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    private const uint TokenAdjustPrivileges = 0x20;
    private const uint TokenQuery = 0x8;
    private const uint SePrivilegeEnabled = 0x2;

    private static void EnableRestorePrivileges()
    {
        if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, TokenAdjustPrivileges | TokenQuery, out var token)) return;
        try
        {
            foreach (var name in new[] { "SeRestorePrivilege", "SeBackupPrivilege" })
            {
                if (!LookupPrivilegeValue(null, name, out var luid)) continue;
                var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
                AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally { CloseHandle(token); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly IntPtr Hklm = new(unchecked((int)0x80000002));
    private static readonly IntPtr Hku = new(unchecked((int)0x80000003));
    private const uint KeyRead = 0x20019;
    private const uint KeyAllAccess = 0xF003F;

    public static async Task<List<HiveAnalysis>> AnalyzeAsync(IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => await Task.Run(() => Analyze(progress, cancellationToken), cancellationToken);

    private static List<HiveAnalysis> Analyze(IProgress<string>? progress, CancellationToken token)
    {
        var result = new List<HiveAnalysis>();
        var directory = Path.Combine(Path.GetTempPath(), "DeepSeekCHAN");
        Directory.CreateDirectory(directory);
        foreach (var target in Targets())
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(target.Name);
            var temp = Path.Combine(directory, "reg-" + target.Name.Replace("\\", "-") + "-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var original = target.FilePath is { Length: > 0 } path && File.Exists(path) ? new FileInfo(path).Length : 0L;
                var save = ProcessRunner.RunAsync("reg.exe", "save \"" + target.RootName + "\" \"" + temp + "\" /y", token)
                    .GetAwaiter().GetResult();
                var saved = File.Exists(temp) ? new FileInfo(temp).Length : 0L;
                var ok = save.ExitCode == 0 && saved > 0;
                result.Add(new HiveAnalysis(target.Name, target.RootName, target.FilePath ?? "", original, saved, ok,
                    ok ? "" : FirstLine(save.Error + save.Output)));
            }
            catch (Exception ex)
            {
                result.Add(new HiveAnalysis(target.Name, target.RootName, target.FilePath ?? "", 0, 0, false, ex.Message));
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        return result;
    }

    public static async Task<RegistryOptimizeResult> OptimizeAsync(IEnumerable<HiveAnalysis> selected,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => await Task.Run(() => Optimize(selected, progress, cancellationToken), cancellationToken);

    private static RegistryOptimizeResult Optimize(IEnumerable<HiveAnalysis> selected, IProgress<string>? progress,
        CancellationToken token)
    {
        EnableRestorePrivileges();
        var targets = Targets().ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var directory = Path.Combine(Path.GetTempPath(), "DeepSeekCHAN");
        Directory.CreateDirectory(directory);
        var optimized = 0;
        var failed = 0;
        long saved = 0;
        var reboot = false;
        var details = new List<string>();
        foreach (var analysis in selected)
        {
            token.ThrowIfCancellationRequested();
            if (!targets.TryGetValue(analysis.Name, out var target)) continue;
            progress?.Report(target.Name);
            var temp = Path.Combine(directory, "regopt-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var save = ProcessRunner.RunAsync("reg.exe", "save \"" + target.RootName + "\" \"" + temp + "\" /y", token)
                    .GetAwaiter().GetResult();
                if (save.ExitCode != 0 || !File.Exists(temp)) { failed++; details.Add(target.Name + ": 导出失败"); continue; }
                var before = analysis.OriginalBytes > 0 ? analysis.OriginalBytes : analysis.SavedBytes;
                var after = new FileInfo(temp).Length;
                var backup = (target.FilePath is { Length: > 0 } path ? path : Path.Combine(directory, target.Name)) + ".wrcbackup";
                try { if (target.FilePath is { Length: > 0 } source && File.Exists(source)) File.Copy(source, backup, true); } catch { }
                if (Replace(target, temp, backup))
                {
                    optimized++;
                    if (before > after) saved += before - after;
                    reboot = true;
                }
                else
                {
                    failed++;
                    details.Add(target.Name + ": RegReplaceKey 失败 " + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                failed++;
                details.Add(target.Name + ": " + ex.Message);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        return new RegistryOptimizeResult(optimized, failed, saved, reboot, string.Join(Environment.NewLine, details));
    }

    private static bool Replace(HiveTarget target, string newFile, string backup)
    {
        var root = target.Hive == RegHiveKind.Users ? Hku : Hklm;
        var sub = target.KeyPath;
        if (sub.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase)) sub = sub["HKEY_LOCAL_MACHINE\\".Length..];
        if (sub.StartsWith("HKEY_USERS\\", StringComparison.OrdinalIgnoreCase)) sub = sub["HKEY_USERS\\".Length..];
        var open = RegOpenKeyEx(root, sub, 0, KeyAllAccess, out var key);
        if (open != 0) return false;
        try { return RegReplaceKey(key, null, newFile, backup) != 0 ? false : true; }
        finally { RegCloseKey(key); }
    }

    private static IEnumerable<HiveTarget> Targets()
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "config");
        foreach (var name in new[] { "SYSTEM", "SOFTWARE", "SECURITY", "COMPONENTS" })
            yield return new HiveTarget(name, RegHiveKind.LocalMachine, "HKEY_LOCAL_MACHINE\\" + name,
                "HKEY_LOCAL_MACHINE\\" + name, Path.Combine(config, name));
        var defaultFile = Path.Combine(config, "DEFAULT");
        yield return new HiveTarget("DEFAULT", RegHiveKind.Users, "HKEY_USERS\\.DEFAULT",
            "HKEY_USERS\\.DEFAULT", defaultFile);

        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        if (!string.IsNullOrEmpty(sid))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return new HiveTarget("NTUSER (" + sid + ")", RegHiveKind.Users, "HKEY_USERS\\" + sid,
                "HKEY_USERS\\" + sid, Path.Combine(profile, "NTUSER.DAT"));
            var classes = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "UsrClass.dat");
            yield return new HiveTarget("UsrClass (" + sid + ")", RegHiveKind.Users, "HKEY_USERS\\" + sid + "_Classes",
                "HKEY_USERS\\" + sid + "_Classes", classes);
        }
    }

    private static string FirstLine(string text) => text.Split('\n').FirstOrDefault(x => x.Trim().Length > 0)?.Trim() ?? "";
}