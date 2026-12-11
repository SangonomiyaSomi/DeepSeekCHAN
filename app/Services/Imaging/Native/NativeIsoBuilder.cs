using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace DeepSeekCHAN.Services.Imaging.Native;

public static class NativeIsoBuilder
{
    private const uint StgmRead = 0;
    private const uint StgmShareDenyWrite = 0x20;
    private const uint FileAttributeNormal = 0x80;

    public static Task BuildAsync(NativeImageRequest request, IProgress<string>? progress, CancellationToken cancellationToken)
        => Task.Run(() => BuildCore(request, progress, cancellationToken), cancellationToken);

    private static void BuildCore(NativeImageRequest request, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        Validate(request);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);

        dynamic? image = null;
        dynamic? root = null;
        dynamic? result = null;
        dynamic? boot = null;
        IStream? bootStream = null;
        try
        {
            var imageType = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
                ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2FS is not registered.");
            image = Activator.CreateInstance(imageType)!;
            image.FileSystemsToCreate = (int)request.FileSystem;
            image.VolumeName = NormalizeLabel(request.VolumeLabel);
            root = image.Root;

            var entries = CollectEntries(request, progress);
            var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var directory in entries.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CreateDirectoryTree(root, directory, createdDirectories);
            }

            var addedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in entries.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!addedFiles.Add(file.ImagePath))
                {
                    continue;
                }

                using var input = NativeFileStream.OpenRead(file.SourcePath);
                root.AddFile(file.ImagePath, input.Stream);
                progress?.Report("file:" + file.ImagePath);
            }

            if (!string.IsNullOrWhiteSpace(request.BootImage))
            {
                cancellationToken.ThrowIfCancellationRequested();
                bootStream = NativeFileStream.OpenRead(request.BootImage!).Stream;
                var bootType = Type.GetTypeFromProgID("IMAPI2FS.BootOptions")
                    ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2FS.BootOptions is not registered.");
                boot = Activator.CreateInstance(bootType)!;
                boot.AssignBootImage(bootStream);
                boot.PlatformId = (int)request.BootPlatform;
                image.BootImageOptions = boot;
                progress?.Report("boot");
            }

            progress?.Report("image");
            result = image.CreateResultImage();
            var stream = (IStream)result.ImageStream;
            using var output = new FileStream(request.OutputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            CopyStream(stream, output, cancellationToken);
            output.Flush(true);
            progress?.Report("done");
        }
        finally
        {
            if (bootStream is not null)
            {
                Marshal.FinalReleaseComObject(bootStream);
            }

            Release(result);
            Release(boot);
            Release(root);
            Release(image);
        }
    }

    private static void Validate(NativeImageRequest request)
    {
        if (request.Sources.Count == 0)
        {
            throw new NativeImagingException("L.Imaging.Error.NoSources");
        }

        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            throw new NativeImagingException("L.Imaging.Error.NoDestination");
        }

        foreach (var source in request.Sources)
        {
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                throw new NativeImagingException("L.Imaging.Error.SourceMissing", source);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.BootImage) && !File.Exists(request.BootImage))
        {
            throw new NativeImagingException("L.Imaging.Error.BootMissing", request.BootImage);
        }
    }

    private sealed record FileEntry(string SourcePath, string ImagePath);

    private sealed record EntrySet(List<string> Directories, List<FileEntry> Files);

    private static EntrySet CollectEntries(NativeImageRequest request, IProgress<string>? progress)
    {
        var directories = new List<string>();
        var files = new List<FileEntry>();
        var usedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in request.Sources)
        {
            if (File.Exists(source))
            {
                var name = Path.GetFileName(source);
                var imagePath = UniqueName(name, usedFileNames);
                files.Add(new FileEntry(source, imagePath));
                continue;
            }

            var folderName = new DirectoryInfo(source).Name;
            var prefix = request.FlattenFolders ? string.Empty : folderName;
            if (!request.FlattenFolders)
            {
                directories.Add(folderName);
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
            };

            foreach (var directory in Directory.EnumerateDirectories(source, "*", options))
            {
                var relative = Path.GetRelativePath(source, directory);
                directories.Add(Combine(prefix, relative));
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", options))
            {
                var relative = Path.GetRelativePath(source, file);
                var imagePath = Combine(prefix, relative);
                if (!usedFileNames.Add(imagePath))
                {
                    continue;
                }

                files.Add(new FileEntry(file, imagePath));
                if (files.Count % 200 == 0)
                {
                    progress?.Report("scan:" + files.Count);
                }
            }
        }

        return new EntrySet(directories, files);
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = stem + " (" + i + ")" + extension;
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Combine(string prefix, string relative)
    {
        var normalized = relative.Replace('/', '\\');
        if (string.IsNullOrEmpty(prefix))
        {
            return normalized;
        }

        return string.IsNullOrEmpty(normalized) ? prefix : prefix + "\\" + normalized;
    }

    private static void CreateDirectoryTree(dynamic root, string path, HashSet<string> created)
    {
        var segments = path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var current = new StringBuilder();
        foreach (var segment in segments)
        {
            if (current.Length > 0)
            {
                current.Append('\\');
            }

            current.Append(segment);
            var imagePath = current.ToString();
            if (!created.Add(imagePath))
            {
                continue;
            }

            try
            {
                root.AddDirectory(imagePath);
            }
            catch (COMException ex) when ((uint)ex.HResult == 0x800700B7 || (uint)ex.HResult == 0x80070050)
            {
                // 目录已经存在（多个源合并到同一路径时可能出现）。
            }
        }
    }

    private static string NormalizeLabel(string label)
    {
        var value = string.IsNullOrWhiteSpace(label) ? "DEEPSEEKCHAN" : label.Trim();
        return value.Length <= 32 ? value : value[..32];
    }

    private static void CopyStream(IStream stream, Stream output, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024 * 1024];
        var read = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Read(buffer, buffer.Length, read);
                var count = Marshal.ReadInt32(read);
                if (count <= 0)
                {
                    break;
                }

                output.Write(buffer, 0, count);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(read);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    private sealed class NativeFileStream : IDisposable
    {
        private NativeFileStream(IStream stream) { Stream = stream; }
        public IStream Stream { get; }

        public static NativeFileStream OpenRead(string path)
        {
            var hr = SHCreateStreamOnFileEx(path, StgmRead | StgmShareDenyWrite, FileAttributeNormal, false, IntPtr.Zero, out var stream);
            if (hr != 0)
            {
                Marshal.ThrowExceptionForHR((int)hr);
            }

            return new NativeFileStream(stream);
        }

        public void Dispose()
        {
            if (Marshal.IsComObject(Stream))
            {
                Marshal.FinalReleaseComObject(Stream);
            }
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern uint SHCreateStreamOnFileEx(
        string pszFile,
        uint grfMode,
        uint dwAttributes,
        bool fCreate,
        IntPtr pstmTemplate,
        out IStream ppstm);
}
