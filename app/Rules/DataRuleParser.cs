using System.Xml.Linq;

namespace DeepSeekCHAN.Rules;

public static class DataRuleParser
{
    public static List<CleanupItem> Parse(string path)
    {
        var doc = XDocument.Load(path);
        var root = doc.Root?.Element("CleanCollection4");
        var items = new List<CleanupItem>();
        if (root is null) return items;

        foreach (var el in root.Elements("Item"))
        {
            var item = new CleanupItem
            {
                Name = Strip(el.Attribute("Name")?.Value),
                Level = ParseInt(el.Attribute("Level")?.Value, 2),
                DefaultChecked = IsTrue(el.Attribute("Default")?.Value),
                Description = Strip(el.Element("Description")?.Value),
                Warning = Strip(el.Element("Warning")?.Value),
                Group = Strip(el.Element("Group")?.Value) is { Length: > 0 } group ? group : "其他",
            };

            var scans = el.Element("ScanCollection")?.Elements("Scan").ToList()
                        ?? el.Elements("Scan").ToList();
            foreach (var scanEl in scans) item.Scans.Add(ParseScan(scanEl));
            if (item.Scans.Count == 0) continue;
            item.Disabled = item.Scans
                .SelectMany(scan => scan.Actions)
                .Any(action => string.Equals(action.ProcName, "DismHardLinkMerge", StringComparison.OrdinalIgnoreCase));
            items.Add(item);
        }

        return items;
    }

    private static ScanRule ParseScan(XElement el)
    {
        var rule = new ScanRule
        {
            WorkSeconds = ParseInt(el.Attribute("Work")?.Value, 1),
            Name = Strip(el.Element("Name")?.Value),
            Warning = Strip(el.Element("Warning")?.Value),
        };

        var applicable = el.Element("Applicable");
        rule.Applicable = ParseContainer(applicable);

        var activate = el.Element("Activate");
        if (activate is not null)
        {
            foreach (var actionEl in activate.Elements()) rule.Actions.Add(ParseAction(actionEl));
        }

        return rule;
    }

    private static ActionNode ParseAction(XElement el)
    {
        var action = new ActionNode
        {
            Kind = el.Name.LocalName,
            ProcName = el.Attribute("ProcName")?.Value,
            Flags = el.Attribute("Flags")?.Value,
            RootPath = el.Attribute("RootPath")?.Value,
            Type = el.Attribute("Type")?.Value,
        };
        foreach (var q in el.Elements("Query")) action.Queries.Add(q.Value);
        foreach (var ex in el.Elements("Excluded")) action.Excluded.Add(ex.Value);
        return action;
    }

    private static PredicateNode ParseContainer(XElement? el)
    {
        if (el is null) return TruePredicate.Instance;
        var children = el.Elements().Select(ParseNode).ToList();
        return children.Count switch
        {
            0 => TruePredicate.Instance,
            1 => children[0],
            _ => new AllOfPredicate(children),
        };
    }

    private static PredicateNode ParseNode(XElement el)
    {
        var name = el.Name.LocalName;
        return name switch
        {
            "True" => TruePredicate.Instance,
            "False" => FalsePredicate.Instance,
            "FileExist" => new FileExistPredicate(el.Attribute("FilePath")?.Value ?? ""),
            "RegExist" => new RegExistPredicate(
                el.Attribute("Key")?.Value ?? "",
                el.Attribute("Value")?.Value,
                IsTrue(el.Attribute("Wow64")?.Value)),
            "OSVersion" => new OsVersionPredicate(el.Attribute("Compare")?.Value ?? ">=", el.Value.Trim()),
            "ImageFlags" => new ImageFlagsPredicate(ParseInt(el.Value.Trim(), 0)),
            "Arch" => new ArchPredicate(el.Value.Trim()),
            "Or" => new AnyOfPredicate(el.Elements().Select(ParseNode).ToList()),
            "And" => new AllOfPredicate(el.Elements().Select(ParseNode).ToList()),
            "Not" => new NotPredicate(ParseContainer(el)),
            _ => new UnknownPredicate(name),
        };
    }

    private static bool IsTrue(string? s) =>
        string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1";

    private static int ParseInt(string? s, int fallback) => int.TryParse(s, out var v) ? v : fallback;

    private static string Strip(string? s) => (s ?? "").Trim().TrimStart('#').Trim();
}
