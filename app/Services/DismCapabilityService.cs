using DeepSeekCHAN.Services.Dism;

namespace DeepSeekCHAN.Services;

public sealed record WindowsCapability(string Name, string DisplayName, string Description, string State, long DownloadSize, long InstallSize)
{
    public bool IsInstalled => string.Equals(State, "Installed", StringComparison.OrdinalIgnoreCase);
}

public static class DismCapabilityService
{
    private const string ListArguments = "/English /online /get-capabilities /format:list";

    private const string ListScript =
        "Get-WindowsCapability -Online | ForEach-Object { " +
        "$d = ($_.Description -replace '\\s+', ' '); " +
        "$n = if ($_.DisplayName) { $_.DisplayName } else { $_.Name }; " +
        "\"$($_.Name)$([char]9)$n$([char]9)$d$([char]9)$($_.State)$([char]9)$($_.DownloadSize)$([char]9)$($_.InstallSize)\"" +
        " }";

    public static async Task<List<WindowsCapability>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var raw = await ListWithDismAsync(cancellationToken);
            if (raw.Count > 0) return await Task.Run(() => EnrichNative(raw), cancellationToken);
        }
        catch
        {
        }

        return await EnumeratePowerShellAsync(cancellationToken);
    }

    private static async Task<List<(string Name, string State)>> ListWithDismAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync("dism.exe", ListArguments, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error);

        var list = new List<(string Name, string State)>();
        string? name = null;
        foreach (var rawLine in result.Output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Capability Identity", StringComparison.OrdinalIgnoreCase))
            {
                var colon = line.IndexOf(':');
                name = colon >= 0 ? line[(colon + 1)..].Trim() : null;
            }
            else if (name is not null && line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
            {
                var colon = line.IndexOf(':');
                if (colon >= 0) list.Add((name, line[(colon + 1)..].Trim()));
                name = null;
            }
        }

        return list;
    }

    private static List<WindowsCapability> EnrichNative(List<(string Name, string State)> raw)
    {
        lock (DismApiClient.Gate)
        {
            using var client = new DismApiClient();
            client.Open();
            var list = new List<WindowsCapability>(raw.Count);
            foreach (var (name, state) in raw)
            {
                string? display = null;
                string? description = null;
                long download = 0;
                long install = 0;
                if (string.Equals(state, "Installed", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var info = client.GetCapabilityInfo(name);
                        display = info.DisplayName;
                        description = info.Description;
                        download = info.DownloadSize;
                        install = info.InstallSize;
                    }
                    catch
                    {
                    }
                }

                list.Add(new WindowsCapability(
                    name,
                    string.IsNullOrWhiteSpace(display) ? name : display,
                    description ?? "",
                    string.Equals(state, "Installed", StringComparison.OrdinalIgnoreCase) ? "Installed" : "NotPresent",
                    download,
                    install));
            }

            return list.OrderBy(capability => capability.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    private static async Task<List<WindowsCapability>> EnumeratePowerShellAsync(CancellationToken cancellationToken)
    {
        var result = await PwshRunner.RunCheckedAsync(ListScript, cancellationToken);
        var list = new List<WindowsCapability>();
        foreach (var row in PwshRunner.ParseTsv(result.Output))
        {
            if (row.Length < 2) continue;
            var download = row.Length > 4 && long.TryParse(row[4], out var d) ? d : 0;
            var install = row.Length > 5 && long.TryParse(row[5], out var i) ? i : 0;
            list.Add(new WindowsCapability(
                row[0],
                row[1].Length > 0 ? row[1] : row[0],
                row.Length > 2 ? row[2] : "",
                row.Length > 3 ? row[3] : "",
                download,
                install));
        }
        return list.OrderBy(capability => capability.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static Task<ProcessResult> InstallAsync(string name, CancellationToken cancellationToken = default)
    {
        var script = $"Add-WindowsCapability -Online -Name {Quote(name)} | Out-Null; 'OK'";
        return PwshRunner.RunCheckedAsync(script, cancellationToken);
    }

    public static Task<ProcessResult> RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        var script = $"Remove-WindowsCapability -Online -Name {Quote(name)} | Out-Null; 'OK'";
        return PwshRunner.RunCheckedAsync(script, cancellationToken);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}
