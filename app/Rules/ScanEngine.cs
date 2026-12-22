namespace DeepSeekCHAN.Rules;

public enum ScanStatus { Ready, Empty, Unsupported, NotApplicable, RequiresAdmin }

public sealed class ScanTarget
{
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public int Files { get; init; }
}

public sealed class ScanResult
{
    public CleanupItem Item { get; init; } = null!;
    public ScanRule? MatchedRule { get; set; }
    public List<ScanTarget> Targets { get; } = new();
    public List<ActionNode> CustomActions { get; } = new();
    public List<string> Unsupported { get; } = new();
    public List<string> AdminRequired { get; } = new();
    public long TotalBytes { get; set; }
    public long CustomBytes { get; set; }
    public int CustomItems { get; set; }
    public bool CanExecute { get; set; }
    public ScanStatus Status { get; set; } = ScanStatus.Empty;
}

public sealed class ScanEngine(ScanContext context)
{
    private readonly ScanContext _context = context;

    public ScanResult Scan(CleanupItem item, CancellationToken cancellationToken)
    {
        var result = new ScanResult { Item = item };

        foreach (var rule in item.Scans)
        {
            if (!rule.Applicable.Evaluate(_context)) continue;
            result.MatchedRule = rule;
            break;
        }

        if (result.MatchedRule is null)
        {
            result.Status = ScanStatus.NotApplicable;
            return result;
        }

        foreach (var action in result.MatchedRule.Actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (action.Kind)
            {
                case "General":
                    AddGeneralTargets(action, result, cancellationToken);
                    break;
                case "Custom":
                    var probe = CustomActions.Probe(action, _context, cancellationToken);
                    if (!probe.Supported)
                    {
                        var label = action.ProcName ?? "Custom";
                        result.Unsupported.Add(probe.Reason is { Length: > 0 } ? label + " (" + probe.Reason + ")" : label);
                    }
                    else if (probe.Applicable || (probe.RequiresAdmin && !_context.IsElevated))
                    {
                        if (probe.RequiresAdmin && !_context.IsElevated)
                        {
                            result.AdminRequired.Add(action.ProcName ?? "Custom");
                        }
                        else
                        {
                            result.CustomActions.Add(action);
                            result.TotalBytes += probe.Bytes;
                            result.CustomBytes += probe.Bytes;
                            result.CustomItems += probe.Items;
                        }
                    }
                    break;
                case "ExplorerNotify":
                    break;
                default:
                    result.Unsupported.Add(action.Kind);
                    break;
            }
        }

        result.TotalBytes += result.Targets.Sum(t => t.Size);
        result.CanExecute = result.AdminRequired.Count == 0 && (result.Targets.Count > 0 || result.CustomActions.Count > 0);
        result.Status = result.AdminRequired.Count > 0
            ? ScanStatus.RequiresAdmin
            : result.CanExecute ? ScanStatus.Ready
            : result.Unsupported.Count > 0 ? ScanStatus.Unsupported : ScanStatus.Empty;
        return result;
    }

    private void AddGeneralTargets(ActionNode action, ScanResult result, CancellationToken cancellationToken)
    {
        var root = PathResolver.Expand(action.RootPath, _context);
        if (string.IsNullOrWhiteSpace(root)) return;
        try { root = Path.GetFullPath(root); } catch { return; }

        var matched = new List<string>();
        if (action.Queries.Count == 0)
        {
            if (Directory.Exists(root) || File.Exists(root)) matched.Add(root);
        }
        else
        {
            foreach (var query in action.Queries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var expanded = PathResolver.Expand(query, _context);
                var pattern = Path.IsPathRooted(expanded) ? expanded : Path.Combine(root, expanded);
                foreach (var hit in ExpandPattern(pattern))
                {
                    if (!IsExcluded(root, hit, action.Excluded)) matched.Add(hit);
                }
            }
        }

        foreach (var path in matched.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            string fullPath;
            try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch { continue; }
            var isDirectory = Directory.Exists(fullPath);

            // TMP and TEMP commonly point to the same folder. Do not count or delete
            // a target twice when actions overlap or one root is nested inside another.
            if (result.Targets.Any(t => IsSameOrDescendant(fullPath, t.Path))) continue;
            if (isDirectory)
                result.Targets.RemoveAll(t => IsSameOrDescendant(t.Path, fullPath));

            var (size, files) = SizeOf(fullPath, cancellationToken);
            result.Targets.Add(new ScanTarget
            {
                Path = fullPath,
                IsDirectory = isDirectory,
                Size = size,
                Files = files,
            });
        }
    }

    private static bool IsSameOrDescendant(string path, string ancestor)
    {
        if (string.Equals(path, ancestor, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = Path.EndsInDirectorySeparator(ancestor)
            ? ancestor
            : ancestor + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ExpandPattern(string pattern)
    {
        var dir = Path.GetDirectoryName(pattern);
        var leaf = Path.GetFileName(pattern);
        if (string.IsNullOrEmpty(dir)) yield break;
        if (!Directory.Exists(dir)) yield break;

        if (!PathResolver.HasWildcard(leaf))
        {
            if (File.Exists(pattern) || Directory.Exists(pattern)) yield return pattern;
            yield break;
        }

        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(dir, leaf, SearchOption.TopDirectoryOnly); }
        catch { yield break; }
        foreach (var entry in entries) yield return entry;
    }

    private static bool IsExcluded(string root, string fullPath, List<string> excluded)
    {
        if (excluded.Count == 0) return false;
        var relative = Path.GetRelativePath(root, fullPath);
        var name = Path.GetFileName(fullPath);
        foreach (var raw in excluded)
        {
            var pattern = raw.Trim();
            if (pattern.Length == 0) continue;
            if (PathResolver.HasWildcard(pattern))
            {
                if (PathResolver.WildcardMatch(relative, pattern) || PathResolver.WildcardMatch(name, pattern)) return true;
            }
            else if (string.Equals(relative, pattern, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static (long Size, int Files) SizeOf(string path, CancellationToken cancellationToken)
    {
        long total = 0;
        var count = 0;
        try
        {
            if (File.Exists(path))
            {
                return (new FileInfo(path).Length, 1);
            }
            if (!Directory.Exists(path)) return (0, 0);

            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir); }
                catch { continue; }
                foreach (var entry in entries)
                {
                    try
                    {
                        var info = new FileInfo(entry);
                        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (info.Attributes.HasFlag(FileAttributes.Directory))
                        {
                            stack.Push(entry);
                        }
                        else
                        {
                            total += info.Length;
                            count++;
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return (total, count);
    }
}
