using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Defrag.Engine;

/// <summary>
/// 从 $MFT 读出的、可参与整理的普通文件目录。只保留未压缩/未加密/非稀疏、无属性列表的文件。
/// 使用并列数组而不是对象，避免一百多万条记录带来的托管堆开销。
/// </summary>
internal sealed class NtfsCatalog
{
    public const uint AttributeStandardInformation = 0x10;
    public const uint AttributeAttributeList = 0x20;
    public const uint AttributeFileName = 0x30;
    public const uint AttributeData = 0x80;

    public const int FileAttributeReadOnly = 0x00000001;
    public const int FileAttributeSparse = 0x00000200;
    public const int FileAttributeCompressed = 0x00000800;
    public const int FileAttributeEncrypted = 0x00004000;

    private static readonly string[] UnmovableNames =
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "dumpstack.log", "dumpstack.log.tmp", "bootmgr", "bootnxt",
    };

    public required NtfsVolumeAccess.BootInfo Boot { get; init; }
    public required int Count { get; init; }
    public required ulong[] RecordNumber { get; init; }
    public required long[] FirstLcn { get; init; }
    public required int[] Clusters { get; init; }
    public required short[] Extents { get; init; }
    public required long[] ModifiedUtcTicks { get; init; }
    public required long[] AccessedUtcTicks { get; init; }
    public required ulong[] ParentRecord { get; init; }
    public required string?[] FileName { get; init; }
    public required int[] Attributes { get; init; }
    public required Dictionary<ulong, (ulong Parent, string Name)> Directories { get; init; }

    public bool HasNames => FileName.Length > 0 && FileName[0] is not null;

    public int FragmentedCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Count; i++) if (Extents[i] > 1) count++;
            return count;
        }
    }

    public long FragmentedClusters
    {
        get
        {
            long total = 0;
            for (var i = 0; i < Count; i++) if (Extents[i] > 1) total += Clusters[i];
            return total;
        }
    }

    public string FullPath(int index)
    {
        var name = FileName[index] ?? "";
        var parts = new List<string>(8);
        var parent = ParentRecord[index];
        var guard = 0;
        // 记录 5 是根目录，它自己的名字是 "." 且父指针指向自己，必须提前停下。
        while (parent != 0 && parent != 5 && Directories.TryGetValue(parent, out var parentEntry) && parentEntry.Name != "." && guard++ < 64)
        {
            parts.Add(parentEntry.Name);
            parent = parentEntry.Parent;
        }
        parts.Reverse();
        var prefix = string.Join("\\", parts);
        return prefix.Length == 0 ? name : prefix + "\\" + name;
    }

    public static NtfsCatalog Load(SafeFileHandle volume, NtfsVolumeAccess.BootInfo boot, bool withNames, IProgress<string>? progress, CancellationToken cancellationToken, bool includeSystemFiles = false)
    {
        var mft = ReadMft(volume, boot);
        var reader = new MftReader(mft.Runs, boot.ClusterSize);
        var records = Math.Max(0, mft.RealSize / boot.FileRecordSize);

        var capacity = (int)Math.Min(records, 1 << 21);
        var recordNumbers = new List<ulong>(capacity);
        var firstLcns = new List<long>(capacity);
        var clustersList = new List<int>(capacity);
        var extentList = new List<short>(capacity);
        var modified = new List<long>(capacity);
        var accessed = new List<long>(capacity);
        var parents = new List<ulong>(capacity);
        var names = withNames ? new List<string?>(capacity) : null;
        var attributes = new List<int>(capacity);
        var directories = withNames ? new Dictionary<ulong, (ulong, string)>(1 << 18) : new Dictionary<ulong, (ulong, string)>();

        var recordSize = boot.FileRecordSize;
        var batchRecords = Math.Max(1, (256 * 1024) / recordSize);
        var buffer = new byte[batchRecords * recordSize];

        for (long startRecord = 0; startRecord < records; startRecord += batchRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var take = (int)Math.Min(batchRecords, records - startRecord);
            reader.Read(volume, startRecord * recordSize, buffer, 0, take * recordSize);
            for (var i = 0; i < take; i++)
            {
                if (!ParseRecord(buffer, i * recordSize, (ulong)(startRecord + i), boot.BytesPerSector, withNames, includeSystemFiles, out var parsed)) continue;
                if (parsed.IsDirectory)
                {
                    if (withNames && parsed.Name is not null)
                        directories[parsed.Number] = (parsed.Parent, parsed.Name);
                    continue;
                }
                if (parsed.TotalClusters <= 0) continue;
                recordNumbers.Add(parsed.Number);
                firstLcns.Add(parsed.FirstLcn);
                clustersList.Add((int)Math.Min(parsed.TotalClusters, int.MaxValue));
                extentList.Add(parsed.Extents);
                modified.Add(parsed.ModifiedTicks);
                accessed.Add(parsed.AccessedTicks);
                parents.Add(parsed.Parent);
                names?.Add(parsed.Name);
                attributes.Add(parsed.Attributes);
            }
            if (progress is not null && ((startRecord / batchRecords) & 15) == 0)
                progress.Report(string.Format("读取 $MFT：{0:N0} / {1:N0} 条记录", Math.Min(records, startRecord + take), records));
        }

        return new NtfsCatalog
        {
            Boot = boot,
            Count = recordNumbers.Count,
            RecordNumber = recordNumbers.ToArray(),
            FirstLcn = firstLcns.ToArray(),
            Clusters = clustersList.ToArray(),
            Extents = extentList.ToArray(),
            ModifiedUtcTicks = modified.ToArray(),
            AccessedUtcTicks = accessed.ToArray(),
            ParentRecord = parents.ToArray(),
            FileName = names?.ToArray() ?? Array.Empty<string?>(),
            Attributes = attributes.ToArray(),
            Directories = directories,
        };
    }

    private sealed class MftData
    {
        public required long RealSize { get; init; }
        public required List<NtfsVolumeAccess.Run> Runs { get; init; }
    }

    private static MftData ReadMft(SafeFileHandle volume, NtfsVolumeAccess.BootInfo boot)
    {
        var record = new byte[boot.FileRecordSize];
        // $MFT 自己的记录 0 位于引导扇区给出的 MftLcn。
        NtfsVolumeAccess.ReadExactly(volume, boot.MftLcn * boot.ClusterSize, record, 0, record.Length);
        if (!ApplyFixup(record, 0, boot.BytesPerSector)) throw new IOException("$MFT 记录 0 的更新序列校验失败。");
        // 0x14 是 2 字节的首属性偏移，0x16 才是标志位；按 4 字节读会把标志并进偏移。
        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14));
        var limit = (int)Math.Min(record.Length, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18)));
        while (offset + 8 <= limit)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset));
            if (type == 0xFFFFFFFF) break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset + 4));
            if (length <= 0 || offset + length > record.Length) break;
            var nonResident = record[offset + 8] != 0;
            var nameLength = record[offset + 9];
            if (type == AttributeData && nonResident && nameLength == 0)
            {
                var realSize = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(offset + 0x30));
                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(offset + 0x20));
                return new MftData { RealSize = realSize, Runs = ParseRuns(record, offset, length, runOffset) };
            }
            offset += length;
        }
        throw new IOException("在 $MFT 记录 0 中找不到 $DATA 运行表（mftLcn=" + boot.MftLcn + "）。");
    }

    private sealed class ParsedRecord
    {
        public ulong Number;
        public ulong Parent;
        public bool IsDirectory;
        public string? Name;
        public int Attributes;
        public long ModifiedTicks;
        public long AccessedTicks;
        public long FirstLcn = -1;
        public long TotalClusters;
        public short Extents;
    }

    private static readonly ParsedRecord Scratch = new();

    private static bool ParseRecord(byte[] buffer, int offset, ulong recordNumber, int bytesPerSector, bool withNames, bool includeSystemFiles, out ParsedRecord parsed)
    {
        parsed = Scratch;
        if (buffer[offset] != (byte)'F' || buffer[offset + 1] != (byte)'I' || buffer[offset + 2] != (byte)'L' || buffer[offset + 3] != (byte)'E') return false;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 0x16));
        if ((flags & 0x0001) == 0) return false;
        var baseRecord = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 0x20)) & 0x0000FFFFFFFFFFFFUL;
        if (baseRecord != 0) return false;
        if (!ApplyFixup(buffer, offset, bytesPerSector)) return false;

        parsed.Number = recordNumber;
        parsed.Parent = 0;
        parsed.IsDirectory = (flags & 0x0002) != 0;
        parsed.Attributes = 0;
        parsed.ModifiedTicks = 0;
        parsed.AccessedTicks = 0;
        parsed.TotalClusters = 0;
        parsed.Extents = 0;
        parsed.FirstLcn = -1;
        parsed.Name = null;

        var hasAttributeList = false;
        var sawData = false;
        var sawResidentData = false;
        var sparse = false;
        var dataRuns = new List<NtfsVolumeAccess.Run>(8);

        var attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 0x14));
        var usedSize = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 0x18)), 1 << 20);
        var position = offset + attrOffset;
        var end = Math.Min(buffer.Length, offset + usedSize);
        while (position + 8 <= end)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position));
            if (type == 0xFFFFFFFF) break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position + 4));
            if (length <= 0 || position + length > end) break;
            var nonResident = buffer[position + 8] != 0;
            var nameLength = buffer[position + 9];
            switch (type)
            {
                case AttributeStandardInformation:
                    if (!nonResident)
                    {
                        var value = position + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(position + 0x14));
                        var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position + 0x10));
                        if (valueLength >= 0x28 && value + 0x28 <= buffer.Length)
                        {
                            parsed.ModifiedTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(value + 0x08));
                            parsed.AccessedTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(value + 0x18));
                            parsed.Attributes = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(value + 0x20));
                        }
                    }
                    break;
                case AttributeAttributeList:
                    hasAttributeList = true;
                    break;
                case AttributeFileName:
                    if (!nonResident && withNames)
                    {
                        var value = position + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(position + 0x14));
                        var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position + 0x10));
                        if (valueLength >= 0x42 && value + 0x42 <= buffer.Length)
                        {
                            var nameChars = buffer[value + 0x40];
                            var nameSpace = buffer[value + 0x41];
                            if (nameSpace != 2 && nameChars > 0 && value + 0x42 + nameChars * 2 <= buffer.Length)
                            {
                                parsed.Parent = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(value)) & 0x0000FFFFFFFFFFFFUL;
                                parsed.Name ??= Encoding.Unicode.GetString(buffer, value + 0x42, nameChars * 2);
                            }
                        }
                    }
                    break;
                case AttributeData:
                    if (nameLength != 0) break;
                    sawData = true;
                    if (nonResident)
                    {
                        var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(position + 0x20));
                        dataRuns.AddRange(ParseRuns(buffer, position, length, runOffset));
                    }
                    else
                    {
                        sawResidentData = true;
                    }
                    break;
            }
            position += length;
        }

        // 目录没有非驻留 $DATA（$I30 是驻留的索引根或独立索引），必须在检查 $DATA 之前返回，
        // 否则父目录不会进入目录表，FullPath 只剩文件名、打开时得到“找不到文件”。
        if (parsed.IsDirectory)
        {
            if (hasAttributeList || parsed.Name is null) return false;
            return true;
        }

        if (!sawData || sawResidentData || hasAttributeList) return false;
        foreach (var run in dataRuns)
        {
            if (run.IsSparse) { sparse = true; continue; }
            if (parsed.FirstLcn < 0) parsed.FirstLcn = run.Lcn;
            parsed.TotalClusters += run.Clusters;
            parsed.Extents++;
        }
        if (sparse || parsed.TotalClusters <= 0 || parsed.Extents <= 0) return false;
        if ((parsed.Attributes & (FileAttributeCompressed | FileAttributeEncrypted | FileAttributeSparse)) != 0) return false;
        if (!includeSystemFiles && parsed.Number < 16) return false;
        if (parsed.Name is not null)
        {
            foreach (var blocked in UnmovableNames)
            {
                if (string.Equals(parsed.Name, blocked, StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        if (!withNames) { parsed.Name = null; parsed.Parent = 0; }
        return true;
    }

    private static List<NtfsVolumeAccess.Run> ParseRuns(byte[] buffer, int attributeOffset, int attributeLength, int runOffset)
    {
        var runs = new List<NtfsVolumeAccess.Run>(8);
        var position = attributeOffset + runOffset;
        var end = Math.Min(buffer.Length, attributeOffset + attributeLength);
        long vcn = 0;
        long lcn = 0;
        while (position < end)
        {
            var header = buffer[position++];
            if (header == 0) break;
            var lengthBytes = header & 0x0F;
            var offsetBytes = (header >> 4) & 0x0F;
            if (lengthBytes == 0 || position + lengthBytes + offsetBytes > end) break;
            long clusters = 0;
            for (var i = 0; i < lengthBytes; i++) clusters |= (long)buffer[position + i] << (8 * i);
            position += lengthBytes;
            if (offsetBytes == 0)
            {
                runs.Add(new NtfsVolumeAccess.Run(vcn, -1, clusters));
                vcn += clusters;
                continue;
            }
            long delta = 0;
            for (var i = 0; i < offsetBytes; i++) delta |= (long)buffer[position + i] << (8 * i);
            var signBit = 1L << (8 * offsetBytes - 1);
            if ((delta & signBit) != 0) delta |= ~((signBit << 1) - 1);
            position += offsetBytes;
            lcn += delta;
            runs.Add(new NtfsVolumeAccess.Run(vcn, lcn, clusters));
            vcn += clusters;
        }
        return runs;
    }

    private static bool ApplyFixup(byte[] buffer, int offset, int bytesPerSector)
    {
        var updateOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 0x04));
        var updateCount = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 0x06));
        if (updateCount < 2 || offset + updateOffset + updateCount * 2 > buffer.Length) return false;
        for (var i = 1; i < updateCount; i++)
        {
            var sectorEnd = offset + i * bytesPerSector - 2;
            if (sectorEnd + 2 > buffer.Length) return false;
            if (buffer[sectorEnd] != buffer[offset + updateOffset] || buffer[sectorEnd + 1] != buffer[offset + updateOffset + 1]) return false;
            buffer[sectorEnd] = buffer[offset + updateOffset + i * 2];
            buffer[sectorEnd + 1] = buffer[offset + updateOffset + i * 2 + 1];
        }
        return true;
    }

    private sealed class MftReader
    {
        private readonly List<NtfsVolumeAccess.Run> _runs;
        private readonly int _clusterSize;

        public MftReader(List<NtfsVolumeAccess.Run> runs, int clusterSize)
        {
            _runs = runs;
            _clusterSize = clusterSize;
        }

        public void Read(SafeFileHandle volume, long position, byte[] destination, int index, int count)
        {
            var remaining = count;
            var cursor = position;
            while (remaining > 0)
            {
                var run = FindRun(cursor);
                var intra = cursor - run.StartVcn * _clusterSize;
                var physical = run.Lcn * _clusterSize + intra;
                var available = (int)Math.Min(remaining, run.Clusters * _clusterSize - intra);
                NtfsVolumeAccess.ReadExactly(volume, physical, destination, index, available);
                index += available;
                cursor += available;
                remaining -= available;
            }
        }

        private NtfsVolumeAccess.Run FindRun(long position)
        {
            foreach (var run in _runs)
            {
                if (run.IsSparse) continue;
                var start = run.StartVcn * _clusterSize;
                var end = start + run.Clusters * _clusterSize;
                if (position >= start && position < end) return run;
            }
            throw new IOException("$MFT 运行表未覆盖偏移 " + position + "。");
        }
    }
}
