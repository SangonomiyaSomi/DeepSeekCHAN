using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Defrag.Engine;

/// <summary>NTFS 卷级访问：引导扇区、$MFT 读取、位图与搬簇 FSCTL 封装。</summary>
internal static class NtfsVolumeAccess
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;

    private const uint FsctlAllowExtendedDasdIo = 0x00090083;
    private const uint FsctlGetVolumeBitmap = 0x0009006F;
    private const uint FsctlGetRetrievalPointers = 0x00090073;
    private const uint FsctlMoveFile = 0x00090074;

    private const int ErrorMoreData = 234;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    public static SafeFileHandle OpenVolume(char driveLetter, bool write)
    {
        var path = "\\\\.\\" + driveLetter + ":";
        var handle = CreateFileW(path, write ? GenericRead | GenericWrite : GenericRead, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("无法打开卷 " + driveLetter + ":（错误码 " + Marshal.GetLastWin32Error() + "）；整理需要管理员权限。");
        // 允许访问分区末尾之后的扇区，$MFT/$Bitmap 等系统文件的最后一段常位于该区域。
        DeviceIoControl(handle, FsctlAllowExtendedDasdIo, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        return handle;
    }

    public static int LastOpenError { get; private set; }

    public static SafeFileHandle OpenFile(string path)
    {
        // 搬簇要求目标文件句柄可读写；共享全部以便与系统/其他进程共存，被占用时由 CreateFileW 失败自然跳过。
        var handle = CreateFileW(path, GenericRead | GenericWrite, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagSequentialScan, IntPtr.Zero);
        LastOpenError = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }

    public sealed record BootInfo(
        int BytesPerSector,
        int SectorsPerCluster,
        long TotalSectors,
        long MftLcn,
        int ClustersPerFileRecord,
        int FileRecordSize,
        bool IsNtfs)
    {
        public int ClusterSize => BytesPerSector * SectorsPerCluster;
        public long TotalClusters => TotalSectors / SectorsPerCluster;
    }

    public static BootInfo ReadBoot(SafeFileHandle volume)
    {
        var buffer = new byte[512];
        ReadExactly(volume, 0, buffer, 0, buffer.Length);
        var isNtfs = buffer[3] == (byte)'N' && buffer[4] == (byte)'T' && buffer[5] == (byte)'F' && buffer[6] == (byte)'S';
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(0x0B));
        var sectorsPerCluster = buffer[0x0D];
        var totalSectors = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0x28));
        var mftLcn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0x30));
        var clustersPerRecord = (sbyte)buffer[0x40];
        var recordSize = clustersPerRecord < 0 ? 1 << -clustersPerRecord : clustersPerRecord * bytesPerSector * sectorsPerCluster;
        return new BootInfo(bytesPerSector, sectorsPerCluster == 0 ? 8 : sectorsPerCluster, totalSectors, mftLcn, clustersPerRecord, recordSize, isNtfs);
    }

    public static void ReadExactly(SafeFileHandle handle, long offset, byte[] buffer, int index, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = RandomAccess.Read(handle, buffer.AsSpan(index + total, count - total), offset + total);
            if (read <= 0) throw new IOException("卷读取不足：偏移 " + (offset + total) + "，期望 " + count + " 字节。");
            total += read;
        }
    }

    public sealed record VolumeBitmap(long StartingLcn, long TotalClusters, byte[] Bits)
    {
        public bool IsAllocated(long lcn)
        {
            var relative = lcn - StartingLcn;
            if (relative < 0 || relative >= TotalClusters) return true;
            var index = (int)(relative >> 3);
            if (index >= Bits.Length) return true;
            return (Bits[index] & (1 << (int)(relative & 7))) != 0;
        }
    }

    public static VolumeBitmap ReadBitmap(SafeFileHandle volume, BootInfo boot)
    {
        // FSCTL_GET_VOLUME_BITMAP 需要 STARTING_LCN_INPUT_BUFFER：不传输入会得到 ERROR_INVALID_PARAMETER(87)。
        var neededBytes = (boot.TotalClusters + 7) / 8;
        var size = (int)Math.Min(Math.Max(neededBytes + 16, 1 << 16), 1 << 26);
        var input = new byte[8];
        var pinnedInput = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!DeviceIoControl(volume, FsctlGetVolumeBitmap, pinnedInput.AddrOfPinnedObject(), 8, buffer, size, out var returned, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorMoreData && size < (1 << 26))
                    {
                        size = Math.Min(size * 2, 1 << 26);
                        continue;
                    }
                    throw new IOException("读取卷位图失败（错误码 " + error + "）。");
                }

                var startingLcn = Marshal.ReadInt64(buffer, 0);
                var bitmapSize = Marshal.ReadInt64(buffer, 8);
                var bytes = new byte[Math.Max(0, returned - 16)];
                Marshal.Copy(buffer + 16, bytes, 0, bytes.Length);
                var needed = (int)Math.Min(bytes.Length, (boot.TotalClusters + 7) / 8);
                if (needed != bytes.Length) Array.Resize(ref bytes, needed);
                if (bitmapSize > 0 && bitmapSize < (boot.TotalClusters + 7) / 8)
                    Array.Resize(ref bytes, Math.Max(0, (int)Math.Min(bytes.Length, bitmapSize)));
                return new VolumeBitmap(startingLcn, boot.TotalClusters, bytes);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        }
        finally
        {
            pinnedInput.Free();
        }
    }

    public sealed record Run(long StartVcn, long Lcn, long Clusters)
    {
        public bool IsSparse => Lcn < 0;
    }

    public static List<Run> ReadRetrievalPointers(SafeFileHandle file)
    {
        var runs = new List<Run>();
        // STARTING_VCN_INPUT_BUFFER 必须传，否则同样得到 ERROR_INVALID_PARAMETER。
        var input = new byte[8];
        var pinnedInput = GCHandle.Alloc(input, GCHandleType.Pinned);
        var size = 1 << 14;
        try
        {
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var ok = DeviceIoControl(file, FsctlGetRetrievalPointers, pinnedInput.AddrOfPinnedObject(), 8, buffer, size, out var returned, IntPtr.Zero);
                if (!ok)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorMoreData)
                    {
                        size *= 2;
                        if (size > (1 << 26)) throw new IOException("文件运行表过大。");
                        continue;
                    }
                    throw new IOException("读取文件运行表失败（错误码 " + error + "）。");
                }

                // RETRIEVAL_POINTERS_BUFFER：ExtentCount(DWORD,0)、StartingVcn(long,8)，之后每项 { NextVcn, Lcn } 从偏移 16 开始。
                var extentCount = Marshal.ReadInt32(buffer, 0);
                if (extentCount < 0 || 16 + extentCount * 16 > returned) throw new IOException("文件运行表长度异常。");
                var vcn = Marshal.ReadInt64(buffer, 8);
                for (var i = 0; i < extentCount; i++)
                {
                    var nextVcn = Marshal.ReadInt64(buffer, 16 + i * 16);
                    var lcn = Marshal.ReadInt64(buffer, 24 + i * 16);
                    if (nextVcn > vcn) runs.Add(new Run(vcn, lcn, nextVcn - vcn));
                    vcn = nextVcn;
                }
                return runs;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        }
        finally
        {
            pinnedInput.Free();
        }
    }

    /// <summary>把一个 VCN 区间搬到目标 LCN；返回 Win32 错误码，0 表示成功。</summary>
    public static int MoveFile(SafeFileHandle volume, SafeFileHandle file, long startVcn, long startLcn, int clusters)
    {
        var input = new byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(0), (long)file.DangerousGetHandle());
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8), startVcn);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), startLcn);
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(24), clusters);
        var pinned = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            if (DeviceIoControl(volume, FsctlMoveFile, pinned.AddrOfPinnedObject(), input.Length, IntPtr.Zero, 0, out _, IntPtr.Zero)) return 0;
            return Marshal.GetLastWin32Error();
        }
        finally
        {
            pinned.Free();
        }
    }
}
