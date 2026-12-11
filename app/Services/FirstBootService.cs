using Microsoft.Win32;

namespace DeepSeekCHAN.Services;

public static class FirstBootService
{
    public static readonly (string Stage, string Display)[] Stages =
    [
        ("PreSysPrep", "PreSysPrep"),
        ("PostSysPrep", "PostSysPrep"),
        ("PreOobe", "PreOobe"),
        ("PostOobe", "PostOobe"),
    ];

    private const string Root = @"SYSTEM\Setup\FirstBoot\";

    public static List<string> Read(string stage)
    {
        var result = new List<string>();
        using var key = Registry.LocalMachine.OpenSubKey(Root + stage);
        if (key is null) return result;

        var names = key.GetValueNames()
            .Where(n => int.TryParse(n, out _))
            .OrderBy(n => int.Parse(n));
        foreach (var name in names) result.Add(key.GetValue(name)?.ToString() ?? "");
        return result;
    }

    public static void Write(string stage, IReadOnlyList<string> commands)
    {
        using var key = Registry.LocalMachine.CreateSubKey(Root + stage, writable: true)
            ?? throw new InvalidOperationException("无法打开 FirstBoot 注册表键");

        foreach (var name in key.GetValueNames()) key.DeleteValue(name, throwOnMissingValue: false);
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i].Trim();
            if (command.Length > 0) key.SetValue(i.ToString(), command, RegistryValueKind.String);
        }
    }
}