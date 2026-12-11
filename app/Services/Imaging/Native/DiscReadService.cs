using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Imaging.Native;

/// <summary>
/// 通过 SCSI 直通读取光盘上的 2048 字节数据扇区。IMAPI2 只负责写入/擦除，
/// 读取与校验使用 SPTI（IOCTL_SCSI_PASS_THROUGH_DIRECT + READ(10)）。
/// </summary>
public static class DiscReadService
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const uint IoctlScsiPassThroughDirect = 0x4D014;
    private const uint IoctlCdromReadToc = 0x24000;
    private const int SectorSize = 2048;
    private const int BatchSectors = 32;

    public static Task ReadToIsoAsync(string volumePath, string outputPath, IProgress<string>? progress, CancellationToken cancellationToken)
        => Task.Run(() => ReadToIsoCore(volumePath, outputPath, progress, cancellationToken), cancellationToken);

    public static Task VerifyAsync(string volumePath, string imagePath, IProgress<string>? progress, CancellationToken cancellationToken)
        => Task.Run(() => VerifyCore(volumePath, imagePath, progress, cancellationToken), cancellationToken);

    private static void ReadToIsoCore(string volumePath, string outputPath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        using var handle = OpenVolume(volumePath);
        var totalSectors = GetTotalSectors(handle);
        if (totalSectors <= 0)
        {
            throw new NativeImagingException("L.Imaging.Error.NoMedia");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
        var data = Marshal.AllocHGlobal(BatchSectors * SectorSize);
        try
        {
            var lba = 0;
            while (lba < totalSectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(BatchSectors, totalSectors - lba);
                var bytes = ReadSectors(handle, lba, count, data);
                if (bytes != count * SectorSize)
                {
                    throw new NativeImagingException("L.Imaging.Error.VerifyShortRead");
                }

                var managed = new byte[bytes];
                Marshal.Copy(data, managed, 0, bytes);
                output.Write(managed, 0, managed.Length);
                lba += count;
                progress?.Report(lba + "/" + totalSectors);
            }
        }
        catch (NativeImagingException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new NativeImagingException("L.Imaging.Error.Read", ex.Message);
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }

        output.Flush(true);
    }

    private static void VerifyCore(string volumePath, string imagePath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        using var handle = OpenVolume(volumePath);
        var totalSectors = GetTotalSectors(handle);
        if (totalSectors <= 0)
        {
            throw new NativeImagingException("L.Imaging.Error.NoMedia");
        }

        using var image = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        if (image.Length < (long)totalSectors * SectorSize)
        {
            throw new NativeImagingException("L.Imaging.Error.VerifyLength");
        }

        var data = Marshal.AllocHGlobal(BatchSectors * SectorSize);
        var expected = new byte[BatchSectors * SectorSize];
        try
        {
            var lba = 0;
            while (lba < totalSectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(BatchSectors, totalSectors - lba);
                var bytes = ReadSectors(handle, lba, count, data);
                var wanted = count * SectorSize;
                if (bytes != wanted)
                {
                    throw new NativeImagingException("L.Imaging.Error.VerifyShortRead");
                }

                image.ReadExactly(expected, 0, wanted);
                var actual = new byte[bytes];
                Marshal.Copy(data, actual, 0, bytes);
                if (!actual.AsSpan(0, wanted).SequenceEqual(expected.AsSpan(0, wanted)))
                {
                    throw new NativeImagingException("L.Imaging.Error.VerifyMismatch", "LBA " + lba);
                }

                lba += count;
                progress?.Report(lba + "/" + totalSectors);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    private static SafeFileHandle OpenVolume(string volumePath)
    {
        var root = volumePath.TrimEnd('\\', '/');
        if (root.Length == 2 && root[1] == ':')
        {
            root = "\\\\.\\" + root;
        }

        var handle = CreateFile(root, GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileAttributeNormal, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new NativeImagingException("L.Imaging.Error.OpenDevice", new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        return handle;
    }

    private static int GetTotalSectors(SafeFileHandle handle)
    {
        var toc = new CDROM_TOC
        {
            Length = new byte[2],
            TrackData = CreateTrackTable(),
        };
        var size = Marshal.SizeOf<CDROM_TOC>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(toc, buffer, false);
            if (!DeviceIoControl(handle, IoctlCdromReadToc, IntPtr.Zero, 0, buffer, (uint)size, out _, IntPtr.Zero))
            {
                throw new NativeImagingException("L.Imaging.Error.ReadToc", new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            toc = Marshal.PtrToStructure<CDROM_TOC>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        var last = Math.Clamp((int)toc.LastTrack, 0, toc.TrackData.Length - 1);
        var leadOut = ReadAddress(toc.TrackData[last].Address);
        if (leadOut <= 0 && last > 0)
        {
            leadOut = ReadAddress(toc.TrackData[last - 1].Address);
        }

        return leadOut;
    }

    private static int ReadSectors(SafeFileHandle handle, int lba, int count, IntPtr dataBuffer)
    {
        var bytes = count * SectorSize;
        var spt = new SCSI_PASS_THROUGH_DIRECT
        {
            Length = (ushort)Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>(),
            CdbLength = 10,
            SenseInfoLength = 0,
            DataIn = 1,
            DataTransferLength = (uint)bytes,
            TimeOutValue = 60,
            DataBuffer = dataBuffer,
            SenseInfoOffset = 0,
            Cdb = new byte[16],
        };

        spt.Cdb[0] = 0x28;
        spt.Cdb[2] = (byte)(lba >> 16);
        spt.Cdb[3] = (byte)(lba >> 8);
        spt.Cdb[4] = (byte)lba;
        spt.Cdb[7] = (byte)(count >> 8);
        spt.Cdb[8] = (byte)count;

        var structSize = (uint)Marshal.SizeOf<SCSI_PASS_THROUGH_DIRECT>();
        if (!DeviceIoControl(handle, IoctlScsiPassThroughDirect, ref spt, structSize, ref spt, structSize, out _, IntPtr.Zero))
        {
            throw new NativeImagingException("L.Imaging.Error.ReadSector", new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        if (spt.ScsiStatus != 0)
        {
            throw new NativeImagingException("L.Imaging.Error.ScsiStatus", "0x" + spt.ScsiStatus.ToString("X2"));
        }

        return (int)spt.DataTransferLength;
    }

    private static int ReadAddress(byte[] address)
    {
        if (address is null || address.Length < 4)
        {
            return 0;
        }

        return (address[0] << 24) | (address[1] << 16) | (address[2] << 8) | address[3];
    }

    private static CDROM_TOC_TRACK[] CreateTrackTable()
    {
        var tracks = new CDROM_TOC_TRACK[100];
        for (var i = 0; i < tracks.Length; i++)
        {
            tracks[i].Address = new byte[4];
        }

        return tracks;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CDROM_TOC
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public byte[] Length;
        public byte FirstTrack;
        public byte LastTrack;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)]
        public CDROM_TOC_TRACK[] TrackData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CDROM_TOC_TRACK
    {
        public byte Control;
        public byte Adr;
        public byte TrackNumber;
        public byte Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public byte[] Address;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SCSI_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public IntPtr DataBuffer;
        public uint SenseInfoOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Cdb;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        ref SCSI_PASS_THROUGH_DIRECT inBuffer,
        uint inBufferSize,
        ref SCSI_PASS_THROUGH_DIRECT outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);
}