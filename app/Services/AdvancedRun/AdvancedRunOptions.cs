using System.Text.Json.Serialization;

namespace DeepSeekCHAN.Services.AdvancedRun;

/// <summary>
/// AdvancedRun 1.51 的完整选项集合。字段名尽量与 AdvancedRun.cfg 的键一一对应，
/// 配置读写与 UI 都围绕这个模型工作，方便后续单独增删功能。
/// </summary>
public sealed class AdvancedRunOptions
{
    // 运行目标
    public int RunMode { get; set; } = 1;              // 1=exe, 2=ShellExecute, 3=cmd, 4=PowerShell 命令, 5=PowerShell 脚本
    public string Program { get; set; } = "";           // EXEFilename
    public string CommandLine { get; set; } = "";       // 参数 / Shell 目标 / 命令 / 脚本路径
    public string StartDirectory { get; set; } = "";
    public string ShellExecuteAction { get; set; } = "";
    public int CommandWindowMode { get; set; } = 1;     // 1=执行后保持窗口, 2=执行后关闭窗口
    public bool UseSearchPath { get; set; }
    public bool ParseVarCommandLine { get; set; }

    // 进程与权限
    public int RunAs { get; set; } = 1;                 // 1..11，见 AdvancedRunCatalog
    public string RunAsProcessName { get; set; } = "";
    public string RunAsUserName { get; set; } = "";
    public string RunAsDomain { get; set; } = "";
    [JsonIgnore] public string RunAsPassword { get; set; } = ""; // 只用于本次运行，绝不持久化
    public int PriorityClass { get; set; } = 32;        // Windows 优先级常量
    public int WindowState { get; set; } = 1;           // 0=隐藏, 1=常规, 2=最小化, 3=最大化
    public bool UseWindowPosition { get; set; }
    public string WindowPosition { get; set; } = "20,20";
    public bool UseWindowSize { get; set; }
    public string WindowSize { get; set; } = "640,400";
    public bool UseAffinityMask { get; set; }
    public string AffinityMask { get; set; } = "0 1";
    public bool WaitProcess { get; set; }

    // 远程（临时 Windows 服务）
    public bool RunFromService { get; set; }
    public string ComputerName { get; set; } = "";

    // 兼容性
    public int OsCompatMode { get; set; }
    public bool CompatDisableVisualThemes { get; set; }
    public bool CompatDisableDesktopComp { get; set; }
    public bool Compat640480 { get; set; }
    public bool CompatDisableFullScreenOpt { get; set; }
    public int CompatHighDpi { get; set; }
    public int CompatColors { get; set; }

    // 环境变量
    public int EnvironmentVariablesMode { get; set; } = 1; // 1=系统, 2=合并, 3=仅指定
    public List<string> EnvironmentVariables { get; set; } = new();

    public string DescribeTarget() => RunMode switch
    {
        1 => Path.GetFileName(Program),
        5 => Path.GetFileName(CommandLine),
        2 => CommandLine,
        3 or 4 => CommandLine,
        _ => Program,
    };
}
