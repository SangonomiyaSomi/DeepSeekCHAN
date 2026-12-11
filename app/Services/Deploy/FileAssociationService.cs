using System.Xml.Linq;

namespace DeepSeekCHAN.Services.Deploy;

/// <summary>
/// 原生默认应用关联（OEMDefaultAssociations.xml）读写。
/// Windows 映像：<根目录>\Windows\System32\OEMDefaultAssociations.xml；
/// 联机映像：%windir%\System32\OEMDefaultAssociations.xml。
/// </summary>
public static class FileAssociationService
{
    public static string OnlineXmlPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32",
        "OEMDefaultAssociations.xml");

    public static string OfflineXmlPath(string imageRoot) => Path.Combine(
        Path.GetFullPath(imageRoot),
        "Windows",
        "System32",
        "OEMDefaultAssociations.xml");

    public static bool IsValidImageRoot(string imageRoot) =>
        imageRoot.Length > 0 && Directory.Exists(Path.Combine(Path.GetFullPath(imageRoot), "Windows", "System32"));

    public static Task<string> ImportOfflineAsync(string imageRoot, string sourceXmlPath, CancellationToken ct = default) =>
        ImportAsync(imageRoot, sourceXmlPath, true, ct);

    public static Task<string> ImportOnlineAsync(string sourceXmlPath, CancellationToken ct = default) =>
        ImportAsync(null, sourceXmlPath, false, ct);

    public static Task<string> ExportOfflineAsync(string imageRoot, string destinationXmlPath, CancellationToken ct = default) =>
        ExportAsync(imageRoot, destinationXmlPath, true, ct);

    public static Task<string> ExportOnlineAsync(string destinationXmlPath, CancellationToken ct = default) =>
        ExportAsync(null, destinationXmlPath, false, ct);

    public static Task<bool> DeleteOfflineAsync(string imageRoot, CancellationToken ct = default) =>
        DeleteAsync(imageRoot, true, ct);

    public static Task<bool> DeleteOnlineAsync(CancellationToken ct = default) =>
        DeleteAsync(null, false, ct);

    private static async Task<string> ImportAsync(string? imageRoot, string sourceXmlPath, bool offline, CancellationToken ct)
    {
        var target = ResolveTarget(imageRoot, offline);
        if (!File.Exists(sourceXmlPath))
        {
            throw new DeployException("L.Deploy.Error.SourceMissing");
        }

        ValidateXml(sourceXmlPath);
        var directory = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(directory))
        {
            throw new DeployException("L.Deploy.Error.TargetMissing");
        }

        await Task.Run(() =>
        {
            try { File.Copy(sourceXmlPath, target, true); }
            catch (Exception ex) { throw new DeployException("L.Deploy.Error.CopyFailed", ex.Message); }
        }, ct);
        return target;
    }

    private static async Task<string> ExportAsync(string? imageRoot, string destinationXmlPath, bool offline, CancellationToken ct)
    {
        var source = ResolveTarget(imageRoot, offline);
        if (!File.Exists(source))
        {
            throw new DeployException("L.Deploy.Error.SourceMissing");
        }

        var directory = Path.GetDirectoryName(destinationXmlPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            throw new DeployException("L.Deploy.Error.TargetMissing");
        }

        await Task.Run(() =>
        {
            try { File.Copy(source, destinationXmlPath, true); }
            catch (Exception ex) { throw new DeployException("L.Deploy.Error.CopyFailed", ex.Message); }
        }, ct);
        return destinationXmlPath;
    }

    private static async Task<bool> DeleteAsync(string? imageRoot, bool offline, CancellationToken ct)
    {
        var target = ResolveTarget(imageRoot, offline);
        if (!File.Exists(target)) return false;
        await Task.Run(() =>
        {
            try { File.Delete(target); }
            catch (Exception ex) { throw new DeployException("L.Deploy.Error.DeleteFailed", ex.Message); }
        }, ct);
        return true;
    }

    private static string ResolveTarget(string? imageRoot, bool offline)
    {
        if (!offline) return OnlineXmlPath;
        if (string.IsNullOrWhiteSpace(imageRoot) || !IsValidImageRoot(imageRoot))
        {
            throw new DeployException("L.Deploy.Error.RootInvalid");
        }
        return OfflineXmlPath(imageRoot);
    }

    private static void ValidateXml(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            XDocument.Load(stream);
        }
        catch (Exception ex)
        {
            throw new DeployException("L.Deploy.Error.InvalidXml", ex.Message);
        }
    }
}

public sealed class DeployException : Exception
{
    public string Key { get; }
    public string? Detail { get; }

    public DeployException(string key, string? detail = null) : base(detail ?? key)
    {
        Key = key;
        Detail = detail;
    }
}