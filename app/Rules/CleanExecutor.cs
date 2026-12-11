namespace DeepSeekCHAN.Rules;

public sealed class CleanReport
{
    public int DeletedFiles { get; set; }
    public long FreedBytes { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> Messages { get; } = new();
}

public static class CleanExecutor
{
    public static async Task<CleanReport> ExecuteAsync(IEnumerable<ScanResult> results, IProgress<string>? log, CancellationToken cancellationToken)
    {
        var report = new CleanReport();

        foreach (var result in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var target in result.Targets)
            {
                try
                {
                    if (target.IsDirectory)
                    {
                        Directory.Delete(target.Path, true);
                    }
                    else
                    {
                        File.Delete(target.Path);
                    }
                    report.DeletedFiles += target.Files;
                    report.FreedBytes += target.Size;
                    log?.Report($"{result.Item.Name}: {target.Path}");
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"{target.Path}: {ex.Message}");
                }
            }

            foreach (var action in result.CustomActions)
            {
                log?.Report(result.Item.Name);
                var code = await CustomActions.ExecuteAsync(action, log, cancellationToken);
                if (code != 0) report.Errors.Add($"{action.ProcName}: exit code {code}");
                else
                {
                    report.Messages.Add(result.Item.Name);
                    report.FreedBytes += result.CustomBytes;
                    report.DeletedFiles += result.CustomItems;
                }
            }
        }

        return report;
    }
}