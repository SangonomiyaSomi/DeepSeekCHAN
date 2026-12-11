using System.Text.Json;
using Microsoft.UI.Xaml;

namespace DeepSeekCHAN.Services;

public static class Loc
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);

    public static string CurrentLanguage { get; private set; } = "zh-Hans";

    public static void Load(string language)
    {
        CurrentLanguage = language;
        Map.Clear();
        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "i18n");
        Merge(Path.Combine(dir, "zh-Hans.json"));
        if (!string.Equals(language, "zh-Hans", StringComparison.OrdinalIgnoreCase))
        {
            Merge(Path.Combine(dir, language + ".json"));
        }

        var resources = Application.Current.Resources;
        foreach (var (key, value) in Map) resources[key] = value;
    }

    public static string Get(string key) => Map.TryGetValue(key, out var value) ? value : key;

    /// <summary>取带占位符的文案，例如 "剩余寿命 {0}%"。格式串损坏时回退原文，不让 UI 崩。</summary>
    public static string Get(string key, params object[] args)
    {
        var text = Get(key);
        try
        {
            return string.Format(text, args);
        }
        catch (FormatException)
        {
            return text;
        }
    }

    private static void Merge(string path)
    {
        if (!File.Exists(path)) return;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Flatten(document.RootElement, "");
    }

    private static void Flatten(JsonElement element, string prefix)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Flatten(property.Value, prefix.Length == 0 ? property.Name : prefix + "." + property.Name);
                }
                break;
            case JsonValueKind.String:
                Map[prefix] = element.GetString() ?? "";
                break;
        }
    }
}