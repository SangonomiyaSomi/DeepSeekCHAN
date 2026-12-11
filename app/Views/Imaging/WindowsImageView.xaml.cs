using System.Collections.ObjectModel;
using DeepSeekCHAN.Services;
using DeepSeekCHAN.Services.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views.Imaging;

public sealed partial class WindowsImageView : UserControl
{
    private readonly WimService _service = new();
    private readonly ObservableCollection<WimImageInfo> _images = new();
    private readonly ObservableCollection<MountedWimInfo> _mounts = new();
    private readonly Dictionary<string, WimMountSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _initialized;

    private WimImageInfo? SelectedImage => ImageList.SelectedItem as WimImageInfo;
    private MountedWimInfo? SelectedMount => MountedList.SelectedItem as MountedWimInfo;

    public WindowsImageView()
    {
        InitializeComponent();
        ImageList.ItemsSource = _images;
        MountedList.ItemsSource = _mounts;

        FillChoices(CompressionBox, new[]
        {
            new Choice(nameof(WimCompression.Lzx), Loc.Get("L.Imaging.Windows.CompressionLzx")),
            new Choice(nameof(WimCompression.Lzms), Loc.Get("L.Imaging.Windows.CompressionLzms")),
            new Choice(nameof(WimCompression.Xpress), Loc.Get("L.Imaging.Windows.CompressionXpress")),
            new Choice(nameof(WimCompression.None), Loc.Get("L.Imaging.Windows.CompressionNone")),
        });
        FillChoices(TargetFormatBox, new[]
        {
            new Choice("WIM", "WIM"),
            new Choice("ESD", "ESD"),
            new Choice("SWM", "SWM"),
        });
        CompressionBox.SelectedValue = nameof(WimCompression.Lzx);
        TargetFormatBox.SelectedValue = "WIM";
        WimSummaryText.Text = Loc.Get("L.Imaging.Windows.NoFile");
        SelectedTitleText.Text = Loc.Get("L.Imaging.Windows.NoSelection");
        SelectedDetailText.Text = Loc.Get("L.Imaging.Windows.SelectHint");

        if (!AdminHelper.IsAdministrator)
        {
            AdminBar.Title = Loc.Get("L.Common.Warning");
            AdminBar.Message = Loc.Get("L.Imaging.AdminRequired");
            ElevateButton.Content = Loc.Get("L.Common.RestartAdmin");
            AdminBar.IsOpen = true;
        }

        Unloaded += (_, _) =>
        {
            try { _cts?.Cancel(); } catch { }
            // 挂载会话保持打开：导航离开再回来时可通过挂载列表重新找到并卸载。
        };

        _initialized = true;
        SetBusy(false);
        StatusText.Text = Loc.Get("L.Common.Ready");
        _ = RefreshMountedAsync();
    }

    private static void FillChoices(ComboBox box, IEnumerable<Choice> choices)
    {
        var list = choices.ToList();
        box.ItemsSource = list;
        box.DisplayMemberPath = nameof(Choice.Display);
        box.SelectedValuePath = nameof(Choice.Value);
    }

    private async void BrowseWim_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFileAsync(App.Shell, "*");
        if (path is not null) WimPathBox.Text = path;
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        var path = WimPathBox.Text.Trim();
        if (path.Length == 0)
        {
            ShowError(Loc.Get("L.Imaging.Windows.WimPathRequired"));
            return;
        }

        var cts = BeginTask();
        try
        {
            var info = await _service.OpenAsync(path, cts.Token);
            _images.Clear();
            foreach (var image in info.Images) _images.Add(image);
            WimSummaryText.Text = string.Format(Loc.Get("L.Imaging.Windows.Summary"), info.Images.Count, FormatSize(info.FileSizeBytes));
            if (_images.Count > 0) ImageList.SelectedIndex = 0;
            else
            {
                SelectedTitleText.Text = Loc.Get("L.Imaging.Windows.NoSelection");
                SelectedDetailText.Text = Loc.Get("L.Imaging.Windows.SelectHint");
            }
            UpdateDefaultPaths(info);
            _ = RefreshMountedAsync();
            ShowResult(true, Loc.Get("L.Imaging.Windows.Opened"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private void UpdateDefaultPaths(WimFileInfo info)
    {
        var directory = Path.GetDirectoryName(info.Path) ?? "";
        if (ExportBox.Text.Trim().Length == 0 && directory.Length > 0)
            ExportBox.Text = Path.Combine(directory, Path.GetFileNameWithoutExtension(info.Path) + "-export.wim");
        if (ConvertBox.Text.Trim().Length == 0 && directory.Length > 0)
            ConvertBox.Text = Path.Combine(directory, Path.GetFileNameWithoutExtension(info.Path) + "-converted.wim");
        if (DecryptBox.Text.Trim().Length == 0 && directory.Length > 0 && Path.GetExtension(info.Path).Equals(".esd", StringComparison.OrdinalIgnoreCase))
            DecryptBox.Text = Path.Combine(directory, Path.GetFileNameWithoutExtension(info.Path) + "-decrypted.wim");
    }

    private void ImageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        var image = SelectedImage;
        if (image is null)
        {
            SelectedTitleText.Text = Loc.Get("L.Imaging.Windows.NoSelection");
            SelectedDetailText.Text = Loc.Get("L.Imaging.Windows.SelectHint");
            return;
        }

        SelectedTitleText.Text = image.Title;
        SelectedDetailText.Text = string.Format(
            Loc.Get("L.Imaging.Windows.ImageDetail"),
            image.Index,
            FormatSize(image.SizeBytes),
            image.FileCount,
            image.DirectoryCount);
    }

    private async void BrowseApplyTarget_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (path is not null) ApplyTargetBox.Text = path;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var image = SelectedImage;
        var target = ApplyTargetBox.Text.Trim();
        if (image is null) { ShowError(Loc.Get("L.Imaging.Error.NoImageSelected")); return; }
        if (target.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.ApplyTargetRequired")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.Applying");
            await _service.ApplyAsync(WimPathBox.Text.Trim(), image.Index, target, ApplyVerifyCheck.IsChecked == true, null, cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.Applied"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void BrowseMountDir_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (path is not null) MountDirBox.Text = path;
    }

    private async void Mount_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var image = SelectedImage;
        var mountPath = MountDirBox.Text.Trim();
        if (image is null) { ShowError(Loc.Get("L.Imaging.Error.NoImageSelected")); return; }
        if (mountPath.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.MountDirRequired")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.Mounting");
            var session = await _service.MountAsync(WimPathBox.Text.Trim(), image.Index, mountPath,
                MountReadOnlyCheck.IsChecked == true, null, cts.Token);
            var key = MountKey(mountPath);
            if (_sessions.Remove(key, out var previous)) previous.CloseHandles();
            _sessions[key] = session;
            await RefreshMountedAsync();
            ShowResult(true, Loc.Get("L.Imaging.Windows.Mounted"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void RefreshMounted_Click(object sender, RoutedEventArgs e)
    {
        await RefreshMountedAsync();
    }

    private async Task RefreshMountedAsync()
    {
        try
        {
            var items = await _service.GetMountedImagesAsync(_cts?.Token ?? CancellationToken.None);
            _mounts.Clear();
            foreach (var item in items) _mounts.Add(item);
            if (_mounts.Count > 0 && MountedList.SelectedIndex < 0) MountedList.SelectedIndex = 0;
        }
        catch
        {
            // 挂载枚举失败不应打断主流程。
        }
    }

    private async void SaveMounted_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var mount = SelectedMount;
        if (mount is null)
        {
            var session = _sessions.Values.FirstOrDefault();
            if (session is null) { ShowError(Loc.Get("L.Imaging.Windows.MountSelectRequired")); return; }
            var cts0 = BeginTask();
            try
            {
                await _service.CommitAsync(session, cts0.Token);
                ShowResult(true, Loc.Get("L.Imaging.Windows.Saved"));
            }
            catch (Exception ex) { ShowError(ex); }
            finally { FinishTask(); }
            return;
        }

        var cts = BeginTask();
        try
        {
            var active = FindSession(mount.MountPath);
            if (active is not null) await _service.CommitAsync(active, cts.Token);
            else await _service.CommitMountedAsync(mount.MountPath, cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.Saved"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void UnmountCommit_Click(object sender, RoutedEventArgs e)
    {
        await UnmountAsync(true);
    }

    private async void UnmountDiscard_Click(object sender, RoutedEventArgs e)
    {
        await UnmountAsync(false);
    }

    private async Task UnmountAsync(bool commit)
    {
        if (_busy) return;
        var mount = SelectedMount;
        if (mount is null)
        {
            ShowError(Loc.Get("L.Imaging.Windows.MountSelectRequired"));
            return;
        }

        var cts = BeginTask();
        try
        {
            var key = MountKey(mount.MountPath);
            if (_sessions.Remove(key, out var session))
                await _service.UnmountAsync(session, commit, cts.Token);
            else
                await _service.UnmountByPathAsync(mount.MountPath, mount.WimPath, mount.ImageIndex, commit, cts.Token);
            _mounts.Remove(mount);
            if (_mounts.Count > 0) MountedList.SelectedIndex = 0;
            ShowResult(true, Loc.Get("L.Imaging.Windows.Unmounted"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void BrowseExport_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickSaveFileAsync(App.Shell, "install", ".wim", "WIM image");
        if (path is not null) ExportBox.Text = path;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var image = SelectedImage;
        var target = ExportBox.Text.Trim();
        if (image is null) { ShowError(Loc.Get("L.Imaging.Error.NoImageSelected")); return; }
        if (target.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.ExportTargetRequired")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.Exporting");
            await _service.ExportAsync(WimPathBox.Text.Trim(), new[] { image.Index }, target, SelectedCompression(), null, cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.Exported"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void BrowseConvert_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var format = (TargetFormatBox.SelectedValue as string ?? "WIM").ToLowerInvariant();
        var path = await PickerHelper.PickSaveFileAsync(App.Shell, "converted", "." + format, format.ToUpperInvariant() + " image");
        if (path is not null) ConvertBox.Text = path;
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var target = ConvertBox.Text.Trim();
        if (target.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.ConvertTargetRequired")); return; }
        var format = TargetFormatBox.SelectedValue as string ?? "WIM";
        if (_images.Count == 0) { ShowError(Loc.Get("L.Imaging.Error.NoImageSelected")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.Converting");
            if (format.Equals("SWM", StringComparison.OrdinalIgnoreCase))
            {
                var sourceLength = new FileInfo(WimPathBox.Text.Trim()).Length;
                var partMb = ParsePositive(PartSizeBox.Text.Trim());
                if (partMb is null)
                {
                    partMb = Math.Max(1, (long)(sourceLength / 1024.0 / 1024.0 / 2));
                }
                var partBytes = partMb.Value * 1024L * 1024L;
                if (partBytes < 1024L * 1024L)
                    throw new WimException("L.Imaging.Error.SplitSizeTooSmall");
                if (partBytes > sourceLength)
                    throw new WimException("L.Imaging.Error.SplitSizeTooLarge", $"{FormatSize(partBytes)} > {FormatSize(sourceLength)}");
                await _service.SplitAsync(WimPathBox.Text.Trim(), target, partBytes, null, cts.Token);
            }
            else
            {
                var compression = format.Equals("ESD", StringComparison.OrdinalIgnoreCase)
                    ? WimCompression.Lzms
                    : WimCompression.Lzx;
                await _service.ExportAsync(WimPathBox.Text.Trim(), _images.Select(i => i.Index).ToArray(), target, compression, null, cts.Token);
            }
            ShowResult(true, Loc.Get("L.Imaging.Windows.Converted"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private static string MountKey(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private WimMountSession? FindSession(string mountPath)
        => _sessions.TryGetValue(MountKey(mountPath), out var session) ? session : null;

    private static long? ParsePositive(string text)
    {
        if (!long.TryParse(text, out var value) || value <= 0) return null;
        return value;
    }

    private WimCompression SelectedCompression()
    {
        return Enum.TryParse<WimCompression>(CompressionBox.SelectedValue as string, out var value)
            ? value
            : WimCompression.Lzx;
    }

    private async void BrowseAddPath_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (path is not null) AddPathBox.Text = path;
    }

    private async void AddPath_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var image = SelectedImage;
        var path = AddPathBox.Text.Trim();
        if (image is null) { ShowError(Loc.Get("L.Imaging.Error.NoImageSelected")); return; }
        if (path.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.AddPathRequired")); return; }

        var cts = BeginTask();
        try
        {
            await _service.AddPathAsync(WimPathBox.Text.Trim(), image.Index, path, cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.AddPathDone"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void BrowseDecrypt_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickSaveFileAsync(App.Shell, "decrypted", ".wim", "WIM image");
        if (path is not null) DecryptBox.Text = path;
    }

    private async void Decrypt_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var target = DecryptBox.Text.Trim();
        if (target.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.DecryptTargetRequired")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.Decrypting");
            await _service.DecryptFileAsync(WimPathBox.Text.Trim(), target, null, cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.Decrypted"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private async void BrowseTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickFolderAsync(App.Shell);
        if (path is not null) TemplateBox.Text = path;
    }

    private async void BrowseIsoOutput_Click(object sender, RoutedEventArgs e)
    {
        if (App.Shell is null) return;
        var path = await PickerHelper.PickSaveFileAsync(App.Shell, "windows", ".iso", "ISO image");
        if (path is not null) IsoOutputBox.Text = path;
    }

    private async void BuildIso_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var output = IsoOutputBox.Text.Trim();
        if (WimPathBox.Text.Trim().Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.WimPathRequired")); return; }
        if (output.Length == 0) { ShowError(Loc.Get("L.Imaging.Windows.IsoOutputRequired")); return; }

        var cts = BeginTask();
        try
        {
            StatusText.Text = Loc.Get("L.Imaging.Windows.BuildingIso");
            await WimIsoService.BuildFromEsdAsync(
                WimPathBox.Text.Trim(),
                TemplateBox.Text.Trim(),
                output,
                "DEEPSEEKCHAN",
                null,
                cts.Token);
            ShowResult(true, Loc.Get("L.Imaging.Windows.IsoBuilt"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            FinishTask();
        }
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        AdminHelper.RestartElevated();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        StatusText.Text = Loc.Get("L.Imaging.Windows.Cancelling");
    }

    private CancellationTokenSource BeginTask()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        SetBusy(true);
        return _cts;
    }

    private void FinishTask()
    {
        SetBusy(false);
        _cts?.Dispose();
        _cts = null;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Progress.IsActive = busy;
        CancelButton.IsEnabled = busy;
        OpenButton.IsEnabled = !busy;
        ReloadButton.IsEnabled = !busy;
        ApplyButton.IsEnabled = !busy;
        MountButton.IsEnabled = !busy;
        SaveMountButton.IsEnabled = !busy;
        UnmountButton.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy;
        ConvertButton.IsEnabled = !busy;
        AddPathButton.IsEnabled = !busy;
        DecryptButton.IsEnabled = !busy;
        BuildIsoButton.IsEnabled = !busy;
    }

    private void ShowResult(bool success, string message)
    {
        ResultBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Title = success ? Loc.Get("L.Common.Success") : Loc.Get("L.Common.Error");
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
        StatusText.Text = message;
    }

    private void ShowError(Exception ex)
    {
        var message = ex is WimException wim ? Loc.Get(wim.Key) : ex.Message;
        if (ex is WimException exception && !string.IsNullOrWhiteSpace(exception.Detail))
            message += Environment.NewLine + exception.Detail;
        ShowResult(false, message);
    }

    private void ShowError(string message)
    {
        ShowResult(false, message);
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return string.Format("{0:0.#} {1}", value, units[unit]);
    }
}