using System.Text.Json;
using DeepSeekCHAN.Rules;

namespace DeepSeekCHAN.Services;

/// <summary>
/// 清理条目来自 Dism++ 的 Data.xml，名称/描述/警告/分组都是中文原文。
/// 英文界面下用 Assets/i18n/cleanup.en.json 把可翻译字段替换掉；找不到条目时保留原文。
/// </summary>
public static class CleanupLocalizer
{
    private sealed class ItemText
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Warning { get; set; }
    }

    private static Dictionary<string, ItemText>? _items;
    private static Dictionary<string, string>? _groups;

    public static void Apply(IReadOnlyList<CleanupItem> items)
    {
        if (!IsEnglish(Loc.CurrentLanguage)) return;
        if (!Load()) return;

        foreach (var item in items)
        {
            if (_groups!.TryGetValue(item.Group, out var group)) item.Group = group;
            if (!_items!.TryGetValue(item.Name, out var text)) continue;
            if (!string.IsNullOrEmpty(text.Name)) item.Name = text.Name;
            if (!string.IsNullOrEmpty(text.Description)) item.Description = text.Description;
            if (!string.IsNullOrEmpty(text.Warning)) item.Warning = text.Warning;
        }
    }

    private static bool IsEnglish(string language) =>
        language.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    private static bool Load()
    {
        if (_items is not null) return true;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "i18n", "cleanup.en.json");
            if (!File.Exists(path)) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;

            var items = new Dictionary<string, ItemText>(StringComparer.Ordinal);
            if (root.TryGetProperty("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in itemsElement.EnumerateObject())
                {
                    var text = new ItemText();
                    if (property.Value.TryGetProperty("name", out var name)) text.Name = name.GetString();
                    if (property.Value.TryGetProperty("description", out var description)) text.Description = description.GetString();
                    if (property.Value.TryGetProperty("warning", out var warning)) text.Warning = warning.GetString();
                    items[property.Name] = text;
                }
            }

            var groups = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("groups", out var groupsElement) && groupsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in groupsElement.EnumerateObject())
                {
                    groups[property.Name] = property.Value.GetString() ?? property.Name;
                }
            }

            _items = items;
            _groups = groups;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
