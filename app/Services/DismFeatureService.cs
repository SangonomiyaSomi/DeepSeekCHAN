using DeepSeekCHAN.Services.Dism;

namespace DeepSeekCHAN.Services;

public sealed record WindowsFeature(string Name, string DisplayName, string Description, string State, IReadOnlyList<string> Parents)
{
    public bool IsEnabled => string.Equals(State, "Enabled", StringComparison.OrdinalIgnoreCase);
    public bool IsPending => string.Equals(State, "Pending", StringComparison.OrdinalIgnoreCase);
}

public static class DismFeatureService
{
    private const string ListScript =
        "Get-WindowsOptionalFeature -Online | ForEach-Object { " +
        "$d = ($_.Description -replace '\\s+', ' '); " +
        "$n = if ($_.DisplayName) { $_.DisplayName } else { $_.FeatureName }; " +
        "\"$($_.FeatureName)$([char]9)$n$([char]9)$d$([char]9)$($_.State)\" }";

    public static async Task<List<WindowsFeature>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await Task.Run(() => EnumerateNative(), cancellationToken);
        }
        catch
        {
            return await EnumeratePowerShellAsync(cancellationToken);
        }
    }

    private static List<WindowsFeature> EnumerateNative()
    {
        lock (DismApiClient.Gate)
        {
            using var client = new DismApiClient();
            client.Open();
            var raw = client.GetFeatures();
            var known = new HashSet<string>(raw.Select(item => item.Name), StringComparer.OrdinalIgnoreCase);
            var list = new List<WindowsFeature>(raw.Count);
            foreach (var (name, state) in raw)
            {
                string? display = null;
                string? description = null;
                try
                {
                    var info = client.GetFeatureInfo(name);
                    display = info.DisplayName;
                    description = info.Description;
                }
                catch
                {
                }

                IReadOnlyList<string> parents = Array.Empty<string>();
                try
                {
                    parents = client.GetFeatureParents(name)
                        .Where(parent => !string.Equals(parent, name, StringComparison.OrdinalIgnoreCase) && known.Contains(parent))
                        .ToArray();
                }
                catch
                {
                }

                list.Add(new WindowsFeature(
                    name,
                    string.IsNullOrWhiteSpace(display) ? name : display,
                    description ?? "",
                    ToStateText(state),
                    parents));
            }

            return list.OrderBy(feature => feature.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    private static string ToStateText(DismPackageFeatureState state) => state switch
    {
        DismPackageFeatureState.Installed => "Enabled",
        DismPackageFeatureState.NotPresent => "Disabled",
        DismPackageFeatureState.Staged => "Disabled",
        DismPackageFeatureState.Removed => "Disabled",
        DismPackageFeatureState.Superseded => "Disabled",
        DismPackageFeatureState.InstallPending => "Pending",
        DismPackageFeatureState.UninstallPending => "Pending",
        DismPackageFeatureState.PartiallyInstalled => "Pending",
        _ => "Unknown",
    };

    private static async Task<List<WindowsFeature>> EnumeratePowerShellAsync(CancellationToken cancellationToken)
    {
        var result = await PwshRunner.RunCheckedAsync(ListScript, cancellationToken);
        var list = new List<WindowsFeature>();
        foreach (var row in PwshRunner.ParseTsv(result.Output))
        {
            if (row.Length < 2) continue;
            var state = row.Length > 3 ? row[3] : "";
            list.Add(new WindowsFeature(
                row[0],
                row[1].Length > 0 ? row[1] : row[0],
                row.Length > 2 ? row[2] : "",
                string.Equals(state, "Enabled", StringComparison.OrdinalIgnoreCase) ? "Enabled" : "Disabled",
                Array.Empty<string>()));
        }
        return list.OrderBy(feature => feature.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static Task<ProcessResult> SetEnabledAsync(string featureName, bool enabled, CancellationToken cancellationToken = default)
    {
        var verb = enabled ? "Enable-WindowsOptionalFeature" : "Disable-WindowsOptionalFeature";
        var script = $"{verb} -Online -FeatureName {Quote(featureName)} -All -NoRestart | Out-Null; 'OK'";
        return PwshRunner.RunCheckedAsync(script, cancellationToken);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}
