namespace DeepSeekCHAN.Services.AdvancedRun;

public readonly record struct AdvancedRunOption(int Value, string Key);

/// <summary>
/// AdvancedRun 各下拉框的取值与本地化键。数值来自 AdvancedRun.cfg 实测，
/// 调整第三方版本时只需要改这一张表。
/// </summary>
public static class AdvancedRunCatalog
{
    public static readonly AdvancedRunOption[] RunModes =
    [
        new(1, "L.AdvancedRun.Target.Exe"),
        new(2, "L.AdvancedRun.Target.Shell"),
        new(3, "L.AdvancedRun.Target.Cmd"),
        new(4, "L.AdvancedRun.Target.PowerShell"),
        new(5, "L.AdvancedRun.Target.PowerShellScript"),
    ];

    public static readonly AdvancedRunOption[] Priorities =
    [
        new(32, "L.AdvancedRun.PriorityClass.Normal"),
        new(64, "L.AdvancedRun.PriorityClass.Idle"),
        new(128, "L.AdvancedRun.PriorityClass.High"),
        new(256, "L.AdvancedRun.PriorityClass.RealTime"),
        new(16384, "L.AdvancedRun.PriorityClass.BelowNormal"),
        new(32768, "L.AdvancedRun.PriorityClass.AboveNormal"),
    ];

    public static readonly AdvancedRunOption[] WindowStates =
    [
        new(0, "L.AdvancedRun.WindowStates.Hidden"),
        new(1, "L.AdvancedRun.WindowStates.Normal"),
        new(2, "L.AdvancedRun.WindowStates.Minimized"),
        new(3, "L.AdvancedRun.WindowStates.Maximized"),
    ];

    public static readonly AdvancedRunOption[] RunAsModes =
    [
        new(1, "L.AdvancedRun.RunAsMode.CurrentElevated"),
        new(2, "L.AdvancedRun.RunAsMode.Current"),
        new(3, "L.AdvancedRun.RunAsMode.Admin"),
        new(4, "L.AdvancedRun.RunAsMode.System"),
        new(5, "L.AdvancedRun.RunAsMode.ProcessUser"),
        new(6, "L.AdvancedRun.RunAsMode.ProcessChild"),
        new(7, "L.AdvancedRun.RunAsMode.Credentials"),
        new(8, "L.AdvancedRun.RunAsMode.TrustedInstaller"),
        new(9, "L.AdvancedRun.RunAsMode.OtherLoggedIn"),
        new(10, "L.AdvancedRun.RunAsMode.NetworkService"),
        new(11, "L.AdvancedRun.RunAsMode.LocalService"),
    ];

    public static readonly AdvancedRunOption[] CommandWindowModes =
    [
        new(1, "L.AdvancedRun.CommandWindows.Keep"),
        new(2, "L.AdvancedRun.CommandWindows.Close"),
    ];

    public static readonly AdvancedRunOption[] EnvironmentModes =
    [
        new(1, "L.AdvancedRun.EnvModes.Current"),
        new(2, "L.AdvancedRun.EnvModes.Merge"),
        new(3, "L.AdvancedRun.EnvModes.Only"),
    ];

    public static readonly AdvancedRunOption[] OsCompatModes =
    [
        new(0, "L.AdvancedRun.Compat.None"),
        new(1, "L.AdvancedRun.Compat.Win95"),
        new(2, "L.AdvancedRun.Compat.Win98"),
        new(3, "L.AdvancedRun.Compat.Nt4Sp5"),
        new(4, "L.AdvancedRun.Compat.Win2000"),
        new(5, "L.AdvancedRun.Compat.XpSp2"),
        new(6, "L.AdvancedRun.Compat.XpSp3"),
        new(7, "L.AdvancedRun.Compat.Server2003Sp1"),
        new(8, "L.AdvancedRun.Compat.Server2008Sp1"),
        new(9, "L.AdvancedRun.Compat.Vista"),
        new(10, "L.AdvancedRun.Compat.VistaSp1"),
        new(11, "L.AdvancedRun.Compat.VistaSp2"),
        new(12, "L.AdvancedRun.Compat.Win7"),
        new(13, "L.AdvancedRun.Compat.Win8"),
    ];

    public static readonly AdvancedRunOption[] ColorModes =
    [
        new(0, "L.AdvancedRun.Color.None"),
        new(1, "L.AdvancedRun.Color.EightBit"),
        new(2, "L.AdvancedRun.Color.FourBit"),
    ];

    public static readonly AdvancedRunOption[] HighDpiModes =
    [
        new(0, "L.AdvancedRun.HighDpiModes.None"),
        new(1, "L.AdvancedRun.HighDpiModes.Application"),
        new(2, "L.AdvancedRun.HighDpiModes.System"),
        new(3, "L.AdvancedRun.HighDpiModes.SystemEnhanced"),
    ];

    public static int IndexOf(AdvancedRunOption[] options, int value)
    {
        for (var i = 0; i < options.Length; i++)
        {
            if (options[i].Value == value) return i;
        }
        return 0;
    }

    public static int ValueAt(AdvancedRunOption[] options, int index)
        => index >= 0 && index < options.Length ? options[index].Value : options[0].Value;
}