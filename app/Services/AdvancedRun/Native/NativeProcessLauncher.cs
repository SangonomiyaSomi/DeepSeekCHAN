using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeepSeekCHAN.Services.AdvancedRun.Native;

/// <summary>
/// 原生进程启动器。只使用 Win32 的令牌、CreateProcessAsUser、CreateProcessWithLogonW
/// 与 ShellExecuteEx，不再调用 AdvancedRun.exe。
/// </summary>
internal static class NativeProcessLauncher
{
    internal static AdvancedRunLaunchResult Launch(AdvancedRunOptions options)
    {
        try
        {
            return LaunchCore(options);
        }
        catch (AdvancedRunException ex)
        {
            var message = Loc.Get(ex.Key);
            if (!string.IsNullOrWhiteSpace(ex.Detail))
            {
                message += " " + ex.Detail;
            }

            return new AdvancedRunLaunchResult(false, null, message);
        }
        catch (Exception ex)
        {
            return new AdvancedRunLaunchResult(false, null, ex.Message);
        }
    }

    private static AdvancedRunLaunchResult LaunchCore(AdvancedRunOptions options)
    {
        if (options.RunFromService || !string.IsNullOrWhiteSpace(options.ComputerName))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.RemoteUnsupported");
        }

        var mode = options.RunMode;
        if (mode == 2)
        {
            return ShellExecute(options);
        }

        var output = Prepare(options);
        if (options.RunAs == 7)
        {
            return CreateWithCredentials(options, output);
        }

        if (options.RunAs == 2 && !TokenHelper.IsElevated())
        {
            return CreateWithToken(options, output, IntPtr.Zero, null);
        }

        if (options.RunAs is 1 or 3)
        {
            if (TokenHelper.IsElevated())
            {
                return CreateWithToken(options, output, IntPtr.Zero, null);
            }

            return ShellExecuteElevated(options, output);
        }

        var token = AcquireToken(options);
        try
        {
            return CreateWithToken(options, output, token, null);
        }
        finally
        {
            if (token != IntPtr.Zero) NativeMethods.CloseHandle(token);
        }
    }

    private static IntPtr AcquireToken(AdvancedRunOptions options)
    {
        TokenHelper.EnablePrivileges("SeDebugPrivilege", "SeImpersonatePrivilege",
            "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege", "SeTcbPrivilege");

        return options.RunAs switch
        {
            2 => TokenHelper.ShellToken(),
            4 => TokenHelper.SystemToken(),
            5 => TokenForProcess(options.RunAsProcessName),
            6 => TokenForProcess(options.RunAsProcessName),
            8 => TokenHelper.TrustedInstallerToken(),
            9 => TokenHelper.OtherUserToken(options.RunAsUserName),
            10 => TokenHelper.ServiceAccountToken("S-1-5-20"),
            11 => TokenHelper.ServiceAccountToken("S-1-5-19"),
            _ => throw new AdvancedRunException("L.AdvancedRun.Native.UnsupportedIdentity"),
        };
    }

    private static IntPtr TokenForProcess(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AdvancedRunException("L.AdvancedRun.Validation.NeedProcess");
        }

        if (int.TryParse(text, out var pid))
        {
            return TokenHelper.ProcessToken(pid);
        }

        var name = Path.GetFileNameWithoutExtension(text.Trim());
        var currentSession = Process.GetCurrentProcess().SessionId;
        var candidates = Process.GetProcessesByName(name)
            .OrderByDescending(p => SafeSessionId(p) == currentSession)
            .ThenBy(p => p.Id);
        foreach (var process in candidates)
        {
            try { return TokenHelper.ProcessToken(process.Id); }
            catch { /* 继续 */ }
        }

        throw new AdvancedRunException("L.AdvancedRun.Native.ProcessNotFound", text);
    }

    private sealed record PreparedCommand(string FileName, string? ApplicationName, string Arguments,
        string Parameters, bool NewConsole, bool NoWindow);

    private static PreparedCommand Prepare(AdvancedRunOptions options)
    {
        var args = options.ParseVarCommandLine
            ? Environment.ExpandEnvironmentVariables(options.CommandLine)
            : options.CommandLine;

        return options.RunMode switch
        {
            1 => PrepareExe(options, args),
            3 => PrepareCmd(options, args),
            4 => PreparePowerShell(options, args),
            5 => PreparePowerShellScript(options, args),
            _ => throw new AdvancedRunException("L.AdvancedRun.Native.UnsupportedMode"),
        };
    }

    private static PreparedCommand PrepareExe(AdvancedRunOptions options, string args)
    {
        var program = options.ParseVarCommandLine
            ? Environment.ExpandEnvironmentVariables(options.Program.Trim())
            : options.Program.Trim();
        if (program.Length == 0)
        {
            throw new AdvancedRunException("L.AdvancedRun.Validation.NeedProgram");
        }

        string? applicationName;
        if (File.Exists(program))
        {
            applicationName = Path.GetFullPath(program);
        }
        else if (options.UseSearchPath || !program.Contains('\\') && !program.Contains('/'))
        {
            applicationName = null;
        }
        else
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ProgramMissing", program);
        }

        var command = Quote(program) + (args.Length > 0 ? " " + args : string.Empty);
        var hidden = options.WindowState == 0;
        return new PreparedCommand(program, applicationName, command, args, false, hidden);
    }

    private static PreparedCommand PrepareCmd(AdvancedRunOptions options, string command)
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var keep = options.CommandWindowMode == 1;
        var switchArg = keep ? "/k" : "/c";
        var arguments = switchArg + " " + command;
        var commandLine = Quote(cmd) + " " + arguments;
        return new PreparedCommand(cmd, cmd, commandLine, arguments, options.WindowState != 0, options.WindowState == 0);
    }

    private static PreparedCommand PreparePowerShell(AdvancedRunOptions options, string command)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var keep = options.CommandWindowMode == 1;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var args = "-NoLogo -NoProfile " + (keep ? "-NoExit " : string.Empty) + "-EncodedCommand " + encoded;
        return new PreparedCommand(powershell, powershell, Quote(powershell) + " " + args, args,
            options.WindowState != 0, options.WindowState == 0);
    }

    private static PreparedCommand PreparePowerShellScript(AdvancedRunOptions options, string script)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var path = script.Trim();
        if (path.Length == 0)
        {
            throw new AdvancedRunException("L.AdvancedRun.Validation.NeedScript");
        }

        if (!File.Exists(path))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ScriptMissing", path);
        }

        var keep = options.CommandWindowMode == 1;
        var args = "-NoLogo -NoProfile " + (keep ? "-NoExit " : string.Empty) + "-File " + Quote(path);
        return new PreparedCommand(powershell, powershell, Quote(powershell) + " " + args, args,
            options.WindowState != 0, options.WindowState == 0);
    }

    private static AdvancedRunLaunchResult CreateWithToken(AdvancedRunOptions options, PreparedCommand command,
        IntPtr token, string? password)
    {
        TokenHelper.EnablePrivileges("SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege",
            "SeTcbPrivilege", "SeDebugPrivilege", "SeImpersonatePrivilege");

        using var environment = EnvironmentBlock.Build(options, token);
        var startup = BuildStartupInfo(options, token);
        var flags = NativeMethods.CreateUnicodeEnvironment;
        if (command.NewConsole) flags |= NativeMethods.CreateNewConsole;
        if (command.NoWindow) flags |= NativeMethods.CreateNoWindow;

        var needSuspend = options.PriorityClass != 32 || options.UseAffinityMask;
        if (needSuspend) flags |= NativeMethods.CreateSuspended;

        var commandLine = new StringBuilder(command.Arguments);
        string? currentDirectory = options.StartDirectory.Length == 0 ? null : options.StartDirectory;
        var processInfo = new NativeMethods.PROCESS_INFORMATION();
        var created = false;
        if (token != IntPtr.Zero)
        {
            created = NativeMethods.CreateProcessAsUser(token, command.ApplicationName, commandLine,
                IntPtr.Zero, IntPtr.Zero, false, flags, environment.Pointer, currentDirectory, ref startup, out processInfo);
            if (!created)
            {
                var error = NativeMethods.LastError;
                created = NativeMethods.CreateProcessWithTokenW(token, 0, command.ApplicationName, commandLine,
                    flags, environment.Pointer, currentDirectory, ref startup, out processInfo);
                if (!created)
                {
                    throw new AdvancedRunException("L.AdvancedRun.Native.ProcessCreateFailed",
                        new Win32Exception(error).Message);
                }
            }
        }
        else
        {
            created = NativeMethods.CreateProcess(command.ApplicationName, commandLine,
                IntPtr.Zero, IntPtr.Zero, false, flags, environment.Pointer, currentDirectory, ref startup, out processInfo);
            if (!created)
            {
                throw new AdvancedRunException("L.AdvancedRun.Native.ProcessCreateFailed",
                    new Win32Exception(NativeMethods.LastError).Message);
            }
        }

        try
        {
            ApplyProcessOptions(options, processInfo.hProcess);
            if (needSuspend) NativeMethods.ResumeThread(processInfo.hThread);
            return Finish(options, processInfo);
        }
        finally
        {
            if (processInfo.hThread != IntPtr.Zero) NativeMethods.CloseHandle(processInfo.hThread);
        }
    }

    private static AdvancedRunLaunchResult CreateWithCredentials(AdvancedRunOptions options, PreparedCommand command)
    {
        if (string.IsNullOrWhiteSpace(options.RunAsUserName))
        {
            throw new AdvancedRunException("L.AdvancedRun.Validation.NeedUserName");
        }

        if (string.IsNullOrEmpty(options.RunAsPassword))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.NeedPassword");
        }

        TokenHelper.EnablePrivileges("SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege",
            "SeTcbPrivilege", "SeImpersonatePrivilege");
        using var environment = EnvironmentBlock.Build(options, IntPtr.Zero);
        var startup = BuildStartupInfo(options, IntPtr.Zero);
        var flags = NativeMethods.CreateUnicodeEnvironment;
        if (command.NewConsole) flags |= NativeMethods.CreateNewConsole;
        if (command.NoWindow) flags |= NativeMethods.CreateNoWindow;
        if (options.PriorityClass != 32 || options.UseAffinityMask) flags |= NativeMethods.CreateSuspended;

        var commandLine = new StringBuilder(command.Arguments);
        string? currentDirectory = options.StartDirectory.Length == 0 ? null : options.StartDirectory;
        var processInfo = new NativeMethods.PROCESS_INFORMATION();
        var envPointer = options.EnvironmentVariablesMode == 1 &&
                         EnvironmentBlock.BuildCompatLayer(options).Length == 0
            ? IntPtr.Zero
            : environment.Pointer;
        if (!NativeMethods.CreateProcessWithLogonW(options.RunAsUserName,
                string.IsNullOrWhiteSpace(options.RunAsDomain) ? null : options.RunAsDomain,
                options.RunAsPassword, NativeMethods.LogonWithProfile, command.ApplicationName, commandLine,
                flags, envPointer, currentDirectory, ref startup, out processInfo))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.LogonFailed",
                new Win32Exception(NativeMethods.LastError).Message);
        }

        try
        {
            ApplyProcessOptions(options, processInfo.hProcess);
            if ((flags & NativeMethods.CreateSuspended) != 0) NativeMethods.ResumeThread(processInfo.hThread);
            return Finish(options, processInfo);
        }
        finally
        {
            if (processInfo.hThread != IntPtr.Zero) NativeMethods.CloseHandle(processInfo.hThread);
        }
    }

    private static AdvancedRunLaunchResult Finish(AdvancedRunOptions options, NativeMethods.PROCESS_INFORMATION info)
    {
        if (options.WaitProcess)
        {
            NativeMethods.WaitForSingleObject(info.hProcess, uint.MaxValue);
            NativeMethods.GetExitCodeProcess(info.hProcess, out var exitCode);
            NativeMethods.CloseHandle(info.hProcess);
            return new AdvancedRunLaunchResult(true, unchecked((int)exitCode), null);
        }

        NativeMethods.CloseHandle(info.hProcess);
        return new AdvancedRunLaunchResult(true, null, null);
    }

    private static void ApplyProcessOptions(AdvancedRunOptions options, IntPtr process)
    {
        if (process == IntPtr.Zero) return;
        if (options.PriorityClass is 64 or 128 or 256 or 16384 or 32768)
        {
            NativeMethods.SetPriorityClass(process, (uint)options.PriorityClass);
        }

        if (options.UseAffinityMask && TryBuildAffinity(options.AffinityMask, out var mask))
        {
            NativeMethods.SetProcessAffinityMask(process, mask);
        }
    }

    private static bool TryBuildAffinity(string text, out UIntPtr mask)
    {
        mask = UIntPtr.Zero;
        ulong value = 0;
        foreach (var part in text.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var cpu) || cpu is < 0 or > 63) return false;
            value |= 1UL << cpu;
        }

        if (value == 0) return false;
        mask = new UIntPtr(value);
        return true;
    }

    private static NativeMethods.STARTUPINFO BuildStartupInfo(AdvancedRunOptions options, IntPtr token)
    {
        var info = new NativeMethods.STARTUPINFO { cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>() };
        info.dwFlags = (int)NativeMethods.StartfUseShowWindow;
        info.wShowWindow = (short)(options.WindowState switch
        {
            0 => NativeMethods.SwHide,
            2 => NativeMethods.SwShowMinimized,
            3 => NativeMethods.SwShowMaximized,
            _ => NativeMethods.SwShowNormal,
        });

        if (options.UseWindowPosition && TryParsePair(options.WindowPosition, out var x, out var y))
        {
            info.dwFlags |= (int)NativeMethods.StartfUsePosition;
            info.dwX = x;
            info.dwY = y;
        }

        if (options.UseWindowSize && TryParsePair(options.WindowSize, out var width, out var height))
        {
            info.dwFlags |= (int)NativeMethods.StartfUseSize;
            info.dwXSize = width;
            info.dwYSize = height;
        }

        if (token != IntPtr.Zero)
        {
            info.lpDesktop = @"winsta0\default";
        }

        return info;
    }

    private static AdvancedRunLaunchResult ShellExecute(AdvancedRunOptions options)
    {
        if (options.RunAs is not (1 or 2 or 3))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ShellIdentityUnsupported");
        }

        var target = options.ParseVarCommandLine
            ? Environment.ExpandEnvironmentVariables(options.CommandLine)
            : options.CommandLine;
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new AdvancedRunException("L.AdvancedRun.Validation.NeedTarget");
        }

        var verb = options.ShellExecuteAction.Length == 0
            ? (options.RunAs is 1 or 3 ? "runas" : null)
            : options.ShellExecuteAction;
        var execute = new NativeMethods.SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.SHELLEXECUTEINFO>(),
            fMask = NativeMethods.SeeMaskNoCloseProcess,
            hwnd = IntPtr.Zero,
            lpVerb = verb,
            lpFile = target,
            lpParameters = null,
            lpDirectory = options.StartDirectory.Length == 0 ? null : options.StartDirectory,
            nShow = options.WindowState switch
            {
                0 => NativeMethods.SwHide,
                2 => NativeMethods.SwShowMinimized,
                3 => NativeMethods.SwShowMaximized,
                _ => NativeMethods.SwShowNormal,
            },
        };

        var compat = EnvironmentBlock.BuildCompatLayer(options);
        var previous = Environment.GetEnvironmentVariable("__COMPAT_LAYER");
        try
        {
            if (compat.Length > 0) Environment.SetEnvironmentVariable("__COMPAT_LAYER", compat);
            if (!NativeMethods.ShellExecuteEx(ref execute))
            {
                throw new AdvancedRunException("L.AdvancedRun.Native.ShellExecuteFailed",
                    new Win32Exception(NativeMethods.LastError).Message);
            }
        }
        finally
        {
            if (compat.Length > 0) Environment.SetEnvironmentVariable("__COMPAT_LAYER", previous);
        }

        if (options.WaitProcess)
        {
            if (execute.hProcess == IntPtr.Zero)
            {
                return new AdvancedRunLaunchResult(false, null, Loc.Get("L.AdvancedRun.Native.WaitUnavailable"));
            }

            NativeMethods.WaitForSingleObject(execute.hProcess, uint.MaxValue);
            NativeMethods.GetExitCodeProcess(execute.hProcess, out var exitCode);
            NativeMethods.CloseHandle(execute.hProcess);
            return new AdvancedRunLaunchResult(true, unchecked((int)exitCode), null);
        }

        if (execute.hProcess != IntPtr.Zero) NativeMethods.CloseHandle(execute.hProcess);
        return new AdvancedRunLaunchResult(true, null, null);
    }

    private static AdvancedRunLaunchResult ShellExecuteElevated(AdvancedRunOptions options, PreparedCommand command)
    {
        var execute = new NativeMethods.SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.SHELLEXECUTEINFO>(),
            fMask = NativeMethods.SeeMaskNoCloseProcess,
            hwnd = IntPtr.Zero,
            lpVerb = "runas",
            lpFile = command.FileName,
            lpParameters = command.Parameters.Length == 0 ? null : command.Parameters,
            lpDirectory = options.StartDirectory.Length == 0 ? null : options.StartDirectory,
            nShow = options.WindowState switch
            {
                0 => NativeMethods.SwHide,
                2 => NativeMethods.SwShowMinimized,
                3 => NativeMethods.SwShowMaximized,
                _ => NativeMethods.SwShowNormal,
            },
        };

        if (!NativeMethods.ShellExecuteEx(ref execute))
        {
            throw new AdvancedRunException("L.AdvancedRun.Native.ShellExecuteFailed",
                new Win32Exception(NativeMethods.LastError).Message);
        }

        if (options.WaitProcess)
        {
            if (execute.hProcess == IntPtr.Zero)
            {
                return new AdvancedRunLaunchResult(false, null, Loc.Get("L.AdvancedRun.Native.WaitUnavailable"));
            }

            NativeMethods.WaitForSingleObject(execute.hProcess, uint.MaxValue);
            NativeMethods.GetExitCodeProcess(execute.hProcess, out var exitCode);
            NativeMethods.CloseHandle(execute.hProcess);
            return new AdvancedRunLaunchResult(true, unchecked((int)exitCode), null);
        }

        if (execute.hProcess != IntPtr.Zero) NativeMethods.CloseHandle(execute.hProcess);
        return new AdvancedRunLaunchResult(true, null, null);
    }

    private static bool TryParsePair(string text, out int a, out int b)
    {
        a = b = 0;
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b);
    }

    private static string Quote(string value)
    {
        if (value.Length == 0) return "\"\"";
        if (!value.Contains(' ') && !value.Contains('\t') && !value.Contains('"')) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    private static int SafeSessionId(Process process)
    {
        try { return process.SessionId; } catch { return -1; }
    }
}