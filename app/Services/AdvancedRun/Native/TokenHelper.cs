using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DeepSeekCHAN.Services.AdvancedRun.Native;

public sealed class AdvancedRunException : Exception
{
    public string Key { get; }
    public string? Detail { get; }

    public AdvancedRunException(string key, string? detail = null) : base(detail ?? key)
    {
        Key = key;
        Detail = detail;
    }
}

internal static class TokenHelper
{
    internal static void EnablePrivileges(params string[] names)
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                NativeMethods.TokenAdjustPrivileges | NativeMethods.TokenQuery, out var token))
        {
            return;
        }

        try
        {
            foreach (var name in names)
            {
                if (!NativeMethods.LookupPrivilegeValue(null, name, out var luid))
                {
                    continue;
                }

                var privileges = new NativeMethods.TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privileges = new NativeMethods.LUID_AND_ATTRIBUTES { Luid = luid, Attributes = 2 },
                };
                NativeMethods.AdjustTokenPrivileges(token, false, ref privileges,
                    Marshal.SizeOf<NativeMethods.TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    internal static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static IntPtr CurrentProcessToken()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                NativeMethods.TokenAllAccess, out var token))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.TokenFailed",
                new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
        }

        return token;
    }

    internal static IntPtr ProcessToken(int processId)
    {
        var process = NativeMethods.OpenProcess(
            NativeMethods.ProcessQueryInformation | NativeMethods.ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ProcessOpenFailed",
                "PID " + processId + ": " + new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
        }

        try
        {
            if (!NativeMethods.OpenProcessToken(process,
                    NativeMethods.TokenAllAccess, out var token))
            {
                throw new AdvancedRunException("L.AdvancedRun.Native.TokenFailed",
                    "PID " + processId + ": " + new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
            }

            return token;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    internal static IntPtr DuplicatePrimary(IntPtr token)
    {
        if (!NativeMethods.DuplicateTokenEx(token, NativeMethods.TokenAllAccess, IntPtr.Zero,
                NativeMethods.SecurityImpersonation, NativeMethods.TokenPrimary, out var duplicate))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.TokenDuplicateFailed",
                new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
        }

        return duplicate;
    }

    internal static IntPtr ShellToken()
    {
        var shell = NativeMethods.GetShellWindow();
        if (shell != IntPtr.Zero)
        {
            NativeMethods.GetWindowThreadProcessId(shell, out var pid);
            if (pid != 0)
            {
                var token = ProcessToken((int)pid);
                try { return DuplicatePrimary(token); }
                finally { NativeMethods.CloseHandle(token); }
            }
        }

        var currentSession = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            try
            {
                if (process.SessionId != currentSession) continue;
                var token = ProcessToken(process.Id);
                try { return DuplicatePrimary(token); }
                finally { NativeMethods.CloseHandle(token); }
            }
            catch
            {
                // 尝试下一个 explorer。
            }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.NoShellToken");
    }

    internal static IntPtr SystemToken()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;
        var candidates = Process.GetProcessesByName("winlogon")
            .OrderByDescending(p => SafeSessionId(p) == currentSession)
            .ThenBy(p => p.Id);
        foreach (var process in candidates)
        {
            try
            {
                var token = ProcessToken(process.Id);
                try
                {
                    var primary = DuplicatePrimary(token);
                    TrySetCurrentSession(primary);
                    return primary;
                }
                finally { NativeMethods.CloseHandle(token); }
            }
            catch
            {
                // 尝试下一个 winlogon。
            }
        }

        foreach (var name in new[] { "services", "lsass" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var token = ProcessToken(process.Id);
                    try
                    {
                        var primary = DuplicatePrimary(token);
                        TrySetCurrentSession(primary);
                        return primary;
                    }
                    finally { NativeMethods.CloseHandle(token); }
                }
                catch
                {
                    // 继续。
                }
            }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.NoSystemToken");
    }

    internal static IntPtr TrustedInstallerToken()
    {
        EnsureServiceRunning("TrustedInstaller");
        foreach (var name in new[] { "TrustedInstaller", "TiWorker" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var token = ProcessToken(process.Id);
                    try
                    {
                        var primary = DuplicatePrimary(token);
                        TrySetCurrentSession(primary);
                        return primary;
                    }
                    finally { NativeMethods.CloseHandle(token); }
                }
                catch
                {
                    // 继续。
                }
            }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.NoTrustedInstallerToken");
    }

    internal static IntPtr OtherUserToken(string userName)
    {
        var currentSession = Process.GetCurrentProcess().SessionId;
        var targetSession = FindSessionForUser(userName);
        if (targetSession < 0)
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.UserSessionNotFound", userName);
        }

        if (NativeMethods.WTSQueryUserToken((uint)targetSession, out var sessionToken))
        {
            try { return DuplicatePrimary(sessionToken); }
            finally { NativeMethods.CloseHandle(sessionToken); }
        }

        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            try
            {
                if (process.SessionId != targetSession) continue;
                var token = ProcessToken(process.Id);
                try { return DuplicatePrimary(token); }
                finally { NativeMethods.CloseHandle(token); }
            }
            catch
            {
                // 继续。
            }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.UserTokenFailed", userName);
    }

    internal static IntPtr ServiceAccountToken(string sid)
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == Process.GetCurrentProcess().Id) continue;
                var token = ProcessToken(process.Id);
                try
                {
                    if (!string.Equals(TokenSid(token), sid, StringComparison.OrdinalIgnoreCase)) continue;
                    var primary = DuplicatePrimary(token);
                    TrySetCurrentSession(primary);
                    return primary;
                }
                finally { NativeMethods.CloseHandle(token); }
            }
            catch
            {
                // 大量进程会拒绝查询，继续扫描。
            }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.NoServiceAccountToken", sid);
    }

    internal static string TokenSid(IntPtr token)
    {
        NativeMethods.GetTokenInformation(token, NativeMethods.TokenUser, IntPtr.Zero, 0, out var length);
        if (length <= 0) return string.Empty;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TokenUser, buffer, length, out _))
            {
                return string.Empty;
            }

            var user = Marshal.PtrToStructure<NativeMethods.TOKEN_USER>(buffer);
            if (!NativeMethods.ConvertSidToStringSid(user.User.Sid, out var stringSid))
            {
                return string.Empty;
            }

            try { return Marshal.PtrToStringUni(stringSid) ?? string.Empty; }
            finally { NativeMethods.LocalFree(stringSid); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static int TokenSessionId(IntPtr token)
    {
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TokenSessionId, buffer, sizeof(int), out _))
            {
                return -1;
            }

            return Marshal.ReadInt32(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static void TrySetCurrentSession(IntPtr token)
    {
        var session = Process.GetCurrentProcess().SessionId;
        if (TokenSessionId(token) == session) return;
        EnablePrivileges("SeTcbPrivilege");
        var value = (uint)session;
        NativeMethods.SetTokenInformation(token, NativeMethods.TokenSessionId, ref value, sizeof(uint));
    }

    internal static void EnsureServiceRunning(string serviceName)
    {
        var manager = NativeMethods.OpenSCManager(null, null, NativeMethods.ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ServiceManagerFailed",
                new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
        }

        var service = IntPtr.Zero;
        try
        {
            service = NativeMethods.OpenService(manager, serviceName,
                NativeMethods.ServiceQueryStatus | NativeMethods.ServiceStart);
            if (service == IntPtr.Zero)
            {
                throw new AdvancedRunException("L.AdvancedRun.Native.ServiceOpenFailed",
                    new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
            }

            var status = new NativeMethods.SERVICE_STATUS();
            if (!NativeMethods.QueryServiceStatus(service, ref status))
            {
                throw new AdvancedRunException("L.AdvancedRun.Native.ServiceStatusFailed",
                    new System.ComponentModel.Win32Exception(NativeMethods.LastError).Message);
            }

            if (status.dwCurrentState == NativeMethods.ServiceRunning) return;
            NativeMethods.StartService(service, 0, IntPtr.Zero);

            for (var i = 0; i < 40; i++)
            {
                Thread.Sleep(250);
                if (!NativeMethods.QueryServiceStatus(service, ref status)) break;
                if (status.dwCurrentState == NativeMethods.ServiceRunning) return;
            }

            throw new AdvancedRunException("L.AdvancedRun.Native.ServiceStartFailed", serviceName);
        }
        finally
        {
            if (service != IntPtr.Zero) NativeMethods.CloseServiceHandle(service);
            NativeMethods.CloseServiceHandle(manager);
        }
    }

    internal static int FindSessionForUser(string userName)
    {
        var split = userName.LastIndexOf('\\');
        var targetUser = split >= 0 ? userName[(split + 1)..] : userName;
        if (targetUser.Length == 0) return -1;

        if (!NativeMethods.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var sessions, out var count))
        {
            return -1;
        }

        try
        {
            var size = Marshal.SizeOf<NativeMethods.WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<NativeMethods.WTS_SESSION_INFO>(sessions + i * size);
                var name = QuerySessionString(info.SessionId, NativeMethods.WtsUserName);
                if (string.Equals(name, targetUser, StringComparison.OrdinalIgnoreCase))
                {
                    return (int)info.SessionId;
                }
            }
        }
        finally
        {
            NativeMethods.WTSFreeMemory(sessions);
        }

        return -1;
    }

    private static string QuerySessionString(uint sessionId, int infoClass)
    {
        if (!NativeMethods.WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass,
                out var buffer, out var bytes) || buffer == IntPtr.Zero)
        {
            return string.Empty;
        }

        try { return Marshal.PtrToStringUni(buffer) ?? string.Empty; }
        finally { NativeMethods.WTSFreeMemory(buffer); }
    }

    private static int SafeSessionId(Process process)
    {
        try { return process.SessionId; } catch { return -1; }
    }
}
