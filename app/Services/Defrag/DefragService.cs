using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeepSeekCHAN.Services.Defrag.Engine;

namespace DeepSeekCHAN.Services.Defrag;

public static class DefragService
{
    private static CancellationTokenSource? _cts;
    private static DefragPauseGate? _pauseGate;
    private static readonly object Gate = new();

    public static bool IsRunning { get; private set; }

    /// <summary>整理过程中按当前位图生成的实时簇图（只区分已分配/空闲/混合）。</summary>
    public static ClusterMapInfo? TryGetLiveMap() => DefragEngine.Current?.SnapshotMap();

    /// <summary>不解析 $MFT、只按卷位图重画的「实时簇图」，供 Windows / O&O 引擎运行期间使用。</summary>
    public static ClusterMapInfo? TryGetBitmapMap(string drive)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(drive)) return null;
            var letter = char.ToUpperInvariant(drive[0]);
            using var volume = Services.Defrag.Engine.NtfsVolumeAccess.OpenVolume(letter, write: false);
            if (volume.IsInvalid) return null;
            var boot = Services.Defrag.Engine.NtfsVolumeAccess.ReadBoot(volume);
            if (!boot.IsNtfs) return null;
            var bitmap = Services.Defrag.Engine.NtfsVolumeAccess.ReadBitmap(volume, boot);
            if (bitmap is null || bitmap.Bits.Length == 0) return null;
            return NtfsClusterMapBuilder.BuildLiveBitmap(bitmap.Bits, boot.TotalClusters, boot.ClusterSize);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>整理结束后重建完整簇图（含页面文件、压缩、MFT 等分类）。</summary>
    public static Task<ClusterMapInfo?> BuildMapAsync(string drive, IProgress<DefragProgress>? progress, CancellationToken cancellationToken) =>
        Task.Run(() => NtfsClusterMapBuilder.Build(drive, progress, cancellationToken), cancellationToken);
    public static string? LastMapError { get; private set; }
    public static bool IsPaused => _pauseGate?.IsPaused ?? false;

    public static string DefragPath => Path.Combine(Environment.SystemDirectory, "defrag.exe");

    /// <summary>Windows defrag.exe 的四种方式（/O、/K、/X、/D）。</summary>
    public static IReadOnlyList<DefragMethodInfo> WindowsMethods { get; } = new[]
    {
        new DefragMethodInfo(DefragMethod.WinOptimize, "L.Defrag.Methods.WinOptimize", "L.Defrag.Methods.WinOptimizeHint"),
        new DefragMethodInfo(DefragMethod.WinSlab, "L.Defrag.Methods.WinSlab", "L.Defrag.Methods.WinSlabHint"),
        new DefragMethodInfo(DefragMethod.WinFreeSpace, "L.Defrag.Methods.WinFreeSpace", "L.Defrag.Methods.WinFreeSpaceHint"),
        new DefragMethodInfo(DefragMethod.WinFull, "L.Defrag.Methods.WinFull", "L.Defrag.Methods.WinFullHint"),
    };

    /// <summary>按引擎返回可用的整理方式。</summary>
    public static IReadOnlyList<DefragMethodInfo> MethodsFor(DefragProgram engine) => engine switch
    {
        DefragProgram.Windows => WindowsMethods,
        DefragProgram.OoDefrag => Methods,
        DefragProgram.Dsh => Methods,
        _ => Array.Empty<DefragMethodInfo>(),
    };

    public static IReadOnlyList<DefragMethodInfo> Methods { get; } = new[]
    {
        new DefragMethodInfo(DefragMethod.SolidQuick, "L.Defrag.Methods.SolidQuick", "L.Defrag.Methods.SolidQuickHint"),
        new DefragMethodInfo(DefragMethod.SolidComplete, "L.Defrag.Methods.SolidComplete", "L.Defrag.Methods.SolidCompleteHint"),
        new DefragMethodInfo(DefragMethod.Stealth, "L.Defrag.Methods.Stealth", "L.Defrag.Methods.StealthHint"),
        new DefragMethodInfo(DefragMethod.Space, "L.Defrag.Methods.Space", "L.Defrag.Methods.SpaceHint"),
        new DefragMethodInfo(DefragMethod.CompleteName, "L.Defrag.Methods.CompleteName", "L.Defrag.Methods.CompleteNameHint"),
        new DefragMethodInfo(DefragMethod.CompleteModified, "L.Defrag.Methods.CompleteModified", "L.Defrag.Methods.CompleteModifiedHint"),
        new DefragMethodInfo(DefragMethod.CompleteAccess, "L.Defrag.Methods.CompleteAccess", "L.Defrag.Methods.CompleteAccessHint"),
    };

    public static IReadOnlyList<DefragVolumeRow> LoadVolumes()
    {
        var rows = new List<DefragVolumeRow>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
            var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.DriveType.ToString() : drive.VolumeLabel;
            rows.Add(new DefragVolumeRow
            {
                Drive = drive.RootDirectory.FullName.TrimEnd(Path.DirectorySeparatorChar),
                Label = label,
                FileSystem = drive.DriveFormat,
                TotalText = FormatSize(drive.TotalSize),
                FreeText = FormatSize(drive.AvailableFreeSpace),
                Action = Loc.Get("L.Defrag.StatusReady"),
                Status = Loc.Get("L.Defrag.StatusNotAnalyzed"),
            });
        }
        return rows;
    }

    public static async Task<DefragAnalysisResult> AnalyzeAsync(DefragVolumeRow row, IProgress<DefragProgress>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressAnalyzingVolume"), true));
        var script = BuildAnalysisScript(row.Drive);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var result = await ProcessRunner.RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Output))
            throw new InvalidOperationException(result.Error.Trim());
        var json = result.Output.Trim();
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        if (start >= 0 && end > start) json = json[start..(end + 1)];
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            var code = root.TryGetProperty("code", out var codeElement) ? codeElement.GetInt32() : 0;
            var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
            throw new InvalidOperationException(code == 11
                ? Loc.Get("L.Defrag.ErrorAdminRequired")
                : string.Format(Loc.Get("L.Defrag.ErrorAnalyzeFailed"), code, message));
        }
        var totalFiles = GetLong(root, "TotalFiles");
        var fragmentedFiles = GetLong(root, "TotalFragmentedFiles");
        var fragmentation = GetDouble(root, "TotalPercentFragmentation");
        if (fragmentation <= 0 && totalFiles > 0 && fragmentedFiles > 0) fragmentation = fragmentedFiles * 100.0 / totalFiles;
        var stats = new DefragStats(
            totalFiles,
            fragmentedFiles,
            fragmentation,
            GetLong(root, "TotalUnmovableFiles"),
            GetLong(root, "TotalFreeSpaceExtents"),
            GetLong(root, "LargestFreeSpaceExtent"),
            GetLong(root, "UsedSpace"),
            GetLong(root, "FreeSpace"));
        row.TotalFilesValue = stats.TotalFiles;
        row.FragmentedFilesValue = stats.TotalFragmentedFiles;
        row.TotalFiles = stats.TotalFiles.ToString("N0");
        row.FragmentedFiles = stats.TotalFragmentedFiles.ToString("N0");
        row.Fragmentation = stats.TotalPercentFragmentation.ToString("0.00") + "%";
        row.FragmentationValue = stats.TotalPercentFragmentation;
        row.Status = Loc.Get("L.Defrag.StatusAnalyzed");
        ClusterMapInfo? map = null;
        try { map = await Task.Run(() => BuildClusterMap(row.Drive, progress, cancellationToken), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { LastMapError = ex.Message; }
        var log = result.Error.Trim();
        if (map is null)
            log = (log + Environment.NewLine + Loc.Get("L.Defrag.LogMapUnavailable") + (LastMapError ?? Loc.Get("L.Defrag.LogUnknownReason"))).Trim();
        else if (App.Settings.ExpertMode && NtfsClusterMapBuilder.LastDiagnostics is { } diagnostics)
            log = (log + Environment.NewLine + Loc.Get("L.Defrag.LogDiagnostics") + diagnostics).Trim();
        progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressAnalyzingDone"), false, 100));
        return new DefragAnalysisResult(stats, map, log);
    }

    public static async Task RunAsync(DefragVolumeRow row, DefragProgram engine, DefragMethodInfo method, IProgress<DefragProgress>? progress, Action<string>? log, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.Get("L.Defrag.ErrorBusy"));
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            IsRunning = true;
            _pauseGate = new DefragPauseGate();
        }
        try
        {
            progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressDefragging"), true));
            if (engine == DefragProgram.Windows)
            {
                await RunWindowsAsync(row, method, progress, log, _cts.Token);
            }
            else if (engine == DefragProgram.OoDefrag)
            {
                await RunOodAsync(row, method, progress, log, _cts.Token);
            }
            else if (engine == DefragProgram.Dsh)
            {
                var gate = _pauseGate ?? new DefragPauseGate();
                var result = await NtfsDefragRunner.RunAsync(row.Drive, method.Method, progress, log, gate, _cts.Token);
                row.TotalFilesValue = result.TotalFiles;
                row.FragmentedFilesValue = result.FragmentedFilesAfter;
                row.FragmentedFiles = result.FragmentedFilesAfter.ToString("N0");
                row.Status = Loc.Get("L.Defrag.StatusAnalyzed");
                if (result.TotalFiles > 0)
                    row.Fragmentation = (result.FragmentedFilesAfter * 100.0 / result.TotalFiles).ToString("0.00") + "%";
            }
            else
            {
                throw new InvalidOperationException(Loc.Get("L.Defrag.ErrorEngineUnavailable"));
            }
            progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressDefragDone"), false, 100));
        }
        catch (OperationCanceledException) { progress?.Report(new DefragProgress(Loc.Get("L.Defrag.ProgressStopped"), false, 0)); throw; }
        finally
        {
            lock (Gate)
            {
                IsRunning = false;
                _pauseGate = null;
                _cts?.Dispose();
                _cts = null;
            }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _cts?.Cancel();
            _pauseGate?.Resume();
            try
            {
                if (_windowsProcess is { HasExited: false } process) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能刚好退出。
            }
        }
    }

    public static bool Pause()
    {
        lock (Gate)
        {
            if (!IsRunning || _pauseGate is null || _pauseGate.IsPaused) return false;
            _pauseGate.Pause();
            try
            {
                if (_windowsProcess is { HasExited: false } process) NtSuspendProcess(process.Handle);
            }
            catch
            {
            }
            return true;
        }
    }

    public static bool Resume()
    {
        lock (Gate)
        {
            if (!IsRunning || _pauseGate is null || !_pauseGate.IsPaused) return false;
            _pauseGate.Resume();
            try
            {
                if (_windowsProcess is { HasExited: false } process) NtResumeProcess(process.Handle);
            }
            catch
            {
            }
            return true;
        }
    }

    private static Process? _windowsProcess;

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    /// <summary>Windows 引擎：调用系统 defrag.exe，并把它的输出逐行写进日志。</summary>
    /// <summary>调试用：逐行回调输出（诊断挂在哪一步时能看到已有内容）。</summary>
    public static async Task<int> OodProbeStreamAsync(string arguments, Action<string> onLine)
    {
        return await OodDefragBridge.RunAsync(arguments, onLine, null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>调试用：直接跑一条 OODCMD 命令并把输出原样返回（控制台测试程序用）。</summary>
    public static async Task<string> OodProbeAsync(string arguments)
    {
        var buffer = new System.Text.StringBuilder();
        var exit = await OodDefragBridge.RunAsync(arguments, line => buffer.AppendLine(line), null, CancellationToken.None).ConfigureAwait(false);
        buffer.AppendLine("exit=" + exit);
        return buffer.ToString();
    }

    /// <summary>O&O Defrag 30 的 CLI 操作名，与自研引擎共用同一套方法枚举。</summary>
    private static string OodOperation(DefragMethod method) => method switch
    {
        DefragMethod.SolidQuick => "SOLQUICK",
        DefragMethod.SolidComplete => "SOLCOMP",
        DefragMethod.Stealth => "STEALTH",
        DefragMethod.Space => "SPACE",
        DefragMethod.CompleteName => "COMPNAME",
        DefragMethod.CompleteModified => "COMPMOD",
        DefragMethod.CompleteAccess => "COMPACC",
        _ => "SOLQUICK",
    };

    private static async Task RunOodAsync(DefragVolumeRow row, DefragMethodInfo method, IProgress<DefragProgress>? progress,
        Action<string>? log, CancellationToken cancellationToken)
    {
        if (!OodDefragBridge.IsAvailable)
        {
            throw new InvalidOperationException(Loc.Get("L.Defrag.ErrorEngineUnavailable"));
        }

        if (OodDefragBridge.EnsureRegistry(out var message) && !string.IsNullOrEmpty(message))
        {
            log?.Invoke(message);
        }

        var operation = OodOperation(method.Method);
        var drive = row.Drive.TrimEnd('\\');
        log?.Invoke("oodcmd /" + operation + ":" + drive);
        // 文案只取一次，避免在后台线程里调用任何 UI 相关的东西。
        var progressCaption = Loc.Get("L.Defrag.ProgressDefragging");

        var failed = false;
        var exitCode = await OodDefragBridge.RunAsync("/" + operation + ":" + drive + " /NOHEADER", line =>
        {
            // O&O 的 CLI 出错时仍然返回 0，只能靠输出文本判断（例如代理未运行会打印 Error: (0x274d)）。
            if (line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)) failed = true;
            log?.Invoke(line);
        }, (value, text) =>
        {
            if (value >= 0) progress?.Report(new DefragProgress(progressCaption, true, value * 100));
        }, cancellationToken).ConfigureAwait(false);

        if (exitCode != 0 || failed)
        {
            throw new InvalidOperationException(Loc.Get("L.Defrag.ErrorDefragExit") + " (" + exitCode + ")");
        }

        row.Status = Loc.Get("L.Defrag.StatusAnalyzed");
    }

    private static async Task RunWindowsAsync(DefragVolumeRow row, DefragMethodInfo method, IProgress<DefragProgress>? progress,
        Action<string>? log, CancellationToken cancellationToken)
    {
        var phase = method.Method switch
        {
            DefragMethod.WinOptimize => "/O",
            DefragMethod.WinSlab => "/K",
            DefragMethod.WinFreeSpace => "/X",
            DefragMethod.WinFull => "/D",
            _ => "/O",
        };
        var start = new ProcessStartInfo(DefragPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(row.Drive.TrimEnd('\\'));
        start.ArgumentList.Add(phase);
        start.ArgumentList.Add("/V");

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException(Loc.Get("L.Defrag.ErrorDefragExit"));
        lock (Gate) _windowsProcess = process;
        try
        {
            log?.Invoke("defrag.exe " + phase);
            var pump = Task.Run(async () =>
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync(cancellationToken)) is not null)
                {
                    var text = line.Trim();
                    if (text.Length == 0) continue;
                    log?.Invoke(text);
                    row.CurrentFile = text;
                    var colon = text.LastIndexOf(':');
                    var tail = colon >= 0 && colon + 1 < text.Length ? text[(colon + 1)..].Trim() : string.Empty;
                    if (tail.EndsWith('%') && double.TryParse(tail.TrimEnd('%'), out var percent))
                        progress?.Report(new DefragProgress(text, true, percent));
                    else
                        progress?.Report(new DefragProgress(text, true));
                }
            }, cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            await pump;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.Format(Loc.Get("L.Defrag.ErrorDefragExit"), process.ExitCode));
        }
        finally
        {
            lock (Gate) _windowsProcess = null;
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static string BuildAnalysisScript(string drive)
    {
        var letter = drive.TrimEnd(':', '\\') + ":";
        return "$ErrorActionPreference='Stop';" +
               "try{" +
               "$v=Get-CimInstance Win32_Volume -Filter \"DriveLetter='" + letter + "'\";" +
               "$m=Invoke-CimMethod -InputObject $v -MethodName DefragAnalysis;" +
               "if([int]$m.ReturnValue -ne 0){[pscustomobject]@{ok=$false;code=[int]$m.ReturnValue}|ConvertTo-Json -Compress;exit};" +
               "$d=$m.DefragAnalysis;" +
               "[pscustomobject]@{ok=$true;TotalFiles=[long]$d.TotalFiles;TotalFragmentedFiles=[long]$d.TotalFragmentedFiles;TotalPercentFragmentation=[double]$d.TotalPercentFragmentation;TotalUnmovableFiles=[long]$d.TotalUnmovableFiles;TotalFreeSpaceExtents=[long]$d.TotalFreeSpaceExtents;LargestFreeSpaceExtent=[long]$d.LargestFreeSpaceExtent;UsedSpace=[long]$d.UsedSpace;FreeSpace=[long]$d.FreeSpace}|ConvertTo-Json -Compress" +
               "}catch{[pscustomobject]@{ok=$false;code=-1;message=$_.Exception.Message}|ConvertTo-Json -Compress}";
    }

    private static long GetLong(JsonElement root, string name) => root.TryGetProperty(name, out var e) && e.TryGetInt64(out var v) ? v : 0;
    private static double GetDouble(JsonElement root, string name) => root.TryGetProperty(name, out var e) && e.TryGetDouble(out var v) ? v : 0;

    private static ClusterMapInfo? BuildClusterMap(string drive, IProgress<DefragProgress>? progress, CancellationToken cancellationToken)
    {
        try
        {
            var map = NtfsClusterMapBuilder.Build(drive, progress, cancellationToken);
            LastMapError = null;
            return map;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LastMapError = ex.Message;
            var fallback = NtfsClusterMapBuilder.BuildBitmapOnly(drive, out var fallbackError);
            if (fallback is null && !string.IsNullOrEmpty(fallbackError)) LastMapError = ex.Message + "；" + fallbackError;
            return fallback;
        }
    }

}
