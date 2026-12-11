using System.Text;

namespace DeepSeekCHAN.Services.AdvancedRun;

/// <summary>
/// 读写 AdvancedRun 1.51 的 .cfg（INI）。重要约定：
/// 1. UTF-8 无 BOM、CRLF 换行，和 AdvancedRun 自身写出的文件一致；
/// 2. 密码不写入配置文件；
/// 3. [EnvironmentVariables] 的格式是 Lines=n + Line1=KEY=VALUE …
/// </summary>
public static class AdvancedRunConfigFile
{
    public static AdvancedRunOptions Load(string path)
    {
        var text = File.ReadAllText(path);
        return Parse(text);
    }

    public static void Save(string path, AdvancedRunOptions options)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, Format(options), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static AdvancedRunOptions Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var envLines = new SortedDictionary<int, string>();
        var section = "";

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] is ';' or '#') continue;

            if (line[0] == '[')
            {
                var end = line.IndexOf(']');
                section = end > 0 ? line[1..end].Trim() : "";
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..];

            if (string.Equals(section, "EnvironmentVariables", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(key, "Lines", StringComparison.OrdinalIgnoreCase))
                {
                    continue; // 以实际 LineN 为准，Lines 只用于写出
                }

                if (key.StartsWith("Line", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(key[4..], out var index) && index > 0)
                {
                    envLines[index] = value;
                }
                continue;
            }

            values[key] = value;
        }

        var options = new AdvancedRunOptions
        {
            RunMode = GetInt(values, "RunMode", 1),
            Program = GetString(values, "EXEFilename"),
            CommandLine = GetString(values, "CommandLine"),
            StartDirectory = GetString(values, "StartDirectory"),
            ShellExecuteAction = GetString(values, "ShellExecuteAction"),
            CommandWindowMode = GetInt(values, "CommandWindowMode", 1),
            UseSearchPath = GetBool(values, "UseSearchPath"),
            ParseVarCommandLine = GetBool(values, "ParseVarCommandLine"),

            RunAs = GetInt(values, "RunAs", 1),
            RunAsProcessName = GetString(values, "RunAsProcessName"),
            RunAsUserName = GetString(values, "RunAsUserName"),
            RunAsDomain = GetString(values, "RunAsDomain"),
            PriorityClass = GetInt(values, "PriorityClass", 32),
            WindowState = GetInt(values, "WindowState", 1),
            UseWindowPosition = GetBool(values, "UseWindowPosition"),
            WindowPosition = GetString(values, "WindowPosition", "20,20"),
            UseWindowSize = GetBool(values, "UseWindowSize"),
            WindowSize = GetString(values, "WindowSize", "640,400"),
            UseAffinityMask = GetBool(values, "UseAffinityMask"),
            AffinityMask = GetString(values, "AffinityMask", "0 1"),
            WaitProcess = GetBool(values, "WaitProcess"),

            RunFromService = GetBool(values, "RunFromService"),
            ComputerName = GetString(values, "ComputerName"),

            OsCompatMode = GetInt(values, "OSCompatMode", 0),
            CompatDisableVisualThemes = GetBool(values, "CompatDisableVisualThemes"),
            CompatDisableDesktopComp = GetBool(values, "CompatDisableDesktopComp"),
            Compat640480 = GetBool(values, "Compat640480"),
            CompatDisableFullScreenOpt = GetBool(values, "CompatDisableFullScreenOpt"),
            CompatHighDpi = GetInt(values, "CompatHighDPI", 0),
            CompatColors = GetInt(values, "CompatColors", 0),

            EnvironmentVariablesMode = GetInt(values, "EnvironmentVariablesMode", 1),
            EnvironmentVariables = envLines.Values.Where(v => v.Length > 0).ToList(),
        };

        return options;
    }

    public static string Format(AdvancedRunOptions o)
    {
        var sb = new StringBuilder();
        sb.Append("[General]\r\n");
        AddText(sb, "EXEFilename", o.Program);
        AddText(sb, "CommandLine", o.CommandLine);
        AddText(sb, "StartDirectory", o.StartDirectory);
        AddBool(sb, "WaitProcess", o.WaitProcess);
        AddInt(sb, "PriorityClass", o.PriorityClass);
        AddInt(sb, "WindowState", o.WindowState);
        AddBool(sb, "UseWindowPosition", o.UseWindowPosition);
        AddText(sb, "WindowPosition", o.WindowPosition);
        AddBool(sb, "UseWindowSize", o.UseWindowSize);
        AddText(sb, "WindowSize", o.WindowSize);
        AddInt(sb, "RunAs", o.RunAs);
        AddText(sb, "RunAsProcessName", o.RunAsProcessName);
        AddInt(sb, "EnvironmentVariablesMode", o.EnvironmentVariablesMode);
        AddInt(sb, "OSCompatMode", o.OsCompatMode);
        AddBool(sb, "UseSearchPath", o.UseSearchPath);
        AddBool(sb, "ParseVarCommandLine", o.ParseVarCommandLine);
        AddBool(sb, "UseAffinityMask", o.UseAffinityMask);
        AddText(sb, "AffinityMask", o.AffinityMask);
        AddBool(sb, "Compat640480", o.Compat640480);
        AddBool(sb, "CompatDisableVisualThemes", o.CompatDisableVisualThemes);
        AddBool(sb, "CompatDisableDesktopComp", o.CompatDisableDesktopComp);
        AddBool(sb, "CompatDisableFullScreenOpt", o.CompatDisableFullScreenOpt);
        AddInt(sb, "CompatHighDPI", o.CompatHighDpi);
        AddInt(sb, "CompatColors", o.CompatColors);
        AddText(sb, "RunAsUserName", o.RunAsUserName);
        AddText(sb, "RunAsDomain", o.RunAsDomain);
        AddBool(sb, "RunFromService", o.RunFromService);
        AddText(sb, "ComputerName", o.ComputerName);
        AddInt(sb, "RunMode", o.RunMode);
        AddText(sb, "ShellExecuteAction", o.ShellExecuteAction);
        AddInt(sb, "CommandWindowMode", o.CommandWindowMode);

        var lines = (o.EnvironmentVariables ?? new List<string>())
            .Select(Clean)
            .Where(v => v.Length > 0)
            .ToList();
        sb.Append("[EnvironmentVariables]\r\n");
        AddInt(sb, "Lines", lines.Count);
        for (var i = 0; i < lines.Count; i++) AddText(sb, "Line" + (i + 1), lines[i]);

        return sb.ToString();
    }

    private static string GetString(Dictionary<string, string> values, string key, string fallback = "")
        => values.TryGetValue(key, out var value) ? value.TrimEnd() : fallback;

    private static int GetInt(Dictionary<string, string> values, string key, int fallback)
        => values.TryGetValue(key, out var value) && int.TryParse(value.Trim(), out var result) ? result : fallback;

    private static bool GetBool(Dictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out var value)) return false;
        var text = value.Trim();
        return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static string Clean(string value)
        => value.Replace("\r", " ").Replace("\n", " ").TrimEnd();

    private static void AddText(StringBuilder sb, string key, string? value)
        => sb.Append(key).Append('=').Append(Clean(value ?? "")).Append("\r\n");

    private static void AddInt(StringBuilder sb, string key, int value)
        => sb.Append(key).Append('=').Append(value).Append("\r\n");

    private static void AddBool(StringBuilder sb, string key, bool value)
        => sb.Append(key).Append('=').Append(value ? '1' : '0').Append("\r\n");
}
