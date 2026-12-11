using System.Diagnostics;
using DeepSeekCHAN.Services;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekCHAN.Services.Defrag.Engine;

public sealed record DefragEngineResult(
    int ConsolidatedFiles,
    long MovedClusters,
    int SkippedFiles,
    int FailedFiles,
    int TotalFiles,
    int FragmentedFilesBefore,
    int FragmentedFilesAfter,
    long FragmentedClustersBefore,
    long FragmentedClustersAfter,
    string Log);

/// <summary>暂停/继续闸门：引擎在每搬一个文件前等待，暂停期间不产生写放大小。</summary>
public sealed class DefragPauseGate
{
    private readonly ManualResetEventSlim _gate = new(true);
    public bool IsPaused => !_gate.IsSet;
    public void Pause() => _gate.Reset();
    public void Resume() => _gate.Set();
    public void Wait(CancellationToken cancellationToken) => _gate.Wait(cancellationToken);
}

/// <summary>
/// 自研 NTFS 搬簇引擎。七种方法的语义对齐 O&amp;O 手册第 35 页：
/// SOLID 只合并碎片、SOLID/Complete 再压实空闲空间、STEALTH 同 SOLID 但限速、
/// SPACE 压实成连续空闲区、COMPLETE 按名称/修改时间/访问时间整体重排。
/// </summary>
/// <summary>对外入口：打开卷、读取位图与 $MFT，然后运行指定方法的整理。</summary>
public static class NtfsDefragRunner
{
    public static Task<DefragEngineResult> RunAsync(string driveLetter, DefragMethod method, IProgress<DefragProgress>? progress, Action<string>? log, DefragPauseGate pause, CancellationToken cancellationToken)
    {
        return Task.Run(() => Run(driveLetter, method, progress, log, pause, cancellationToken), cancellationToken);
    }

    private static DefragEngineResult Run(string driveLetter, DefragMethod method, IProgress<DefragProgress>? progress, Action<string>? log, DefragPauseGate pause, CancellationToken cancellationToken)
    {
        var letter = driveLetter.TrimEnd(':', '\\').ToUpperInvariant();
        if (letter.Length != 1) throw new InvalidOperationException(string.Format(Loc.Get("L.Defrag.EngineInvalidDrive"), driveLetter));
        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressAnalyzingVolume"), true));
        using var volume = NtfsVolumeAccess.OpenVolume(letter[0], true);
        var boot = NtfsVolumeAccess.ReadBoot(volume);
        if (!boot.IsNtfs) throw new InvalidOperationException(Loc.Get("L.Defrag.EngineNotNtfs"));
        var bitmap = NtfsVolumeAccess.ReadBitmap(volume, boot);
        var catalog = NtfsCatalog.Load(volume, boot, true,
            new Progress<string>(message => progress?.Report(new DefragProgress(message, true))), cancellationToken);
        log?.Invoke(string.Format(Loc.Get("L.Defrag.EngineCatalogRead"), catalog.Count, catalog.FragmentedCount));
        var engine = new DefragEngine(volume, boot, letter, bitmap, progress, log, pause, cancellationToken);
        return engine.Run(catalog, method);
    }
}

internal sealed class DefragEngine
{
    private const int MaxSolidFileClusters = 65536; // 256 MB：超过该大小的碎片文件只做整文件搬移会很昂贵，交由 COMPLETE 处理。
    private const double StealthMegabytesPerSecond = 4.0;

    private readonly SafeFileHandle _volume;
    private readonly NtfsVolumeAccess.BootInfo _boot;
    private readonly string _root;
    private readonly byte[] _bits;
    private readonly long _totalClusters;
    private readonly IProgress<DefragProgress>? _progress;
    private readonly Action<string>? _log;
    private readonly DefragPauseGate _pause;
    private readonly CancellationToken _cancellationToken;

    private readonly List<string> _messages = new();

    /// <summary>正在运行的引擎实例，供界面取实时簇图快照；同一时刻只有一个。</summary>
    public static DefragEngine? Current { get; private set; }

    public ClusterMapInfo SnapshotMap()
    {
        lock (_bits) return NtfsClusterMapBuilder.BuildLiveBitmap((byte[])_bits.Clone(), _totalClusters, _boot.ClusterSize);
    }

    public DefragEngine(SafeFileHandle volume, NtfsVolumeAccess.BootInfo boot, string driveLetter, NtfsVolumeAccess.VolumeBitmap bitmap, IProgress<DefragProgress>? progress, Action<string>? log, DefragPauseGate pause, CancellationToken cancellationToken)
    {
        _volume = volume;
        _boot = boot;
        _root = string.Concat(driveLetter.ToUpperInvariant(), ":\\");
        _totalClusters = boot.TotalClusters;
        _bits = (byte[])bitmap.Bits.Clone();
        _progress = progress;
        _log = log;
        _pause = pause;
        _cancellationToken = cancellationToken;
    }

    private bool IsAllocated(long lcn)
    {
        if (lcn < 0 || lcn >= _totalClusters) return true;
        var index = (int)(lcn >> 3);
        if (index >= _bits.Length) return true;
        return (_bits[index] & (1 << (int)(lcn & 7))) != 0;
    }

    private void Mark(long lcn, long clusters, bool allocated)
    {
        // 与 SnapshotMap 的克隆共用一把锁，避免界面读到半个位图。
        lock (_bits)
        {
            MarkCore(lcn, clusters, allocated);
        }
    }

    private void MarkCore(long lcn, long clusters, bool allocated)
    {
        for (var i = 0L; i < clusters; i++)
        {
            var current = lcn + i;
            if (current < 0 || current >= _totalClusters) continue;
            var index = (int)(current >> 3);
            if (index >= _bits.Length) continue;
            var mask = (byte)(1 << (int)(current & 7));
            if (allocated) _bits[index] |= mask; else _bits[index] &= (byte)~mask;
        }
    }

    internal DefragEngineResult Run(NtfsCatalog catalog, DefragMethod method)
    {
        Current = this;
        try
        {
            return RunCore(catalog, method);
        }
        finally
        {
            Current = null;
        }
    }

    private DefragEngineResult RunCore(NtfsCatalog catalog, DefragMethod method)
    {
        var beforeFragmentedFiles = catalog.FragmentedCount;
        var beforeFragmentedClusters = catalog.FragmentedClusters;
        Write(string.Format(Loc.Get("L.Defrag.EngineStart"), _root.TrimEnd('\\'), method));

        var consolidated = 0;
        var skipped = 0;
        var failed = 0;
        long moved = 0;

        switch (method)
        {
            case DefragMethod.SolidQuick:
            case DefragMethod.Stealth:
                consolidated = RunSolid(catalog, method == DefragMethod.Stealth, beforeFragmentedClusters, ref moved, ref skipped, ref failed);
                break;
            case DefragMethod.SolidComplete:
                consolidated = RunSolid(catalog, false, beforeFragmentedClusters, ref moved, ref skipped, ref failed);
                RunSpace(catalog, ref consolidated, ref moved, ref skipped, ref failed);
                break;
            case DefragMethod.Space:
                RunSpace(catalog, ref consolidated, ref moved, ref skipped, ref failed);
                break;
            case DefragMethod.CompleteName:
                RunComplete(catalog, CompleteOrder.Name, ref consolidated, ref moved, ref skipped, ref failed);
                break;
            case DefragMethod.CompleteModified:
                RunComplete(catalog, CompleteOrder.Modified, ref consolidated, ref moved, ref skipped, ref failed);
                break;
            case DefragMethod.CompleteAccess:
                // 手册：该方法依赖 Windows 是否记录最后访问时间，未记录时排序依据不可靠。
                if (!LastAccessTrackingEnabled()) Write(Loc.Get("L.Defrag.EngineLastAccessWarning"));
                RunComplete(catalog, CompleteOrder.Access, ref consolidated, ref moved, ref skipped, ref failed);
                break;
        }

        // 搬移过的文件都变成单段；未处理的碎片文件保持原状。用更正后的位图重算归入本引擎的碎片量。
        var afterFragmentedFiles = Math.Max(0, beforeFragmentedFiles - consolidated);
        var afterFragmentedClusters = Math.Max(0, beforeFragmentedClusters - moved);
        Write(string.Format(Loc.Get("L.Defrag.EngineDone"), consolidated, moved, skipped, failed));
        _progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressDefragDone"), false, 100));
        return new DefragEngineResult(consolidated, moved, skipped, failed,
            catalog.Count, beforeFragmentedFiles, afterFragmentedFiles, beforeFragmentedClusters, afterFragmentedClusters,
            string.Join(Environment.NewLine, _messages));
    }

    private int RunSolid(NtfsCatalog catalog, bool stealth, long totalFragmentedClusters, ref long movedClusters, ref int skipped, ref int failed)
    {
        var candidates = new List<int>();
        for (var i = 0; i < catalog.Count; i++)
        {
            if (catalog.Extents[i] > 1 && catalog.Clusters[i] <= MaxSolidFileClusters) candidates.Add(i);
        }
        // 先整理“碎片段多、体积小”的文件：收益高、写入少。
        candidates.Sort((a, b) =>
        {
            var byExtents = catalog.Extents[b].CompareTo(catalog.Extents[a]);
            if (byExtents != 0) return byExtents;
            return catalog.Clusters[a].CompareTo(catalog.Clusters[b]);
        });

        var free = new FreeSpaceIndex(this);
        var consolidated = 0;
        long totalMoved = 0;
        var processed = 0;
        foreach (var index in candidates)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _pause.Wait(_cancellationToken);
            processed++;
            var path = catalog.FullPath(index);
            var clusters = catalog.Clusters[index];
            if (!free.TryTakeNearest(catalog.FirstLcn[index], clusters, out var target)) { skipped++; continue; }

            var outcome = MoveFile(path, target, out var moved, out var freed);
            if (outcome == MoveOutcome.Success)
            {
                consolidated++;
                movedClusters += clusters;
                totalMoved += clusters;
                foreach (var range in freed) free.AddFreed(range.Start, range.Clusters);
                if (stealth) Throttle(moved);
            }
            else if (outcome == MoveOutcome.Skipped) { skipped++; free.AddFreed(target, clusters); }
            else { failed++; free.AddFreed(target, clusters); }

            if (processed % 32 == 0 || outcome == MoveOutcome.Success)
            {
                var percent = totalFragmentedClusters > 0 ? Math.Min(99.5, totalMoved * 100.0 / totalFragmentedClusters) : 0;
                _progress?.Report(new DefragProgress(string.Format(Loc.Get("L.Defrag.EngineMerging"), path, processed, candidates.Count), false, percent));
            }
        }
        return consolidated;
    }

    private void RunSpace(NtfsCatalog catalog, ref int consolidated, ref long movedClusters, ref int skipped, ref int failed)
    {
        var order = new int[catalog.Count];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => catalog.FirstLcn[a].CompareTo(catalog.FirstLcn[b]));
        Compact(catalog, order, Loc.Get("L.Defrag.EnginePhaseSpace"), ref consolidated, ref movedClusters, ref skipped, ref failed);
    }

    private enum CompleteOrder { Name, Modified, Access }

    private void RunComplete(NtfsCatalog catalog, CompleteOrder orderKind, ref int consolidated, ref long movedClusters, ref int skipped, ref int failed)
    {
        var order = new int[catalog.Count];
        for (var i = 0; i < order.Length; i++) order[i] = i;

        if (orderKind == CompleteOrder.Name)
        {
            var paths = BuildDirectoryPaths(catalog);
            string DirectoryOf(int index) => paths.TryGetValue(catalog.ParentRecord[index], out var directory) ? directory : "";
            Array.Sort(order, (a, b) =>
            {
                var result = string.Compare(DirectoryOf(a), DirectoryOf(b), StringComparison.OrdinalIgnoreCase);
                if (result != 0) return result;
                return string.Compare(catalog.FileName[a], catalog.FileName[b], StringComparison.OrdinalIgnoreCase);
            });
        }
        else if (orderKind == CompleteOrder.Modified)
        {
            Array.Sort(order, (a, b) => catalog.ModifiedUtcTicks[b].CompareTo(catalog.ModifiedUtcTicks[a]));
        }
        else
        {
            Array.Sort(order, (a, b) => catalog.AccessedUtcTicks[b].CompareTo(catalog.AccessedUtcTicks[a]));
        }

        Compact(catalog, order, Loc.Get("L.Defrag.EnginePhaseReorder"), ref consolidated, ref movedClusters, ref skipped, ref failed);
    }

    private Dictionary<ulong, string> BuildDirectoryPaths(NtfsCatalog catalog)
    {
        var map = new Dictionary<ulong, string>(catalog.Directories.Count);
        foreach (var entry in catalog.Directories)
        {
            var parts = new List<string>(8);
            var parent = entry.Value.Parent;
            var guard = 0;
            parts.Add(entry.Value.Name);
            while (parent != 0 && catalog.Directories.TryGetValue(parent, out var parentEntry) && guard++ < 64)
            {
                parts.Add(parentEntry.Name);
                parent = parentEntry.Parent;
            }
            parts.Reverse();
            map[entry.Key] = string.Join("\\", parts);
        }
        return map;
    }

    /// <summary>从卷首开始依次把文件搬到游标处，形成一个连续占用区，把空闲空间挤到末尾。</summary>
    private void Compact(NtfsCatalog catalog, int[] order, string phase, ref int consolidated, ref long movedClusters, ref int skipped, ref int failed)
    {
        long cursor = 0;
        var total = order.Length;
        var handled = 0;
        long movedTotal = 0;
        foreach (var index in order)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _pause.Wait(_cancellationToken);
            handled++;
            var clusters = catalog.Clusters[index];
            if (clusters <= 0) continue;
            while (cursor < _totalClusters && IsAllocated(cursor)) cursor++;
            if (cursor >= _totalClusters) break;

            var runFree = CountFree(cursor);
            while (runFree < clusters)
            {
                cursor += runFree + 1;
                while (cursor < _totalClusters && IsAllocated(cursor)) cursor++;
                if (cursor >= _totalClusters) break;
                runFree = CountFree(cursor);
            }
            if (cursor >= _totalClusters) break;

            var first = catalog.FirstLcn[index];
            if (first == cursor && catalog.Extents[index] == 1)
            {
                cursor += clusters;
                continue;
            }
            if (first < cursor && catalog.Extents[index] == 1)
            {
                // 文件已在游标之前且本身连续：重排不需要也不应该搬它，不能算作“跳过”。
                continue;
            }

            var path = catalog.FullPath(index);
            var outcome = MoveFile(path, cursor, out var moved, out var freed);
            if (outcome == MoveOutcome.Success)
            {
                if (catalog.Extents[index] > 1) consolidated++;
                movedClusters += moved;
                movedTotal += moved;
                cursor += clusters;
            }
            else if (outcome == MoveOutcome.Skipped) skipped++;
            else failed++;

            if (handled % 64 == 0)
            {
                var percent = total > 0 ? Math.Min(99.5, handled * 100.0 / total) : 0;
                _progress?.Report(new DefragProgress(string.Format(Loc.Get("L.Defrag.EngineCompactingProgress"), phase, path, handled, total), false, percent));
            }
        }
        Write(string.Format(Loc.Get("L.Defrag.EnginePhaseDone"), phase, movedTotal));
    }

    private long CountFree(long start)
    {
        var length = 0L;
        var cursor = start;
        while (cursor < _totalClusters && !IsAllocated(cursor)) { length++; cursor++; }
        return length;
    }

    private enum MoveOutcome { Success, Skipped, Failed }

    private MoveOutcome MoveFile(string relativePath, long targetLcn, out long movedClusters, out List<(long Start, long Clusters)> freedRanges)
    {
        movedClusters = 0;
        freedRanges = new List<(long, long)>();
        var path = _root + relativePath;
        SafeFileHandle file;
        try
        {
            file = NtfsVolumeAccess.OpenFile(path);
            if (file.IsInvalid) { _log?.Invoke(string.Format(Loc.Get("L.Defrag.EngineSkipOpenFailed"), path, NtfsVolumeAccess.LastOpenError)); return MoveOutcome.Skipped; }
        }
        catch (Exception ex)
        {
            Write(string.Format(Loc.Get("L.Defrag.EngineSkipOpenException"), path, ex.Message));
            return MoveOutcome.Skipped;
        }

        using (file)
        {
            try
            {
                var runs = NtfsVolumeAccess.ReadRetrievalPointers(file);
                if (runs.Count == 0) return MoveOutcome.Skipped;
                var firstVcn = runs[0].StartVcn;
                long total = 0;
                foreach (var run in runs) total += run.Clusters;

                // 目标必须完全空闲：规划阶段已保证，运行时再确认，避免与其他进程竞争磁盘空间。
                for (var i = 0L; i < total; i++)
                {
                    if (IsAllocated(targetLcn + i))
                    {
                        _log?.Invoke(string.Format(Loc.Get("L.Defrag.EngineSkipTargetBusy"), path, targetLcn, i, targetLcn + i));
                        return MoveOutcome.Skipped;
                    }
                }

                foreach (var run in runs)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    _pause.Wait(_cancellationToken);
                    if (run.IsSparse) continue;
                    var runTarget = targetLcn + (run.StartVcn - firstVcn);
                    if (runTarget == run.Lcn) continue;
                    var error = NtfsVolumeAccess.MoveFile(_volume, file, run.StartVcn, runTarget, (int)run.Clusters);
                    if (error != 0)
                    {
                        Write(string.Format(Loc.Get("L.Defrag.EngineMoveFailed"), path, run.StartVcn, error));
                        return MoveOutcome.Failed;
                    }
                    movedClusters += run.Clusters;
                }

                // 位图跟着实际搬移走，并把腾出的旧区间交给调用方登记为空闲，供后续摆放复用。
                foreach (var run in runs)
                {
                    if (run.IsSparse) continue;
                    Mark(run.Lcn, run.Clusters, false);
                    freedRanges.Add((run.Lcn, run.Clusters));
                }
                Mark(targetLcn, total, true);
                return MoveOutcome.Success;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Write(string.Format(Loc.Get("L.Defrag.EngineMoveException"), path, ex.Message));
                return MoveOutcome.Failed;
            }
        }
    }

    /// <summary>
    /// NtfsDisableLastAccessUpdate 低两位为 1 表示用户关闭了最后访问时间更新；
    /// 0/2/3 都表示更新生效（2 是 Windows 10 1803 之后“系统托管、启用”）。
    /// </summary>
    private static bool LastAccessTrackingEnabled()
    {
        try
        {
            var raw = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem",
                "NtfsDisableLastAccessUpdate", null);
            // 读不到时按“系统托管、启用”的低两位 2 处理，避免误报。
            long value = 2;
            if (raw is int i) value = i;
            else if (raw is long l) value = l;
            return (value & 0x3) != 1;
        }
        catch
        {
            return true;
        }
    }

    private void Throttle(long clusters)
    {
        var bytes = clusters * (double)_boot.ClusterSize;
        var milliseconds = bytes / (StealthMegabytesPerSecond * 1024 * 1024) * 1000;
        if (milliseconds < 1) return;
        if (milliseconds > 2000) milliseconds = 2000; // 单文件最多停 2 秒，整体仍明显限速
        _cancellationToken.WaitHandle.WaitOne((int)milliseconds);
        _cancellationToken.ThrowIfCancellationRequested();
    }

    private void Write(string message)
    {
        _messages.Add(message);
        _log?.Invoke(message);
    }

    /// <summary>碎片文件的空闲区间索引：按起点二分查找，取离文件最近的空洞。</summary>
    private sealed class FreeSpaceIndex
    {
        private readonly DefragEngine _engine;
        private readonly List<long> _starts = new();
        private readonly List<long> _lengths = new();

        public FreeSpaceIndex(DefragEngine engine)
        {
            _engine = engine;
            var cursor = 0L;
            while (cursor < engine._totalClusters)
            {
                if (engine.IsAllocated(cursor)) { cursor++; continue; }
                var start = cursor;
                while (cursor < engine._totalClusters && !engine.IsAllocated(cursor)) cursor++;
                if (cursor - start > 0) { _starts.Add(start); _lengths.Add(cursor - start); }
            }
        }

        public bool TryTakeNearest(long near, int clusters, out long target)
        {
            target = -1;
            var bestDistance = long.MaxValue;
            var best = -1;
            var position = UpperBound(_starts, near);
            // 向前找最近的可容区间
            for (var i = Math.Min(position, _starts.Count - 1); i >= 0; i--)
            {
                var start = _starts[i];
                var length = _lengths[i];
                if (length < clusters) continue;
                var distance = Math.Abs(start - near);
                if (distance < bestDistance) { bestDistance = distance; best = i; }
                if (start < near - bestDistance) break;
            }
            // 向后找
            for (var i = position; i < _starts.Count; i++)
            {
                var start = _starts[i];
                if (start > near + bestDistance) break;
                if (_lengths[i] < clusters) continue;
                var distance = Math.Abs(start - near);
                if (distance < bestDistance) { bestDistance = distance; best = i; }
            }
            if (best < 0) return false;
            target = _starts[best];
            Take(best, clusters);
            return true;
        }

        private void Take(int index, int clusters)
        {
            var start = _starts[index];
            var length = _lengths[index];
            // 只从空闲列表里摘走这一段，不改位图：位图在真正搬移成功后更新。
            // 之前在这里 Mark(allocated) 会让 MoveFile 的目标检查把自己预留的区间判为“被占用”。
            if (length == clusters)
            {
                _starts.RemoveAt(index);
                _lengths.RemoveAt(index);
            }
            else
            {
                _starts[index] = start + clusters;
                _lengths[index] = length - clusters;
            }
        }

        public void AddFreed(long start, long clusters)
        {
            if (clusters <= 0) return;
            _engine.Mark(start, clusters, false);

            // 与前一段相邻则并进去，与后一段相邻则把后一段吞掉，避免空闲列表被切碎。
            var index = UpperBound(_starts, start);
            if (index > 0 && _starts[index - 1] + _lengths[index - 1] == start)
            {
                _lengths[index - 1] += clusters;
            }
            else
            {
                _starts.Insert(index, start);
                _lengths.Insert(index, clusters);
                index++;
            }
            if (index < _starts.Count && start + clusters == _starts[index])
            {
                _lengths[index - 1] += _lengths[index];
                _starts.RemoveAt(index);
                _lengths.RemoveAt(index);
            }
        }

        private static int UpperBound(List<long> list, long value)
        {
            var low = 0;
            var high = list.Count;
            while (low < high)
            {
                var middle = (low + high) >> 1;
                if (list[middle] <= value) low = middle + 1; else high = middle;
            }
            return low;
        }
    }
}
