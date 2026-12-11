using System.Text;

namespace DeepSeekCHAN.Services;

public static class PwshRunner
{
    private const string ErrorMarker = "__PSERR__";

    public static Task<ProcessResult> RunAsync(string script, CancellationToken cancellationToken = default)
    {
        var wrapped = "$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'\n"
            + "try {\n" + script + "\n} catch { [Console]::Error.WriteLine('" + ErrorMarker + "' + $_.Exception.Message); exit 1 }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        return ProcessRunner.RunAsync("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, cancellationToken);
    }

    public static async Task<ProcessResult> RunCheckedAsync(string script, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(script, cancellationToken);
        if (result.ExitCode != 0)
        {
            var message = Describe(result);
            if (message.Contains("requires elevation", StringComparison.OrdinalIgnoreCase))
            {
                message = Loc.Get("L.Common.NeedAdmin");
            }
            throw new InvalidOperationException(message.Length == 0
                ? $"PowerShell exited with code {result.ExitCode}."
                : message);
        }
        return result;
    }

    private static string Describe(ProcessResult result)
    {
        var lines = result.Error.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("<Objs") && !l.StartsWith("#< CLIXML"))
            .Select(l => l.Contains(ErrorMarker) ? l[(l.IndexOf(ErrorMarker, StringComparison.Ordinal) + ErrorMarker.Length)..].Trim() : l)
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count > 0) return string.Join("\n", lines);
        return result.Output.Trim();
    }

    public static List<string[]> ParseTsv(string output)
    {
        var rows = new List<string[]>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            rows.Add(line.Split('\t'));
        }
        return rows;
    }
}