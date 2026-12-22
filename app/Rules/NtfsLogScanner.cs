using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Rules;

/// <summary>A file or an entire log/logs directory selected by the legacy log-cleanup contract.</summary>
public sealed record LogCleanupTarget(string Path, bool IsDirectory, long Bytes, int Files);

/// <summary>
/// Enumerates the NTFS master file table with FSCTL_ENUM_USN_DATA instead of walking directories.
/// Paths are rebuilt from parent references, then filtered with the same coverage rules as before.
/// This is a filesystem query (not Windows Search, Everything, or an index database).
/// </summary>
public static class NtfsLogScanner
{
    private const uint FsctlEnumUsnData = 0x000900b3;
    private const uint GenericRead = 0x80000000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint ShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const ulong FileReferenceMask = 0x0000ffffffffffffUL;
    private const int ErrorHandleEof = 38;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorFileNotFound = 2;
    private const int MaxDirectoryDepth = 1024;

    public static IReadOnlyList<LogCleanupTarget> FindTargets(CancellationToken cancellationToken = default)
    {
        var windows = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var root = Path.GetPathRoot(windows);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("无法确定系统盘根目录。");

        var entries = ReadMftRecords(root, cancellationToken);
        return BuildTargets(entries, root, windows, cancellationToken);
    }

    private static IReadOnlyList<LogCleanupTarget> BuildTargets(
        IReadOnlyList<UsnRecord> records,
        string root,
        string windows,
        CancellationToken cancellationToken)
    {
        var byFrn = new Dictionary<ulong, UsnRecord>(records.Count);
        foreach (var record in records)
            byFrn[record.FileReferenceNumber] = record;

        var skippedDirectories = BuildSkippedDirectories(root, windows);
        var directoryCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((record.Attributes & FileAttributeReparsePoint) != 0 || string.IsNullOrEmpty(record.Name))
                continue;

            var isDirectory = (record.Attributes & FileAttributeDirectory) != 0;
            if (isDirectory)
            {
                if (!IsLogDirectoryName(record.Name))
                    continue;
            }
            else if (!record.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = ResolvePath(record, byFrn, root, cancellationToken);
            if (path is null || IsSkipped(path, skippedDirectories))
                continue;

            if (isDirectory)
                directoryCandidates.Add(path);
            else if (!IsCoveredLogFile(path, windows, root))
                fileCandidates.Add(path);
        }

        // The old walk consumed a log/logs directory as a whole and never descended into it.
        // Therefore only the highest matching directory contributes a directory target, and
        // log files inside any matched directory are already covered by that directory.
        fileCandidates.RemoveWhere(file => IsInsideLogDirectory(file, directoryCandidates, root));
        var topDirectories = new List<string>();
        foreach (var candidate in directoryCandidates)
        {
            var nested = false;
            var parent = Path.GetDirectoryName(candidate);
            while (!string.IsNullOrEmpty(parent) && parent.Length > root.Length)
            {
                if (directoryCandidates.Contains(parent))
                {
                    nested = true;
                    break;
                }
                parent = Path.GetDirectoryName(parent);
            }

            if (!nested)
                topDirectories.Add(candidate);
        }

        topDirectories.Sort(StringComparer.OrdinalIgnoreCase);
        var targets = new List<LogCleanupTarget>(topDirectories.Count + fileCandidates.Count);
        foreach (var directory in topDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extended = ToExtendedPath(directory);
            if (!Directory.Exists(extended))
                continue;

            var (bytes, files) = MeasureDirectory(extended, cancellationToken);
            targets.Add(new LogCleanupTarget(directory, true, bytes, files));
        }

        foreach (var file in fileCandidates.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extended = ToExtendedPath(file);
            try
            {
                var attributes = File.GetAttributes(extended);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    continue;
                targets.Add(new LogCleanupTarget(file, false, new FileInfo(extended).Length, 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The entry may have disappeared since the MFT snapshot, or be unreadable.
            }
        }

        return targets;
    }

    private static bool IsInsideLogDirectory(string file, HashSet<string> directories, string root)
    {
        var parent = Path.GetDirectoryName(file);
        while (!string.IsNullOrEmpty(parent) && parent.Length > root.Length)
        {
            if (directories.Contains(parent))
                return true;
            parent = Path.GetDirectoryName(parent);
        }
        return false;
    }

    private static bool IsLogDirectoryName(string name) =>
        string.Equals(name, "log", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "logs", StringComparison.OrdinalIgnoreCase);

    private static string? ResolvePath(
        UsnRecord record,
        Dictionary<ulong, UsnRecord> byFrn,
        string root,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>();
        var current = record;
        var rootReached = false;
        for (var depth = 0; depth < MaxDirectoryDepth; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((current.FileReferenceNumber & FileReferenceMask) == 5)
            {
                rootReached = true;
                break;
            }
            if ((current.Attributes & FileAttributeReparsePoint) != 0)
                return null;

            parts.Add(current.Name);
            // FSCTL_ENUM_USN_DATA 通常不返回根目录自身的记录。父引用低48位为5时
            // 已经可以确定到达卷根，不能把“字典里没有根记录”误判为断链。
            // 父引用的高16位是序列号，可能已经变化，因此这里只比较文件记录号。
            if ((current.ParentFileReferenceNumber & FileReferenceMask) == 5)
            {
                rootReached = true;
                break;
            }
            if (!byFrn.TryGetValue(current.ParentFileReferenceNumber, out var parent))
                return null;
            if (parent.FileReferenceNumber == current.FileReferenceNumber)
                return null;
            current = parent;
        }

        if (parts.Count == 0 || parts.Count >= MaxDirectoryDepth || !rootReached)
            return null;

        parts.Reverse();
        return root + string.Join('\\', parts);
    }

    private static HashSet<string> BuildSkippedDirectories(string root, string windows)
    {
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddSkip(string path)
        {
            var full = Path.GetFullPath(path);
            skipped.Add(full.EndsWith('\\') ? full : full + "\\");
        }

        foreach (var relative in new[]
        {
            "WinSxS", "Installer", "SoftwareDistribution", "LiveKernelReports", "Logs", "Panther",
            @"Performance\WinSAT", @"System32\winevt", @"System32\WDI\LogFiles", @"System32\LogFiles",
            "debug", "CbsTemp", @"System32\DriverStore", @"SysWOW64\DriverStore"
        })
            AddSkip(Path.Combine(windows, relative));

        var programData = Path.Combine(root, "ProgramData");
        foreach (var relative in new[]
        {
            @"USOShared\Logs", @"USOPrivate\UpdateStore", @"Microsoft\Windows\WER",
            @"Microsoft\Windows Defender", @"Microsoft\Microsoft Antimalware", @"Microsoft\ClickToRun"
        })
            AddSkip(Path.Combine(programData, relative));

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            AddSkip(Path.Combine(programFiles, "WindowsApps"));

        AddSkip(Path.Combine(root, "$Recycle.Bin"));
        AddSkip(Path.Combine(root, "System Volume Information"));

        var users = Path.Combine(root, "Users");
        try
        {
            foreach (var user in Directory.EnumerateDirectories(users))
            {
                foreach (var relative in new[]
                {
                    @"AppData\Local\Microsoft\Windows\WER",
                    @"AppData\Local\Microsoft\VisualStudio\SettingsLogs",
                    @"AppData\Local\DBG", @"AppData\Local\MigWiz"
                })
                    AddSkip(Path.Combine(user, relative));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return skipped;
    }

    private static bool IsSkipped(string path, HashSet<string> skippedDirectories)
    {
        var withSlash = path.EndsWith('\\') ? path : path + "\\";
        foreach (var prefix in skippedDirectories)
            if (withSlash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // This predicate is kept byte-for-byte in meaning from the original walker.
    private static bool IsCoveredLogFile(string path, string windows, string root)
    {
        var parent = (Path.GetDirectoryName(path) ?? "").ToLowerInvariant();
        if (string.Equals(parent, windows.TrimEnd('\\').ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            return true;
        var lower = path.ToLowerInvariant();
        if (parent.StartsWith(Path.Combine(root, "Users").TrimEnd('\\').ToLowerInvariant() + "\\", StringComparison.Ordinal)
            && (parent.EndsWith("\\appdata\\local\\microsoft\\windows", StringComparison.Ordinal)
                || parent.EndsWith("\\appdata\\roaming\\microsoft\\windows", StringComparison.Ordinal)))
            return true;
        if (lower.Contains("\\appdata\\local\\microsoft\\clr_", StringComparison.Ordinal))
            return true;
        if (lower.Contains("\\appdata\\local\\packages\\", StringComparison.Ordinal)
            && (lower.Contains("\\ac\\microsoft\\clr_", StringComparison.Ordinal)
                || lower.Contains("\\ac\\#!\\microsoft\\clr_", StringComparison.Ordinal)))
            return true;
        return false;
    }

    private static (long Bytes, int Files) MeasureDirectory(string path, CancellationToken cancellationToken)
    {
        long bytes = 0;
        var files = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                    else
                    {
                        bytes += new FileInfo(entry).Length;
                        files++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return (bytes, files);
    }

    internal static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    private static List<UsnRecord> ReadMftRecords(string root, CancellationToken cancellationToken)
    {
        var volumePath = @"\\.\" + root.TrimEnd('\\');
        using var volume = CreateFileW(volumePath, GenericRead, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (volume.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 NTFS 系统卷以枚举主文件表。");

        var records = new List<UsnRecord>(1_000_000);
        var buffer = new byte[1024 * 1024];
        ulong nextFileReference = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = new MftEnumData { StartFileReferenceNumber = nextFileReference, LowUsn = 0, HighUsn = long.MaxValue };
            var inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
            var outputPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            uint returned;
            bool ok;
            try
            {
                ok = DeviceIoControl(volume, FsctlEnumUsnData, inputPin.AddrOfPinnedObject(),
                    (uint)Marshal.SizeOf<MftEnumData>(), outputPin.AddrOfPinnedObject(), (uint)buffer.Length, out returned, IntPtr.Zero);
            }
            finally
            {
                inputPin.Free();
                outputPin.Free();
            }

            if (!ok)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is ErrorHandleEof or ErrorNoMoreFiles)
                    break;
                if (error == ErrorFileNotFound)
                    throw new IOException("系统卷不支持 FSCTL_ENUM_USN_DATA 或 USN 更改日志不可用。", new Win32Exception(error));
                throw new Win32Exception(error, "枚举 NTFS 主文件表失败。");
            }
            if (returned < sizeof(ulong))
                break;
            var next = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(0, sizeof(ulong)));
            var offset = sizeof(ulong);
            while (offset + 4 <= returned)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4));
                if (length < 60 || offset + length > returned)
                    break;
                var major = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 4, 2));
                if (major is 2 or 3)
                {
                    var frn = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 8, 8));
                    var parent = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + (major == 2 ? 16 : 24), 8));
                    var attributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + (major == 2 ? 52 : 68), 4));
                    var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + (major == 2 ? 56 : 72), 2));
                    var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + (major == 2 ? 58 : 74), 2));
                    if (nameLength > 0 && nameOffset + nameLength <= length && (nameLength & 1) == 0)
                    {
                        var name = Encoding.Unicode.GetString(buffer, offset + nameOffset, nameLength);
                        records.Add(new UsnRecord(frn, parent, attributes, name));
                    }
                }
                offset += length;
            }

            if (next <= nextFileReference)
                break;
            nextFileReference = next;
        }
        return records;
    }

    private readonly record struct UsnRecord(ulong FileReferenceNumber, ulong ParentFileReferenceNumber, uint Attributes, string Name);

    [StructLayout(LayoutKind.Sequential)]
    private struct MftEnumData
    {
        public ulong StartFileReferenceNumber;
        public long LowUsn;
        public long HighUsn;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer,
        uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
