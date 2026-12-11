using System.Xml.Linq;

namespace DeepSeekCHAN.Services.Imaging;

public enum WimCompression
{
    None = 0,
    Xpress = 1,
    Lzx = 2,
    Lzms = 3,
}

public sealed record WimImageInfo(
    int Index,
    string Name,
    string Description,
    string DisplayName,
    string DisplayDescription,
    long SizeBytes,
    int FileCount,
    int DirectoryCount,
    string Architecture,
    string Version,
    string EditionId)
{
    public string Title => string.IsNullOrWhiteSpace(DisplayName)
        ? (string.IsNullOrWhiteSpace(Name) ? $"#{Index}" : Name)
        : DisplayName;

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(DisplayDescription)) parts.Add(DisplayDescription);
            else if (!string.IsNullOrWhiteSpace(Description)) parts.Add(Description);
            if (!string.IsNullOrWhiteSpace(Architecture)) parts.Add(Architecture);
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add(Version);
            if (!string.IsNullOrWhiteSpace(EditionId)) parts.Add(EditionId);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>系统当前挂载的 WIM 映像（来自 WIMGetMountedImages）。</summary>
public sealed record MountedWimInfo(
    string WimPath,
    string MountPath,
    int ImageIndex,
    bool MountedForWrite);

public sealed record WimFileInfo(
    string Path,
    long FileSizeBytes,
    IReadOnlyList<WimImageInfo> Images)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Summary => $"{Images.Count} 个映像 · {FormatSize(FileSizeBytes)}";

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}

/// <summary>解析 wimgapi 返回的 XML；兼容文件级与单映像级两种根节点。</summary>
internal static class WimXml
{
    public static IReadOnlyList<WimImageInfo> Parse(string xml)
    {
        var document = XDocument.Parse(xml);
        var images = new List<WimImageInfo>();
        foreach (var element in document.Descendants().Where(e => e.Name.LocalName.Equals("IMAGE", StringComparison.OrdinalIgnoreCase)))
        {
            if (!int.TryParse((string?)element.Attribute("INDEX"), out var index) || index <= 0) continue;
            images.Add(new WimImageInfo(
                index,
                Value(element, "NAME") ?? "",
                Value(element, "DESCRIPTION") ?? "",
                Value(element, "DISPLAYNAME") ?? "",
                Value(element, "DISPLAYDESCRIPTION") ?? "",
                LongValue(element, "TOTALBYTES"),
                (int)LongValue(element, "FILECOUNT"),
                (int)LongValue(element, "DIRCOUNT"),
                Value(element, "WINDOWS", "ARCH") ?? Value(element, "ARCH") ?? "",
                FormatVersion(element),
                Value(element, "WINDOWS", "EDITIONID") ?? ""));
        }
        return images;
    }

    private static string FormatVersion(XElement image)
    {
        var major = Value(image, "WINDOWS", "VERSION", "MAJOR");
        var minor = Value(image, "WINDOWS", "VERSION", "MINOR");
        var build = Value(image, "WINDOWS", "VERSION", "BUILD");
        if (major is null && minor is null && build is null) return "";
        return string.Join(".", new[] { major, minor, build }.Where(v => !string.IsNullOrEmpty(v)));
    }

    private static string? Value(XElement root, params string[] path)
    {
        XElement? current = root;
        foreach (var name in path)
        {
            current = current?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (current is null) return null;
        }
        var value = current?.Value.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long LongValue(XElement root, params string[] path)
    {
        var value = Value(root, path);
        return long.TryParse(value, out var parsed) ? parsed : 0;
    }
}
