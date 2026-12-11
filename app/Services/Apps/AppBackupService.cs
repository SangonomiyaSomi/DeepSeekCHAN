using System.Text.Json;

namespace DeepSeekCHAN.Services.Apps;

public sealed record AppBackupEntry(string Id, string Name, string Version, string Source, string Manager);

public sealed class AppBackupFile
{
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public List<AppBackupEntry> Apps { get; set; } = new();
}

public static class AppBackupService
{
    public static int Export(IEnumerable<AppItem> items, string path)
    {
        var file = new AppBackupFile
        {
            Apps = items.Select(item => new AppBackupEntry(
                item.Id, item.Name, item.Version, item.Source, item.Manager)).ToList(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
        return file.Apps.Count;
    }

    public static IReadOnlyList<AppBackupEntry> Read(string path)
    {
        var file = JsonSerializer.Deserialize<AppBackupFile>(File.ReadAllText(path))
            ?? throw new InvalidDataException("备份文件无效。");
        return file.Apps;
    }
}
