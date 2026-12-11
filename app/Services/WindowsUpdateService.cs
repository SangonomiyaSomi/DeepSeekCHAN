namespace DeepSeekCHAN.Services;

public sealed record WindowsUpdatePackage(string PackageName, string State, string InstallTime)
{
    public string DisplayName
    {
        get
        {
            var name = PackageName;
            var index = name.IndexOf('~');
            return index > 0 ? name[..index] : name;
        }
    }
}

public static class WindowsUpdateService
{
    private const string ListScript =
        "Get-WindowsPackage -Online | ForEach-Object { \"$($_.PackageName)`t$($_.PackageState)`t$($_.InstallTime)\" }";

    public static async Task<List<WindowsUpdatePackage>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var result = await PwshRunner.RunCheckedAsync(ListScript, cancellationToken);
        var list = new List<WindowsUpdatePackage>();
        foreach (var row in PwshRunner.ParseTsv(result.Output))
        {
            if (row.Length < 2) continue;
            var time = row.Length > 2 ? row[2] : "";
            list.Add(new WindowsUpdatePackage(row[0], row[1], time));
        }
        return list;
    }

    public static Task<ProcessResult> UninstallAsync(string packageName, CancellationToken cancellationToken = default)
    {
        var script = $"Remove-WindowsPackage -Online -PackageName '{packageName}' -NoRestart | Out-Null; 'OK'";
        return PwshRunner.RunCheckedAsync(script, cancellationToken);
    }
}