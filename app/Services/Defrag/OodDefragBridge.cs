using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DeepSeekCHAN.Services.Defrag;

/// <summary>
/// O&O Defrag 30 的命令行桥。v30 的 OODCMD 只往控制台写（重定向会 exit 1 且无输出），
/// 所以这里用 ConPTY 给它一个隐藏的伪控制台，再把输出管道当文本流读。
/// 同时负责：把随程序打包的注册表备份（含授权）在目标机器缺失时写回 HKLM。
/// </summary>
internal static class OodDefragBridge
{
    private const string RegistryFile = "registry.json";

    public static string CliPath => Path.Combine(AppContext.BaseDirectory, "Assets", "OODefrag", "oodcmd.exe");

    public static bool IsAvailable => File.Exists(CliPath)
        && File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "OODefrag", "oodcmdrs.dll"))
        && File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "OODefrag", "oodag.exe"));

    /// <summary>目标机器缺少 O&O 的注册表项时，用程序目录里的备份恢复（含许可）。返回是否做过写入。</summary>
    public static bool EnsureRegistry(out string message)
    {
        message = string.Empty;
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "OODefrag", RegistryFile);
        if (!File.Exists(file))
        {
            message = "缺少 registry.json 备份";
            return false;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;
        var path = root.GetProperty("name").GetString();
        if (string.IsNullOrEmpty(path)) return false;

        // 备份可能覆盖多个层级，用「许可是否已存在」作为哨兵。
        var sentinel = path.TrimEnd('\\') + "\\O&O Defrag\\30\\PRO\\licenses";
        using var licenseKey = Registry.LocalMachine.OpenSubKey(sentinel);
        if (licenseKey is not null)
        {
            return false;
        }

        try
        {
            // name 是完整路径（HKEY_LOCAL_MACHINESOFTWARE...），要按相对路径建键，不能只取末段。
            var relative = path.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase)
                ? path["HKEY_LOCAL_MACHINE\\".Length..]
                : path;
            using var target = Registry.LocalMachine.CreateSubKey(relative);
            if (target is null) return false;
            WriteValues(target, root);
            if (root.TryGetProperty("keys", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    var childName = child.GetProperty("name").GetString() ?? string.Empty;
                    var shortName = childName.Contains('\\') ? childName[(childName.LastIndexOf('\\') + 1)..] : childName;
                    WriteKey(target, shortName, child);
                }
            }
            message = "已从备份恢复 O&O Defrag 注册表项";
            return true;
        }
        catch (Exception ex)
        {
            message = "恢复注册表失败：" + ex.Message;
            return false;
        }
    }

    private static void WriteKey(RegistryKey parent, string shortName, JsonElement node)
    {
        using var key = parent.CreateSubKey(shortName);
        if (key is null) return;
        WriteValues(key, node);
        if (node.TryGetProperty("keys", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                var childName = child.GetProperty("name").GetString() ?? string.Empty;
                var childShort = childName.Contains('\\') ? childName[(childName.LastIndexOf('\\') + 1)..] : childName;
                WriteKey(key, childShort, child);
            }
        }
    }

    private static void WriteValues(RegistryKey key, JsonElement node)
    {
        if (node.TryGetProperty("values", out var values))
        {
            foreach (var value in values.EnumerateArray())
            {
                var valueName = value.GetProperty("name").GetString() ?? string.Empty;
                var kind = value.GetProperty("kind").GetString() ?? "String";
                var raw = value.GetProperty("value");
                switch (kind)
                {
                    case "DWord":
                        key.SetValue(valueName, raw.GetInt32(), RegistryValueKind.DWord);
                        break;
                    case "QWord":
                        key.SetValue(valueName, raw.GetInt64(), RegistryValueKind.QWord);
                        break;
                    case "Binary":
                        key.SetValue(valueName, Convert.FromHexString(raw.GetString() ?? string.Empty), RegistryValueKind.Binary);
                        break;
                    case "MultiString":
                        key.SetValue(valueName, raw.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray(), RegistryValueKind.MultiString);
                        break;
                    case "ExpandString":
                        key.SetValue(valueName, raw.GetString() ?? string.Empty, RegistryValueKind.ExpandString);
                        break;
                    default:
                        key.SetValue(valueName, raw.GetString() ?? string.Empty, RegistryValueKind.String);
                        break;
                }
            }
        }

    }

    private static readonly Regex AnsiPattern = new("\u001B\\[[0-9;?]*[A-Za-z]|\u001B\\][^\u0007]*\u0007", RegexOptions.Compiled);

    /// <summary>去掉 ConPTY 回放的控制序列，只留可读文本。</summary>
    private static string Clean(string line)
    {
        var text = AnsiPattern.Replace(line, string.Empty).Replace("\u0007", string.Empty);
        return text.Trim();
    }

    private static readonly Regex PercentPattern = new(@"\((\d{1,3})\s*%\)", RegexOptions.Compiled);
    private static readonly Regex FragPattern = new(@"Fragmented before:\s*(\d+)\s*--\s*Now:\s*(\d+)\s*\(([\d\.,]+)%\)", RegexOptions.Compiled);

    /// <summary>O&O 的后台代理服务名。</summary>
    private const string AgentService = "OODefragAgent";

    /// <summary>确保 O&O 代理服务存在并在运行；缺失时用随包文件注册（需要管理员）。</summary>
    public static bool EnsureAgent(out string message)
    {
        message = string.Empty;
        if (IsServiceRunning(AgentService)) return true;

        var agent = Path.Combine(AppContext.BaseDirectory, "Assets", "OODEFrag", "oodag.exe");
        if (!File.Exists(agent))
        {
            message = "缺少 oodag.exe";
            return false;
        }

        if (!ServiceExists(AgentService))
        {
            var create = RunSc("create " + AgentService + " binPath= \"" + agent + "\" start= auto obj= LocalSystem DisplayName= \"O&O Defrag\"");
            if (create != 0)
            {
                message = "注册 O&O 代理服务失败（sc exit=" + create + "）";
                return false;
            }
        }

        RunSc("start " + AgentService);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            Thread.Sleep(500);
            if (IsServiceRunning(AgentService))
            {
                message = "已启动 O&O 代理服务";
                return true;
            }
        }

        message = "O&O 代理服务启动超时";
        return false;
    }

    private static bool ServiceExists(string name) => RunSc("query " + name + "") == 0;

    private static bool IsServiceRunning(string name)
    {
        var (exit, output) = RunScCapture("query " + name);
        return exit == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    private static int RunSc(string arguments) => RunScCapture(arguments).Exit;

    private static (int Exit, string Output) RunScCapture(string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments)
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(start);
            if (process is null) return (-1, string.Empty);
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return (process.ExitCode, output);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    /// <summary>执行一次 CLI 操作（如 /ANALYSIS:D、/SOLQUICK:D），把输出逐行回调。</summary>
    public static async Task<int> RunAsync(string arguments, Action<string> log, Action<double, string>? progress, CancellationToken cancellationToken)
    {
        if (!IsAvailable) throw new InvalidOperationException("找不到 O&O 命令行或代理文件");
        EnsureAgent(out _);

        using var console = PseudoConsole.Create();
        var commandLine = "\"" + CliPath + "\" " + arguments;
        using var process = console.Start(commandLine, Path.GetDirectoryName(CliPath)!);

        // 输出读取放到后台任务：先等进程退出，再关掉伪控制台让管道 EOF，避免死等 EndOfStream。
        var reading = Task.Run(async () =>
        {
            try
            {
                var reader = new StreamReader(console.Output, new UTF8Encoding(false));
                while (true)
                {
                    var line = await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                    if (line is null) break;
                    line = line.TrimEnd();
                    line = Clean(line);
                    if (line.Length == 0) continue;
                    log(line);

                    var percent = PercentPattern.Match(line);
                    if (percent.Success && int.TryParse(percent.Groups[1].Value, out var value))
                    {
                        progress?.Invoke(Math.Clamp(value, 0, 100) / 100.0, line);
                        continue;
                    }

                    if (FragPattern.IsMatch(line)) progress?.Invoke(-1, line);
                }
            }
            catch
            {
                // 控制台被关闭时的读取异常忽略。
            }
        });

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            console.Close();
            await Task.WhenAny(reading, Task.Delay(2000, CancellationToken.None)).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            // 取消（用户点“停止”）时把 CLI 与其子进程一起结束，agent 会随之停止作业。
            try { if (!process.HasExited) process.Kill(true); } catch { }
            console.Close();
            throw;
        }
    }

    /// <summary>最小化的 ConPTY 宿主：CreatePseudoConsole + 带伪控制台属性的 CreateProcess。</summary>
    private sealed class PseudoConsole : IDisposable
    {
        private IntPtr _console;
        private IntPtr _attributeList;
        public Stream Output { get; private set; } = Stream.Null;
        private IntPtr _inputWrite;
        private IntPtr _outputRead;

        public static PseudoConsole Create()
        {
            var result = new PseudoConsole();
            if (!CreatePipe(out result._outputRead, out var outputWrite, IntPtr.Zero, 0)) throw new InvalidOperationException("CreatePipe 失败");
            if (!CreatePipe(out var inputRead, out result._inputWrite, IntPtr.Zero, 0)) throw new InvalidOperationException("CreatePipe 失败");
            var size = new Coord { X = 160, Y = 4000 };
            if (CreatePseudoConsole(size, inputRead, outputWrite, 0, out result._console) != 0) throw new InvalidOperationException("CreatePseudoConsole 失败");
            CloseHandle(inputRead);
            CloseHandle(outputWrite);
            result.Output = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(result._outputRead, false), FileAccess.Read, 4096, false);
            return result;
        }

        public Process Start(string commandLine, string workingDirectory)
        {
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            _attributeList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(_attributeList, 1, 0, ref size)) throw new InvalidOperationException("InitializeProcThreadAttributeList 失败");
            if (!UpdateProcThreadAttribute(_attributeList, 0, (IntPtr)PseudoConsoleAttribute, _console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("UpdateProcThreadAttribute 失败");

            var startup = new StartupInfoEx();
            startup.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
            startup.AttributeList = _attributeList;

            if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment, IntPtr.Zero, workingDirectory,
                    ref startup, out var info))
            {
                throw new InvalidOperationException("CreateProcess 失败：" + Marshal.GetLastWin32Error());
            }

            CloseHandle(info.hThread);
            return Process.GetProcessById(info.dwProcessId);
        }

        /// <summary>关闭伪控制台，让输出管道 EOF。</summary>
        public void Close()
        {
            if (_console != IntPtr.Zero) { ClosePseudoConsole(_console); _console = IntPtr.Zero; }
            try { Output.Dispose(); } catch { }
        }

        public void Dispose()
        {
            Output.Dispose();
            if (_console != IntPtr.Zero) ClosePseudoConsole(_console);
            if (_attributeList != IntPtr.Zero) { DeleteProcThreadAttributeList(_attributeList); Marshal.FreeHGlobal(_attributeList); }
            if (_inputWrite != IntPtr.Zero) CloseHandle(_inputWrite);
        }

        private const int PseudoConsoleAttribute = 0x00020016;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint CreateUnicodeEnvironment = 0x00000400;

        [StructLayout(LayoutKind.Sequential)] public struct Coord { public short X; public short Y; }
        [StructLayout(LayoutKind.Sequential)] public struct StartupInfo
        {
            public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
            public int dwX; public int dwY; public int dwXSize; public int dwYSize; public int dwXCountChars; public int dwYCountChars;
            public int dwFillAttribute; public int dwFlags; public short wShowWindow; public short cbReserved2;
            public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }
        [StructLayout(LayoutKind.Sequential)] public struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr AttributeList; }
        [StructLayout(LayoutKind.Sequential)] public struct ProcessInformation { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr attributes, int size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePseudoConsole(Coord size, IntPtr input, IntPtr output, uint flags, out IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern void ClosePseudoConsole(IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string? app, string commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
            uint flags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startup, out ProcessInformation info);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    }
}
