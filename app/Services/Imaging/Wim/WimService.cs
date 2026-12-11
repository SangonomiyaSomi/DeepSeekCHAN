using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services.Imaging;

public enum WimStage
{
    Opening,
    Reading,
    Creating,
    Capturing,
    Applying,
    Exporting,
    Splitting,
    Mounting,
    Committing,
    Unmounting,
}

public sealed record WimProgress(WimStage Stage, string? Detail = null);

public sealed class WimException(string key, string? detail = null) : Exception(detail ?? key)
{
    public string Key { get; } = key;
    public string? Detail { get; } = detail;
}

/// <summary>
/// Windows 映像操作。所有方法都在后台线程执行，调用方负责把进度与错误显示到界面。
/// 挂载会话必须由调用方保存并在卸载/退出时释放。
/// </summary>
public sealed class WimService
{
    private static readonly string TempPath = EnsureTemp();

    public Task<WimFileInfo> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Open(path, cancellationToken), cancellationToken);
    }

    public Task CaptureAsync(string sourceDirectory, string wimPath, WimCompression compression,
        string? name, string? description, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(sourceDirectory)) throw new WimException("L.Imaging.Error.SourceMissing");
            EnsureParent(wimPath);
            progress?.Report(new WimProgress(WimStage.Creating));
            var wim = WimNative.WIMCreateFile(wimPath, WimNative.GenericWrite, WimNative.CreateAlways, 0, (uint)compression, out _);
            if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.CreateWim");
            try
            {
                WimNative.WIMSetTemporaryPath(wim, TempPath);
                progress?.Report(new WimProgress(WimStage.Capturing, sourceDirectory));
                var image = WimNative.WIMCaptureImage(wim, sourceDirectory, 0);
                if (WimNative.IsInvalid(image)) throw LastError("L.Imaging.Error.Capture");
                WimNative.WIMCloseHandle(image);
            }
            finally
            {
                WimNative.WIMCloseHandle(wim);
            }
        }, cancellationToken);
    }

    public Task ApplyAsync(string wimPath, int imageIndex, string targetDirectory, bool verify,
        IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(wimPath)) throw new WimException("L.Imaging.Error.WimMissing");
            Directory.CreateDirectory(targetDirectory);
            var wim = WimNative.WIMCreateFile(wimPath, WimNative.GenericRead, WimNative.OpenExisting, 0, 0, out _);
            if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.OpenWim");
            try
            {
                WimNative.WIMSetTemporaryPath(wim, TempPath);
                progress?.Report(new WimProgress(WimStage.Reading, wimPath));
                var image = WimNative.WIMLoadImage(wim, (uint)imageIndex);
                if (WimNative.IsInvalid(image)) throw LastError("L.Imaging.Error.LoadImage");
                try
                {
                    progress?.Report(new WimProgress(WimStage.Applying, targetDirectory));
                    if (!WimNative.WIMApplyImage(image, targetDirectory, verify ? WimNative.FlagVerify : 0))
                        throw LastError("L.Imaging.Error.Apply");
                }
                finally
                {
                    WimNative.WIMCloseHandle(image);
                }
            }
            finally
            {
                WimNative.WIMCloseHandle(wim);
            }
        }, cancellationToken);
    }

    public Task ExportAsync(string sourceWimPath, IReadOnlyList<int> imageIndexes, string targetWimPath,
        WimCompression compression, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (imageIndexes.Count == 0) throw new WimException("L.Imaging.Error.NoImageSelected");
            EnsureParent(targetWimPath);
            var source = WimNative.WIMCreateFile(sourceWimPath, WimNative.GenericRead, WimNative.OpenExisting, 0, 0, out _);
            if (WimNative.IsInvalid(source)) throw LastError("L.Imaging.Error.OpenWim");
            var target = WimNative.WIMCreateFile(targetWimPath, WimNative.GenericWrite, WimNative.CreateAlways, 0, (uint)compression, out _);
            if (WimNative.IsInvalid(target))
            {
                WimNative.WIMCloseHandle(source);
                throw LastError("L.Imaging.Error.CreateWim");
            }
            try
            {
                WimNative.WIMSetTemporaryPath(source, TempPath);
                WimNative.WIMSetTemporaryPath(target, TempPath);
                foreach (var index in imageIndexes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var image = WimNative.WIMLoadImage(source, (uint)index);
                    if (WimNative.IsInvalid(image)) throw LastError("L.Imaging.Error.LoadImage");
                    try
                    {
                        progress?.Report(new WimProgress(WimStage.Exporting, $"#{index}"));
                        if (!WimNative.WIMExportImage(image, target, 0)) throw LastError("L.Imaging.Error.Export");
                    }
                    finally
                    {
                        WimNative.WIMCloseHandle(image);
                    }
                }
            }
            finally
            {
                WimNative.WIMCloseHandle(target);
                WimNative.WIMCloseHandle(source);
            }
        }, cancellationToken);
    }

    public Task SplitAsync(string wimPath, string firstPartPath, long partSizeBytes,
        IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureParent(firstPartPath);
            var wim = WimNative.WIMCreateFile(wimPath, WimNative.GenericRead, WimNative.OpenExisting, 0, 0, out _);
            if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.OpenWim");
            try
            {
                progress?.Report(new WimProgress(WimStage.Splitting, firstPartPath));
                var partSize = partSizeBytes;
                if (!WimNative.WIMSplitFile(wim, firstPartPath, ref partSize, 0)) throw LastError("L.Imaging.Error.Split");
            }
            finally
            {
                WimNative.WIMCloseHandle(wim);
            }
        }, cancellationToken);
    }

    public Task<WimMountSession> MountAsync(string wimPath, int imageIndex, string mountPath, bool readOnly,
        IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(wimPath)) throw new WimException("L.Imaging.Error.WimMissing");
            Directory.CreateDirectory(mountPath);
            var access = WimNative.GenericRead | WimNative.GenericMount;
            if (!readOnly) access |= WimNative.GenericWrite;
            var wim = WimNative.WIMCreateFile(wimPath, access, WimNative.OpenExisting, 0, 0, out _);
            if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.OpenWimForMount");
            var image = IntPtr.Zero;
            try
            {
                WimNative.WIMSetTemporaryPath(wim, TempPath);
                progress?.Report(new WimProgress(WimStage.Reading, wimPath));
                image = WimNative.WIMLoadImage(wim, (uint)imageIndex);
                if (WimNative.IsInvalid(image)) throw LastError("L.Imaging.Error.LoadImage");
                progress?.Report(new WimProgress(WimStage.Mounting, mountPath));
                if (!WimNative.WIMMountImageHandle(image, mountPath, readOnly ? WimNative.MountReadOnly : 0))
                    throw LastError("L.Imaging.Error.Mount");
                return new WimMountSession(wimPath, imageIndex, mountPath, readOnly, wim, image);
            }
            catch
            {
                if (!WimNative.IsInvalid(image)) WimNative.WIMCloseHandle(image);
                WimNative.WIMCloseHandle(wim);
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>提交挂载映像的修改但不卸载。失败时不会破坏挂载状态。</summary>
    public Task CommitAsync(WimMountSession session, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.IsOpen) throw new WimException("L.Imaging.Error.SessionClosed");
            if (session.ReadOnly) throw new WimException("L.Imaging.Error.ReadOnlyMount");
            if (!WimNative.WIMCommitImageHandle(session.ImageHandle, 0, out var newHandle))
                throw LastError("L.Imaging.Error.Commit");
            if (!WimNative.IsInvalid(newHandle)) WimNative.WIMCloseHandle(newHandle);
        }, cancellationToken);
    }

    public Task UnmountAsync(WimMountSession session, bool commitChanges, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.IsOpen) return;
            try
            {
                if (!WimNative.WIMUnmountImage(session.MountPath, session.WimPath, (uint)session.ImageIndex, commitChanges))
                    throw LastError("L.Imaging.Error.Unmount");
            }
            finally
            {
                session.CloseHandles();
            }
        }, cancellationToken);
    }

    public Task UnmountByPathAsync(string mountPath, string wimPath, int imageIndex, bool commitChanges,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!WimNative.WIMUnmountImage(mountPath, wimPath, (uint)imageIndex, commitChanges))
                throw LastError("L.Imaging.Error.Unmount");
        }, cancellationToken);
    }

    /// <summary>保存挂载映像的修改但不卸载。用 DISM 的 Commit-Wim，兼容页面重建后只有挂载路径的情况。</summary>
    public async Task CommitMountedAsync(string mountPath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(mountPath)) throw new WimException("L.Imaging.Error.MountMissing");
        var result = await ProcessRunner.RunAsync("dism.exe",
            $"/English /Commit-Wim /MountDir:\"{mountPath}\"", cancellationToken);
        if (result.ExitCode != 0)
        {
            var detail = (result.Output + Environment.NewLine + result.Error).Trim();
            throw new WimException("L.Imaging.Error.Commit", detail);
        }
    }


    /// <summary>把一个文件夹路径加入指定映像的路径列表（Dism++ 的“添加路径”）。</summary>
    public Task AddPathAsync(string wimPath, int imageIndex, string path, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(wimPath)) throw new WimException("L.Imaging.Error.WimMissing");
            if (!File.Exists(path) && !Directory.Exists(path)) throw new WimException("L.Imaging.Error.SourceMissing");
            var wim = WimNative.WIMCreateFile(wimPath, WimNative.GenericRead | WimNative.GenericWrite,
                WimNative.OpenExisting, 0, 0, out _);
            if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.OpenWimForWrite");
            try
            {
                var image = WimNative.WIMLoadImage(wim, (uint)imageIndex);
                if (WimNative.IsInvalid(image)) throw LastError("L.Imaging.Error.LoadImage");
                try
                {
                    if (!WimNative.WIMAddImagePath(image, path, 0)) throw LastError("L.Imaging.Error.AddPath");
                }
                finally
                {
                    WimNative.WIMCloseHandle(image);
                }
            }
            finally
            {
                WimNative.WIMCloseHandle(wim);
            }
        }, cancellationToken);
    }

    /// <summary>枚举系统当前挂载的 WIM。不需要打开具体文件，失败时返回空列表。</summary>
    public Task<IReadOnlyList<MountedWimInfo>> GetMountedImagesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<MountedWimInfo>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = new WimNative.WimMountList[128];
            var size = (uint)(buffer.Length * Marshal.SizeOf<WimNative.WimMountList>());
            if (!WimNative.WIMGetMountedImages(buffer, ref size))
            {
                // ERROR_MORE_DATA 时 size 会返回所需字节数；这里不重试，避免无限增长。
                return Array.Empty<MountedWimInfo>();
            }
            var count = (int)Math.Min((uint)buffer.Length, size / (uint)Marshal.SizeOf<WimNative.WimMountList>());
            var result = new List<MountedWimInfo>(count);
            for (var i = 0; i < count; i++)
            {
                var item = buffer[i];
                if (string.IsNullOrWhiteSpace(item.WimPath)) continue;
                result.Add(new MountedWimInfo(item.WimPath, item.MountPath, (int)item.ImageIndex, item.MountedForRW != 0));
            }
            return result;
        }, cancellationToken);
    }

    public Task<bool> IsElevatedAsync()
    {
        return Task.Run(() =>
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        });
    }

    public Task DecryptFileAsync(string sourcePath, string targetPath, IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // ESD 解密与 WIM 导出使用同一套 API：逐个索引导出到未加密的 WIM。
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            WimFileInfo info = Open(sourcePath, cancellationToken);
            if (info.Images.Count == 0) throw new WimException("L.Imaging.Error.NoImageSelected");
            ExportAsync(sourcePath, info.Images.Select(i => i.Index).ToArray(), targetPath, WimCompression.Lzx, progress, cancellationToken)
                .GetAwaiter().GetResult();
        }, cancellationToken);
    }

    private static WimFileInfo Open(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) throw new WimException("L.Imaging.Error.WimMissing");
        var wim = WimNative.WIMCreateFile(path, WimNative.GenericRead, WimNative.OpenExisting, 0, 0, out _);
        if (WimNative.IsInvalid(wim)) throw LastError("L.Imaging.Error.OpenWim");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!WimNative.WIMGetImageInformation(wim, out var pointer, out var size))
                throw LastError("L.Imaging.Error.ReadInfo");
            string xml;
            try
            {
                xml = Marshal.PtrToStringUni(pointer) ?? "";
                if (xml.Length > 0 && xml[0] == '\uFEFF') xml = xml[1..];
            }
            finally { WimNative.FreeImageInfo(pointer); }
            var images = WimXml.Parse(xml);
            return new WimFileInfo(path, new FileInfo(path).Length, images);
        }
        finally
        {
            WimNative.WIMCloseHandle(wim);
        }
    }

    private static WimException LastError(string key)
        => new(key, WimNative.LastError());

    private static void EnsureParent(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
    }

    private static string EnsureTemp()
    {
        var path = Path.Combine(Path.GetTempPath(), "DeepSeekCHAN", "WimTemp");
        Directory.CreateDirectory(path);
        return path;
    }
}

/// <summary>一个挂载会话。卸载后必须调用 CloseHandles 或让 UnmountAsync 处理。</summary>
public sealed class WimMountSession : IDisposable
{
    public string WimPath { get; }
    public int ImageIndex { get; }
    public string MountPath { get; }
    public bool ReadOnly { get; }
    public IntPtr WimHandle { get; private set; }
    public IntPtr ImageHandle { get; private set; }
    public DateTimeOffset MountedAt { get; } = DateTimeOffset.Now;
    public bool IsOpen => ImageHandle != IntPtr.Zero;

    public WimMountSession(string wimPath, int imageIndex, string mountPath, bool readOnly, IntPtr wimHandle, IntPtr imageHandle)
    {
        WimPath = wimPath;
        ImageIndex = imageIndex;
        MountPath = mountPath;
        ReadOnly = readOnly;
        WimHandle = wimHandle;
        ImageHandle = imageHandle;
    }

    public void CloseHandles()
    {
        if (ImageHandle != IntPtr.Zero)
        {
            WimNative.WIMCloseHandle(ImageHandle);
            ImageHandle = IntPtr.Zero;
        }
        if (WimHandle != IntPtr.Zero)
        {
            WimNative.WIMCloseHandle(WimHandle);
            WimHandle = IntPtr.Zero;
        }
    }

    public void Dispose() => CloseHandles();
}
