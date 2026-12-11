namespace DeepSeekCHAN.Rules;

public static class PathResolver
{
    public static string Expand(string? raw, ScanContext context)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Replace("%0%", context.AppDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        s = Environment.ExpandEnvironmentVariables(s);
        return s.Trim();
    }

    public static bool HasWildcard(string s) => s.IndexOfAny('*', '?') >= 0;

    public static bool WildcardMatch(string input, string pattern)
    {
        var sb = new System.Text.StringBuilder("^");
        foreach (var ch in pattern)
        {
            sb.Append(ch switch
            {
                '*' => ".*",
                '?' => ".",
                _ => System.Text.RegularExpressions.Regex.Escape(ch.ToString()),
            });
        }
        sb.Append('$');
        return System.Text.RegularExpressions.Regex.IsMatch(input, sb.ToString(), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}