using System.Globalization;

namespace DeepSeekCHAN.Services.AdvancedRun;

public sealed class AdvancedRunValidationIssue
{
    public string Key { get; }
    public object[] Args { get; }

    public AdvancedRunValidationIssue(string key, params object[] args)
    {
        Key = key;
        Args = args;
    }
}

/// <summary>
/// 在交给 AdvancedRun 之前做尽量轻的校验，避免出现“窗口一闪就消失”的静默失败。
/// 所有提示都返回语言键，由页面负责本地化。
/// </summary>
public static class AdvancedRunValidator
{
    public static List<AdvancedRunValidationIssue> Validate(AdvancedRunOptions o)
    {
        var issues = new List<AdvancedRunValidationIssue>();

        switch (o.RunMode)
        {
            case 1 when string.IsNullOrWhiteSpace(o.Program):
                issues.Add(new("L.AdvancedRun.Validation.NeedProgram"));
                break;
            case 2 when string.IsNullOrWhiteSpace(o.CommandLine):
                issues.Add(new("L.AdvancedRun.Validation.NeedTarget"));
                break;
            case 3 or 4 when string.IsNullOrWhiteSpace(o.CommandLine):
                issues.Add(new("L.AdvancedRun.Validation.NeedCommand"));
                break;
            case 5 when string.IsNullOrWhiteSpace(o.CommandLine):
                issues.Add(new("L.AdvancedRun.Validation.NeedScript"));
                break;
        }

        if (o.RunAs is 5 or 6 && string.IsNullOrWhiteSpace(o.RunAsProcessName))
            issues.Add(new("L.AdvancedRun.Validation.NeedProcess"));
        if (o.RunAs is 7 or 9 && string.IsNullOrWhiteSpace(o.RunAsUserName))
            issues.Add(new("L.AdvancedRun.Validation.NeedUserName"));

        if (o.UseWindowPosition && !TryParsePair(o.WindowPosition, requirePositive: false))
            issues.Add(new("L.AdvancedRun.Validation.InvalidPosition"));
        if (o.UseWindowSize && !TryParsePair(o.WindowSize, requirePositive: true))
            issues.Add(new("L.AdvancedRun.Validation.InvalidSize"));
        if (o.UseAffinityMask && !TryParseAffinity(o.AffinityMask))
            issues.Add(new("L.AdvancedRun.Validation.InvalidAffinity"));

        if (o.EnvironmentVariablesMode is 2 or 3)
        {
            var lines = o.EnvironmentVariables ?? new List<string>();
            if (o.EnvironmentVariablesMode == 3 && lines.Count == 0)
                issues.Add(new("L.AdvancedRun.Validation.EmptyEnv"));

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    issues.Add(new("L.AdvancedRun.Validation.InvalidEnvLine", i + 1));
                    break;
                }
            }
        }

        return issues;
    }

    private static bool TryParsePair(string text, bool requirePositive)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)) return false;
        return requirePositive ? a > 0 && b > 0 : true;
    }

    private static bool TryParseAffinity(string text)
    {
        var parts = text.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        var seen = new HashSet<int>();
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cpu)) return false;
            if (cpu is < 0 or > 63) return false;
            if (!seen.Add(cpu)) return false;
        }
        return true;
    }
}
