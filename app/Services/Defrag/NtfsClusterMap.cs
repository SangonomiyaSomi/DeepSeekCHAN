using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Defrag;

/// <summary>
/// 直接读取 NTFS 卷结构（引导扇区、$MFT、$Bitmap），把卷上每个簇归入语义类别，
/// 再按固定网格汇总成簇图。只读，不写卷。
/// </summary>
internal static class NtfsClusterMapBuilder
{
    public const int BlockColumns = 180;
    public const int BlockRows = 110;

    private const uint GenericRead = 0x80000000;
    private const uint ShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint FsctlGetVolumeBitmap = 0x0009006F;
    private const int BitmapBufferBytes = 64 * 1024 * 1024;

    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrIndexAllocation = 0xA0;
    private const uint AttrEnd = 0xFFFFFFFF;

    private const int KindCount = 8;

    private readonly record struct Run(long StartVcn, long Lcn, long Clusters, bool Sparse)
    {
        public long EndVcn => StartVcn + Clusters;
    }

    /// <summary>最近一次解析的诊断信息（写日志用，便于定位 NTFS 结构问题）。</summary>
    public static string? LastDiagnostics { get; private set; }

    public static ClusterMapInfo Build(string drive, IProgress<DefragProgress>? progress, CancellationToken cancellationToken)
    {
        LastDiagnostics = null;
        var letter = drive.TrimEnd(':', '\\') + ":";
        using var handle = CreateFileW(@"\\.\" + letter, GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法打开卷（错误 " + Marshal.GetLastWin32Error() + "）。");

        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.MapBoot"), true));
        var boot = new byte[512];
        ReadExactly(handle, boot, 0, boot.Length, 0);
        if (boot[3] != (byte)'N' || boot[4] != (byte)'T' || boot[5] != (byte)'F' || boot[6] != (byte)'S')
            throw new NotSupportedException("该卷不是 NTFS 卷。");

        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(0x0B));
        var sectorsPerCluster = boot[0x0D];
        var totalSectors = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x28));
        var mftLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x30));
        var clustersPerRecord = (sbyte)boot[0x40];

        if (bytesPerSector is < 512 or > 4096 || (bytesPerSector & (bytesPerSector - 1)) != 0) throw new NotSupportedException("引导扇区扇区大小无效。");
        if (sectorsPerCluster is 0 or > 128 || (sectorsPerCluster & (sectorsPerCluster - 1)) != 0) throw new NotSupportedException("引导扇区簇大小无效。");
        if (totalSectors <= 0 || mftLcn < 0) throw new NotSupportedException("引导扇区卷大小无效。");

        var clusterSize = bytesPerSector * sectorsPerCluster;
        var recordSize = clustersPerRecord > 0 ? clustersPerRecord * clusterSize : 1 << -clustersPerRecord;
        if (recordSize is < 512 or > 65536 || (recordSize & (recordSize - 1)) != 0) throw new NotSupportedException("MFT 记录大小无效。");

        var totalClusters = totalSectors / sectorsPerCluster;
        if (totalClusters <= 0) throw new NotSupportedException("卷簇数无效。");

        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.MapMft"), true));
        var mftRecord = new byte[recordSize];
        ReadExactly(handle, mftRecord, 0, recordSize, mftLcn * clusterSize);
        if (!ApplyFixup(mftRecord, bytesPerSector)) throw new InvalidDataException("$MFT 记录修复失败。");
        var (mftRuns, mftDataSize) = ReadMftData(mftRecord);
        if (mftRuns.Count == 0 || mftDataSize <= 0) throw new InvalidDataException("$MFT 数据运行表为空。");

        var blockCount = BlockColumns * BlockRows;
        var clustersPerBlock = Math.Max(1L, (totalClusters + blockCount - 1) / blockCount);
        var counts = new int[blockCount * KindCount];
        var recordCount = mftDataSize / recordSize;
        if (recordCount <= 0) throw new InvalidDataException("$MFT 记录数为零。");

        var batchSize = Math.Clamp((int)(65536L / recordSize), 1, 256);
        var buffer = new byte[batchSize * recordSize];
        var reader = new MftReader(mftRuns, clusterSize);
        var stats = new ParseStats();

        for (long first = 0; first < recordCount; first += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(batchSize, recordCount - first);
            reader.Read(handle, first * recordSize, buffer, 0, count * recordSize);
            for (var i = 0; i < count; i++)
            {
                var record = buffer.AsSpan(i * recordSize, recordSize);
                ProcessRecord(record, first + i, bytesPerSector, counts, clustersPerBlock, blockCount, totalClusters, stats);
            }
            if (((first / batchSize) & 0x3F) == 0)
            {
                var percent = 80.0 * (first + count) / recordCount;
                progress?.Report(new DefragProgress(string.Format(Loc.Get("L.Defrag.MapMftProgress"), percent, first + count), false, percent));
            }
        }

        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.MapBitmap"), true));
        var bitmap = ReadVolumeBitmap(handle, totalClusters, out var bitmapBits);
        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.MapBuild"), true));

        var blocks = new List<ClusterBlockInfo>(blockCount);
        var hasBitmap = bitmap is not null;
        long allocatedClusters = 0;
        long fragmentedClusters = 0;
        long markedTotal = 0;
        for (var block = 0; block < blockCount; block++)
        {
            long start = block * clustersPerBlock;
            long end = Math.Min(totalClusters, start + clustersPerBlock);
            var size = (int)Math.Max(0, end - start);
            var allocated = 0;
            if (hasBitmap)
            {
                var bitmapLength = bitmapBits >> 3;
                for (var c = start; c < end; c++)
                {
                    var index = c >> 3;
                    if (index >= bitmapLength) break;
                    if ((bitmap![index] & (1 << (int)(c & 7))) != 0) allocated++;
                }
            }
            var baseIndex = block * KindCount;
            var marked = 0;
            for (var k = 1; k < KindCount; k++) marked += counts[baseIndex + k];
            markedTotal += marked;
            // 位图不可用时只能以 $MFT 记录推断占用数，避免整图变成空闲色。
            if (!hasBitmap) allocated = Math.Min(marked, size);
            allocatedClusters += allocated;
            if (marked > allocated)
            {
                // 属性列表/重复记录可能导致重复计数：按比例压缩，保证不超过实际占用。
                for (var k = 1; k < KindCount; k++)
                {
                    if (counts[baseIndex + k] == 0) continue;
                    counts[baseIndex + k] = (int)((long)counts[baseIndex + k] * allocated / marked);
                }
                marked = 0;
                for (var k = 1; k < KindCount; k++) marked += counts[baseIndex + k];
            }
            // 未归属到任何 $MFT 记录的已用簇（命名流、安全描述符等）记入已分配，不能覆盖单段文件已计入的数量。
            counts[baseIndex + (int)ClusterKind.Allocated] += (int)Math.Max(0, allocated - marked);
            counts[baseIndex + (int)ClusterKind.Free] = Math.Max(0, size - allocated);
            var kind = PickDominantKind(counts.AsSpan(baseIndex, KindCount));
            fragmentedClusters += counts[baseIndex + (int)ClusterKind.Fragmented];
            blocks.Add(new ClusterBlockInfo(kind, allocated > 0, allocated > 0 && allocated < size));
        }

        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.MapDone"), false, 100));
        LastDiagnostics = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "bps={0} spc={1} cluster={2} record={3} totalClusters={4} mftRuns={5} mftBytes={6} records={7} files={8} dirs={9} fixupFail={10} frag={11} compressed={12} marked={13} bitmap={14} allocated={15}",
            bytesPerSector, sectorsPerCluster, clusterSize, recordSize, totalClusters, mftRuns.Count, mftDataSize,
            stats.Records, stats.Files, stats.Directories, stats.FixupFailures, stats.Fragmented, stats.Compressed,
            markedTotal, hasBitmap, allocatedClusters)
            + " knd=" + string.Join('/', stats.KindClusters);
        return new ClusterMapInfo(BlockColumns, BlockRows, clusterSize, totalClusters, allocatedClusters, fragmentedClusters, blocks, true);
    }

    /// <summary>管理员权限或 NTFS 解析不可用时，只按 $Bitmap 画出分配/空闲/混合三类。</summary>
    public static ClusterMapInfo? BuildBitmapOnly(string drive, out string? error)
    {
        error = null;
        var root = drive.TrimEnd(':', '\\') + ":\\";
        if (!GetDiskFreeSpaceW(root, out var sectorsPerCluster, out var bytesPerSector, out _, out var totalClusters))
        {
            error = "GetDiskFreeSpace 失败：" + Marshal.GetLastWin32Error();
            return null;
        }
        if (totalClusters == 0) { error = "卷簇数为零。"; return null; }
        var clusterSize = (long)sectorsPerCluster * bytesPerSector;
        var total = (long)totalClusters;
        var columns = BlockColumns;
        var rows = BlockRows;
        var blockCount = columns * rows;
        var clustersPerBlock = Math.Max(1L, (total + blockCount - 1) / blockCount);
        var letter = drive.TrimEnd(':', '\\') + ":";
        using var handle = CreateFileW(@"\\.\" + letter, GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) { error = "CreateFile 失败：" + Marshal.GetLastWin32Error(); return null; }
        var bitmap = ReadVolumeBitmap(handle, total, out _);
        if (bitmap is null) { error = "读取卷位图失败。"; return null; }
        var blocks = new List<ClusterBlockInfo>(blockCount);
        long allocated = 0;
        for (var block = 0; block < blockCount; block++)
        {
            long start = block * clustersPerBlock;
            long end = Math.Min(total, start + clustersPerBlock);
            long used = 0;
            for (var c = start; c < end; c++)
            {
                var index = c >> 3;
                if (index >= bitmap.Length) break;
                if ((bitmap[index] & (1 << (int)(c & 7))) != 0) used++;
            }
            allocated += used;
            var mixed = used > 0 && used < Math.Max(1, end - start);
            blocks.Add(new ClusterBlockInfo(ClusterKind.Allocated, used > 0, mixed));
        }
        return new ClusterMapInfo(columns, rows, clusterSize, total, allocated, 0, blocks, false);
    }

    /// <summary>
    /// 整理过程中的实时视图：只按当前位图画出“已分配/空闲/混合”，不做 $MFT 解析，几十毫秒即可刷新一次。
    /// </summary>
    public static ClusterMapInfo BuildLiveBitmap(byte[] bits, long totalClusters, long clusterSize)
    {
        var columns = BlockColumns;
        var rows = BlockRows;
        var blockCount = columns * rows;
        var clustersPerBlock = Math.Max(1L, (totalClusters + blockCount - 1) / blockCount);
        var blocks = new List<ClusterBlockInfo>(blockCount);
        var bitmapLength = bits.LongLength << 3;
        long allocatedClusters = 0;
        for (var block = 0; block < blockCount; block++)
        {
            var start = block * clustersPerBlock;
            var end = Math.Min(totalClusters, start + clustersPerBlock);
            var size = Math.Max(0L, end - start);
            long used = 0;
            for (var cluster = start; cluster < end && cluster < bitmapLength; cluster++)
            {
                var index = cluster >> 3;
                if (index >= bits.LongLength) break;
                if ((bits[index] & (1 << (int)(cluster & 7))) != 0) used++;
            }
            allocatedClusters += used;
            var mixed = used > 0 && used < size;
            var kind = used == 0 ? ClusterKind.Free : ClusterKind.Allocated;
            blocks.Add(new ClusterBlockInfo(kind, used > 0, mixed));
        }
        return new ClusterMapInfo(columns, rows, clusterSize, totalClusters, allocatedClusters, 0, blocks, false);
    }

    private static ClusterKind PickDominantKind(ReadOnlySpan<int> counts)
    {
        // 数量占优；平票时按此优先级取舍。
        ReadOnlySpan<ClusterKind> priority = stackalloc ClusterKind[]
        {
            ClusterKind.Mft, ClusterKind.Paging, ClusterKind.Meta, ClusterKind.Compressed,
            ClusterKind.Folder, ClusterKind.Fragmented, ClusterKind.Allocated, ClusterKind.Free,
        };
        var best = ClusterKind.Allocated;
        var bestCount = 0;
        foreach (var kind in priority)
        {
            var value = counts[(int)kind];
            if (value > bestCount) { best = kind; bestCount = value; }
        }
        if (bestCount == 0) return counts[(int)ClusterKind.Free] > 0 ? ClusterKind.Free : ClusterKind.Allocated;
        return best;
    }

    private sealed class ParseStats
    {
        public long Records;
        public long Files;
        public long Directories;
        public long Fragmented;
        public long Compressed;
        public long FixupFailures;
        public readonly long[] KindClusters = new long[KindCount];
    }

    private static void ProcessRecord(
        Span<byte> record,
        long recordNumber,
        int bytesPerSector,
        int[] counts,
        long clustersPerBlock,
        int blockCount,
        long totalClusters,
        ParseStats stats)
    {
        stats.Records++;
        if (record.Length < 64 || record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E') return;
        if (!ApplyFixup(record, bytesPerSector)) { stats.FixupFailures++; return; }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[0x16..]);
        if ((flags & 0x0001) == 0) return;
        var baseReference = BinaryPrimitives.ReadUInt64LittleEndian(record[0x20..]);
        if ((baseReference & 0x0000FFFFFFFFFFFFUL) != 0) return;

        var firstAttribute = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]);
        if (firstAttribute < 0x18 || firstAttribute >= record.Length) return;
        if (usedSize <= firstAttribute || usedSize > record.Length) usedSize = record.Length;

        string? fileName = null;
        var fileNameNamespace = 255;
        var dataFlags = 0;
        var dataRuns = new List<Run>();
        var indexRuns = new List<Run>();

        var offset = (int)firstAttribute;
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
            if (type == AttrEnd) break;
            if (type == 0) break;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 4)..]);
            if (length < 16 || offset + length > (uint)usedSize) break;
            var attribute = record.Slice(offset, (int)length);
            var nonResident = attribute[8] != 0;
            var nameLength = attribute[9];
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute[10..]);
            var attributeFlags = BinaryPrimitives.ReadUInt16LittleEndian(attribute[12..]);

            if (type == AttrFileName && !nonResident && nameLength == 0)
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(attribute[0x10..]);
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x14..]);
                if (valueOffset + valueLength <= attribute.Length && valueLength >= 0x42)
                {
                    var value = attribute.Slice(valueOffset, valueLength);
                    var nameChars = value[0x40];
                    var ns = value[0x41];
                    if (nameChars > 0 && 0x42 + nameChars * 2 <= value.Length)
                    {
                        var name = Encoding.Unicode.GetString(value.Slice(0x42, nameChars * 2));
                        if (ns != 2 && (fileName is null || ns < fileNameNamespace))
                        {
                            fileName = name;
                            fileNameNamespace = ns;
                        }
                    }
                }
            }
            else if (type == AttrData && nameLength == 0)
            {
                if (nonResident)
                {
                    dataFlags |= attributeFlags;
                    dataRuns = ParseRuns(attribute);
                }
                else
                {
                    dataFlags |= attributeFlags;
                }
            }
            else if (type == AttrIndexAllocation && nonResident)
            {
                indexRuns = ParseRuns(attribute);
            }

            offset += (int)length;
        }

        var isDirectory = (flags & 0x0002) != 0;
        if (isDirectory) stats.Directories++; else stats.Files++;

        ClusterKind kind;
        if (recordNumber < 16)
        {
            kind = recordNumber <= 1 ? ClusterKind.Mft : ClusterKind.Meta;
        }
        else if (isDirectory)
        {
            kind = ClusterKind.Folder;
        }
        else if (IsPagingFile(fileName))
        {
            kind = ClusterKind.Paging;
        }
        else if ((dataFlags & 0xC001) != 0)
        {
            kind = ClusterKind.Compressed;
            stats.Compressed++;
        }
        else if (dataRuns.Count > 1)
        {
            kind = ClusterKind.Fragmented;
            stats.Fragmented++;
        }
        else
        {
            kind = ClusterKind.Allocated;
        }

        TrackRuns(dataRuns, kind, stats);
        TrackRuns(indexRuns, ClusterKind.Folder, stats);
        if (dataRuns.Count > 0) AddRuns(dataRuns, kind, counts, clustersPerBlock, blockCount, totalClusters);
        if (indexRuns.Count > 0) AddRuns(indexRuns, ClusterKind.Folder, counts, clustersPerBlock, blockCount, totalClusters);
    }

    private static void TrackRuns(List<Run> runs, ClusterKind kind, ParseStats stats)
    {
        foreach (var run in runs)
        {
            if (run.Sparse || run.Clusters <= 0) continue;
            stats.KindClusters[(int)kind] += run.Clusters;
        }
    }

    private static bool IsPagingFile(string? name) =>
        name is not null &&
        (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase));

    private static void AddRuns(List<Run> runs, ClusterKind kind, int[] counts, long clustersPerBlock, int blockCount, long totalClusters)
    {
        var kindIndex = (int)kind;
        foreach (var run in runs)
        {
            if (run.Sparse || run.Clusters <= 0) continue;
            var start = Math.Max(0, run.Lcn);
            var end = Math.Min(totalClusters, run.Lcn + run.Clusters);
            for (var lcn = start; lcn < end; lcn++)
            {
                var block = (int)Math.Min(blockCount - 1, lcn / clustersPerBlock);
                counts[block * KindCount + kindIndex]++;
            }
        }
    }

    private static (List<Run> Runs, long DataSize) ReadMftData(byte[] record)
    {
        var firstAttribute = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14));
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18));
        if (usedSize <= firstAttribute || usedSize > record.Length) usedSize = record.Length;
        var offset = (int)firstAttribute;
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset));
            if (type == AttrEnd || type == 0) break;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset + 4));
            if (length < 16 || offset + length > (uint)usedSize) break;
            var attribute = record.AsSpan(offset, (int)length);
            if (type == AttrData && attribute[8] != 0 && attribute[9] == 0)
            {
                var dataSize = BinaryPrimitives.ReadInt64LittleEndian(attribute[0x30..]);
                return (ParseRuns(attribute), dataSize);
            }
            offset += (int)length;
        }
        return (new List<Run>(), 0);
    }

    private static List<Run> ParseRuns(ReadOnlySpan<byte> attribute)
    {
        var runs = new List<Run>(4);
        var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x20..]);
        if (runOffset == 0 || runOffset >= attribute.Length) return runs;
        var data = attribute[runOffset..];
        long vcn = 0;
        long lcn = 0;
        var index = 0;
        while (index < data.Length)
        {
            var header = data[index++];
            if (header == 0) break;
            int lengthBytes = header & 0x0F;
            int offsetBytes = header >> 4;
            if (lengthBytes == 0 || lengthBytes > 8 || offsetBytes > 8 || index + lengthBytes + offsetBytes > data.Length) break;
            long clusters = ReadUnsigned(data.Slice(index, lengthBytes));
            index += lengthBytes;
            long delta = offsetBytes == 0 ? 0 : ReadSigned(data.Slice(index, offsetBytes));
            index += offsetBytes;
            if (clusters <= 0) break;
            if (offsetBytes > 0) lcn += delta;
            if (lcn < 0) break;
            runs.Add(new Run(vcn, lcn, clusters, offsetBytes == 0));
            vcn += clusters;
        }
        return runs;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var i = 0; i < bytes.Length; i++) value |= (long)bytes[i] << (8 * i);
        return value;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        long value = ReadUnsigned(bytes);
        var shift = 64 - 8 * bytes.Length;
        return (value << shift) >> shift;
    }

    private static bool ApplyFixup(Span<byte> record, int bytesPerSector)
    {
        if (record.Length < 8) return false;
        var updateOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        var updateCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (updateCount < 2) return false;
        if (updateOffset + updateCount * 2 > record.Length) return false;
        var sequence = BinaryPrimitives.ReadUInt16LittleEndian(record[updateOffset..]);
        for (var i = 1; i < updateCount; i++)
        {
            var sectorEnd = i * bytesPerSector - 2;
            if (sectorEnd < 0 || sectorEnd + 2 > record.Length) return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[sectorEnd..]) != sequence) return false;
            record[sectorEnd] = record[updateOffset + i * 2];
            record[sectorEnd + 1] = record[updateOffset + i * 2 + 1];
        }
        return true;
    }

    private sealed class MftReader
    {
        private readonly List<Run> _runs;
        private readonly int _clusterSize;

        public MftReader(List<Run> runs, int clusterSize)
        {
            _runs = runs;
            _clusterSize = clusterSize;
        }

        public void Read(SafeFileHandle volume, long logicalOffset, byte[] destination, int destinationIndex, int count)
        {
            var written = 0;
            var position = logicalOffset;
            while (written < count)
            {
                var vcn = position / _clusterSize;
                var run = FindRun(vcn);
                if (run is null) throw new InvalidDataException("$MFT 运行表未覆盖记录偏移。");
                var intraRun = position - run.Value.StartVcn * _clusterSize;
                var bytesInRun = run.Value.Clusters * _clusterSize - intraRun;
                if (bytesInRun <= 0) throw new InvalidDataException("$MFT 运行表长度无效。");
                var length = (int)Math.Min(bytesInRun, count - written);
                ReadExactly(volume, destination, destinationIndex + written, length, run.Value.Lcn * _clusterSize + intraRun);
                written += length;
                position += length;
            }
        }

        private Run? FindRun(long vcn)
        {
            foreach (var run in _runs)
            {
                if (vcn >= run.StartVcn && vcn < run.EndVcn) return run;
            }
            return null;
        }
    }

    private static void ReadExactly(SafeFileHandle handle, byte[] buffer, int index, int count, long fileOffset)
    {
        var total = 0;
        while (total < count)
        {
            var overlapped = new NativeOverlapped
            {
                OffsetLow = (int)((fileOffset + total) & 0xFFFFFFFF),
                OffsetHigh = (int)((fileOffset + total) >> 32),
            };
            var handleGc = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var address = IntPtr.Add(handleGc.AddrOfPinnedObject(), index + total);
                if (!ReadFile(handle, address, count - total, out var read, ref overlapped) || read <= 0)
                    throw new EndOfStreamException("读取卷数据失败（错误 " + Marshal.GetLastWin32Error() + "）。");
                total += read;
            }
            finally { handleGc.Free(); }
        }
    }

    private static byte[]? ReadVolumeBitmap(SafeFileHandle handle, long totalClusters, out int bits)
    {
        bits = 0;
        var bitmapBytesNeeded = (totalClusters + 7) / 8;
        if (bitmapBytesNeeded <= 0 || bitmapBytesNeeded > BitmapBufferBytes - 16) return null;
        var needed = 16 + (int)bitmapBytesNeeded;
        var bufferSize = Math.Max(0x1000, needed);
        var input = Marshal.AllocHGlobal(8);
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            Marshal.WriteInt64(input, 0);
            if (!DeviceIoControl(handle, FsctlGetVolumeBitmap, input, 8, buffer, bufferSize, out var returned, IntPtr.Zero))
                return null;
            // VOLUME_BITMAP_BUFFER: StartingLcn(8 字节) 后才是 BitmapSize(8 字节)，位图从偏移 16 开始。
            var bitmapBytes = (int)Math.Min(Marshal.ReadInt64(buffer, 8), (long)returned - 16);
            if (bitmapBytes <= 0) return null;
            var data = new byte[bitmapBytes];
            Marshal.Copy(IntPtr.Add(buffer, 16), data, 0, bitmapBytes);
            bits = bitmapBytes * 8;
            return data;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int toRead, out int read, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);
}