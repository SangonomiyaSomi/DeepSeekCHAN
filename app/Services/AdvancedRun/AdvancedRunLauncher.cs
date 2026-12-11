using DeepSeekCHAN.Services.AdvancedRun.Native;

namespace DeepSeekCHAN.Services.AdvancedRun;

public sealed record AdvancedRunLaunchResult(bool Started, int? ExitCode, string? Error);

/// <summary>
/// 原生启动入口：所有令牌、环境块与进程创建都由 NativeProcessLauncher 完成，
/// 不再调用内置 AdvancedRun.exe。
/// </summary>
public static class AdvancedRunLauncher
{
    public static Task<AdvancedRunLaunchResult> LaunchAsync(AdvancedRunOptions options)
        => Task.Run(() => NativeProcessLauncher.Launch(options));
}
