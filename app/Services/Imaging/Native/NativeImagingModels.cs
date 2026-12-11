namespace DeepSeekCHAN.Services.Imaging.Native;

public enum NativeImageMode
{
    BuildImageFile = 0,
    BuildDevice = 1,
    WriteImage = 2,
    ReadDisc = 3,
    VerifyDisc = 4,
    Discovery = 5,
}

public enum NativeImageFileSystem
{
    Iso9660 = 1,
    Iso9660Joliet = 3,
    Udf = 4,
    Iso9660JolietUdf = 7,
}

public enum NativeBootPlatform
{
    Bios = 0,
    Uefi = 0xEF,
}

public sealed record NativeImageRequest(
    IReadOnlyList<string> Sources,
    string OutputPath,
    NativeImageFileSystem FileSystem,
    string VolumeLabel,
    string? BootImage,
    NativeBootPlatform BootPlatform,
    bool FlattenFolders);

public sealed record DiscDeviceInfo(
    string Id,
    string DisplayName,
    string VolumePath,
    string VendorId,
    string ProductId)
{
    public bool IsReady => !string.IsNullOrWhiteSpace(VolumePath);
}

public sealed class NativeImagingException : Exception
{
    public NativeImagingException(string key, string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail) ? key : detail)
    {
        Key = key;
    }

    public string Key { get; }
}
