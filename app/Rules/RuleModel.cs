using Microsoft.Win32;

namespace DeepSeekCHAN.Rules;

public sealed class CleanupItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Warning { get; set; } = "";
    public string Group { get; set; } = "";
    public int Level { get; init; } = 2;
    public List<ScanRule> Scans { get; } = new();

    public bool Disabled { get; set; }

    public bool IsExpertOnly => Level == 0;
    public bool DefaultChecked { get; init; }
}

public sealed class ScanRule
{
    public int WorkSeconds { get; init; } = 1;
    public string? Name { get; init; }
    public string? Warning { get; init; }
    public PredicateNode Applicable { get; set; } = TruePredicate.Instance;
    public List<ActionNode> Actions { get; } = new();
}

public sealed class ActionNode
{
    public string Kind { get; init; } = "";
    public string? ProcName { get; init; }
    public string? Flags { get; init; }
    public string? RootPath { get; init; }
    public string? Type { get; init; }
    public List<string> Queries { get; } = new();
    public List<string> Excluded { get; } = new();
}

public sealed class ScanContext
{
    public bool IsOnline { get; init; } = true;
    public string AppDir { get; init; } = AppContext.BaseDirectory;
    public bool Is64Bit { get; init; } = Environment.Is64BitOperatingSystem;
    public bool IsElevated { get; init; }
}

public abstract class PredicateNode
{
    public abstract bool Evaluate(ScanContext context);
}

public sealed class TruePredicate : PredicateNode
{
    public static readonly TruePredicate Instance = new();
    public override bool Evaluate(ScanContext context) => true;
}

public sealed class FalsePredicate : PredicateNode
{
    public static readonly FalsePredicate Instance = new();
    public override bool Evaluate(ScanContext context) => false;
}

public sealed class UnknownPredicate(string tag) : PredicateNode
{
    public string Tag { get; } = tag;
    public override bool Evaluate(ScanContext context) => false;
}

public sealed class AllOfPredicate(List<PredicateNode> children) : PredicateNode
{
    public List<PredicateNode> Children { get; } = children;
    public override bool Evaluate(ScanContext context) => Children.All(c => c.Evaluate(context));
}

public sealed class AnyOfPredicate(List<PredicateNode> children) : PredicateNode
{
    public List<PredicateNode> Children { get; } = children;
    public override bool Evaluate(ScanContext context) => Children.Any(c => c.Evaluate(context));
}

public sealed class NotPredicate(PredicateNode child) : PredicateNode
{
    public PredicateNode Child { get; } = child;
    public override bool Evaluate(ScanContext context) => !Child.Evaluate(context);
}

public sealed class FileExistPredicate(string path) : PredicateNode
{
    public string Path { get; } = path;
    public override bool Evaluate(ScanContext context)
    {
        var p = PathResolver.Expand(Path, context);
        return !string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p));
    }
}

public sealed class RegExistPredicate(string key, string? value, bool wow64) : PredicateNode
{
    public string Key { get; } = key;
    public string? Value { get; } = value;
    public bool Wow64 { get; } = wow64;

    public override bool Evaluate(ScanContext context)
    {
        try
        {
            var (root, sub) = RegistryPath.Split(Key);
            if (root is null) return false;
            using var baseKey = RegistryKey.OpenBaseKey(root.Value, Wow64 ? RegistryView.Registry32 : RegistryView.Registry64);
            using var subKey = baseKey.OpenSubKey(sub);
            if (subKey is null) return false;
            return string.IsNullOrEmpty(Value) || subKey.GetValue(Value) is not null || subKey.GetValue(Value, null) is not null;
        }
        catch { return false; }
    }
}

public sealed class OsVersionPredicate(string? compare, string text) : PredicateNode
{
    public string? Compare { get; } = compare;
    public string Text { get; } = text;

    public override bool Evaluate(ScanContext context)
    {
        if (!Version.TryParse(Text.Trim(), out var want)) return false;
        var cur = Environment.OSVersion.Version;
        var cmp = Compare?.Trim() switch
        {
            "<" => cur < want,
            "<=" => cur <= want,
            ">" => cur > want,
            ">=" => cur >= want,
            "=" => cur == want,
            _ => false,
        };
        return cmp;
    }
}

public sealed class ImageFlagsPredicate(int flags) : PredicateNode
{
    public int Flags { get; } = flags;
    public override bool Evaluate(ScanContext context) => context.IsOnline && (Flags & 1) != 0;
}

public sealed class ArchPredicate(string arch) : PredicateNode
{
    public string Arch { get; } = arch;
    public override bool Evaluate(ScanContext context)
    {
        var a = Arch.Trim().ToLowerInvariant();
        if (a is "amd64" or "x64" or "x86_64") return context.Is64Bit;
        if (a is "x86" or "i386" or "i686") return !context.Is64Bit;
        return false;
    }
}

public sealed class RegistryPath
{
    public static (RegistryHive? Root, string SubKey) Split(string full)
    {
        var index = full.IndexOf('\\');
        var rootName = index < 0 ? full : full[..index];
        var sub = index < 0 ? "" : full[(index + 1)..];
        var root = rootName.ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => RegistryHive.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => RegistryHive.CurrentUser,
            "HKEY_CLASSES_ROOT" or "HKCR" => RegistryHive.ClassesRoot,
            "HKEY_USERS" or "HKU" => RegistryHive.Users,
            _ => (RegistryHive?)null,
        };
        return (root, sub);
    }
}
