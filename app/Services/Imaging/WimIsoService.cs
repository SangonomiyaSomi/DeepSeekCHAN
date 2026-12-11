using DeepSeekCHAN.Services.Imaging.Native;

namespace DeepSeekCHAN.Services.Imaging;

/// <summary>
/// 用安装介质模板 + 原生 IMAPI2FS 构建 Windows ISO。模板提供 bootmgr、boot、efi、sources\boot.wim 等文件。
/// IMAPI2FS 一次只能带一个启动映像：优先使用 BIOS 的 etfsboot.com，没有时回退到 UEFI 的 efisys.bin。
/// </summary>
public static class WimIsoService
{
    public static async Task BuildFromEsdAsync(string esdPath, string? templateDirectory, string outputIso,
        string volumeLabel, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(esdPath)) throw new WimException("L.Imaging.Error.WimMissing");
        if (string.IsNullOrWhiteSpace(outputIso)) throw new WimException("L.Imaging.Error.NoOutput");

        var workRoot = Path.Combine(Path.GetTempPath(), "DeepSeekCHAN", "IsoWork", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        try
        {
            if (!string.IsNullOrWhiteSpace(templateDirectory))
            {
                if (!Directory.Exists(templateDirectory)) throw new WimException("L.Imaging.Error.TemplateMissing");
                progress?.Report(new WimProgress(WimStage.Creating, Loc.Get("L.Imaging.Windows.CopyingTemplate")));
                await CopyDirectoryAsync(templateDirectory, workRoot, cancellationToken);
            }

            var sources = Path.Combine(workRoot, "sources");
            Directory.CreateDirectory(sources);
            var installWim = Path.Combine(sources, "install.wim");
            var service = new WimService();
            var info = await service.OpenAsync(esdPath, cancellationToken);
            if (info.Images.Count == 0) throw new WimException("L.Imaging.Error.NoImageSelected");
            progress?.Report(new WimProgress(WimStage.Exporting, installWim));
            await service.ExportAsync(esdPath, info.Images.Select(i => i.Index).ToArray(), installWim,
                WimCompression.Lzx, progress, cancellationToken);

            var existingEsd = Path.Combine(sources, "install.esd");
            if (File.Exists(existingEsd))
            {
                try { File.Delete(existingEsd); } catch { }
            }

            var bootImage = Path.Combine(workRoot, "boot", "etfsboot.com");
            var bootPlatform = NativeBootPlatform.Bios;
            if (!File.Exists(bootImage))
            {
                var efi = Path.Combine(workRoot, "efi", "microsoft", "boot", "efisys.bin");
                if (File.Exists(efi))
                {
                    bootImage = efi;
                    bootPlatform = NativeBootPlatform.Uefi;
                }
            }

            var request = new NativeImageRequest(
                new[] { workRoot },
                outputIso,
                NativeImageFileSystem.Iso9660Joliet,
                volumeLabel,
                File.Exists(bootImage) ? bootImage : null,
                bootPlatform,
                FlattenFolders: true);

            progress?.Report(new WimProgress(WimStage.Creating, Loc.Get("L.Imaging.Windows.BuildingIso")));
            try
            {
                await NativeIsoBuilder.BuildAsync(request, null, cancellationToken);
            }
            catch (NativeImagingException ex)
            {
                throw new WimException("L.Imaging.Error.IsoBuild", ex.Message);
            }
        }
        finally
        {
            try { Directory.Delete(workRoot, true); } catch { }
        }
    }

    private static async Task CopyDirectoryAsync(string source, string target, CancellationToken cancellationToken)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(target, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = File.OpenRead(file);
            await using var output = File.Create(destination);
            await input.CopyToAsync(output, cancellationToken);
        }
    }
}
